using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MioLauncher
{
    // Packages stay in the user's cache. Only catalog entries and a few plain documents
    // can reach the game directory. Never use an archive-provided name as a path.
    internal sealed class Installer
    {
        internal static readonly string[] Documents = { "LICENSE", "LICENSE.md", "LICENSE.txt",
            "THIRD_PARTY_NOTICES.md", "README.md", "README.en.md", "KNOWN_ISSUES.md",
            "runtime-compatibility.json", "CHANGELOG.md" };
        readonly string cache;
        internal Installer(string cache) => this.cache = cache;

        internal async Task InstallAsync(string root, Mod mod, IProgress<string> progress, CancellationToken token,
            List<Asset> approved = null)
        {
            var initial = Library.Inspect(root);
            var plan = initial.Plan(mod);
            if (approved != null && !plan.SequenceEqual(approved))
                throw new IOException("组件状态已改变，请重新确认下载清单。");
            var downloads = new Dictionary<Asset, string>();
            foreach (var asset in plan)
            {
                token.ThrowIfCancellationRequested();
                downloads[asset] = await Downloads.FetchAsync(asset, cache, progress, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (downloads.TryGetValue(Catalog.Runtime, out string runtime) && !Detection.HasNet8())
            {
                Library.Inspect(root).RequireWritable();
                progress?.Report("请在微软安装窗口中完成 .NET 8 x64 安装，再返回这里。");
                RunMicrosoftInstaller(runtime);
            }
            token.ThrowIfCancellationRequested();
            if (plan.Any(a => a != Catalog.Runtime))
            {
                progress?.Report("正在核对安装文件…");
                Apply(root, mod, downloads, token);
            }
        }

        static void RunMicrosoftInstaller(string file)
        {
            Paths.Check(file);
            using var held = File.OpenRead(file);
            if (!Downloads.Matches(file, Catalog.Runtime.Hash)) throw new IOException("微软安装程序校验失败。");
            using var process = Process.Start(new ProcessStartInfo(file)
                { WorkingDirectory = Path.GetDirectoryName(file), UseShellExecute = true });
            if (process == null) throw new IOException("无法打开微软安装程序。");
            process.WaitForExit();
            if (process.ExitCode == 3010 || process.ExitCode == 1641)
                throw new IOException("请按微软安装程序提示重启电脑，然后重新安装模组。");
            if (!Detection.HasNet8()) throw new IOException("尚未检测到 .NET 8 x64。请完成安装后重试。");
        }

        internal static void Apply(string root, Mod mod, Dictionary<Asset, string> packages, CancellationToken token)
        {
            var before = Library.Inspect(root);
            var needed = before.Plan(mod);
            if (!before.Net) throw new IOException("请先安装 .NET 8 x64。");
            if (needed.Count == 0) return;
            using var tx = new InstallTransaction(root, needed.OfType<Mod>().SingleOrDefault());
            foreach (var asset in needed)
            {
                token.ThrowIfCancellationRequested();
                if (!packages.TryGetValue(asset, out string zip)) throw new IOException("安装环境已改变，请重新安装。");
                Stage(tx, asset, zip, token);
            }
            var check = Library.Inspect(root);
            if (!check.Plan(mod).SequenceEqual(needed)) throw new IOException("准备期间游戏目录已改变，请重试。");
            token.ThrowIfCancellationRequested();
            tx.Commit(() =>
            {
                var after = Library.Inspect(root);
                if (!after.Ready || (mod != null && after.States[mod] != ModState.Enabled &&
                                     after.States[mod] != ModState.Disabled))
                    throw new IOException("安装后校验失败。" + after.Problem);
            });
        }

        internal static void Stage(InstallTransaction tx, Asset asset, string zip, CancellationToken token)
        {
            using var source = File.OpenRead(Paths.Check(zip));
            if (source.Length > asset.Limit || !Downloads.Matches(zip, asset.Hash))
                throw new InvalidDataException(asset.Name + " 压缩包校验失败。");
            using var archive = new ZipArchive(source, ZipArchiveMode.Read);
            var mod = asset as Mod;
            var files = mod?.Files ?? (asset == Catalog.Api ? Catalog.ApiFiles : Catalog.LoaderFiles);
            string prefix = mod != null ? "mods/" + mod.Folder + "/" :
                asset == Catalog.Api ? "mods/" + Catalog.ApiFolder + "/" : "";
            foreach (var pair in files)
            {
                token.ThrowIfCancellationRequested();
                var entry = archive.GetEntry(pair.Key) ?? throw new InvalidDataException("缺少文件 " + pair.Key);
                tx.Stage(entry, prefix + pair.Key, pair.Value);
            }
            if (mod == null) return;
            foreach (string name in Documents)
            {
                var doc = archive.GetEntry(name);
                if (doc != null) tx.Stage(doc, prefix + name, null);
            }
        }
    }

    // A same-volume stage allows non-overwriting File.Move. Manifests and the
    // loader entry point go last. Undo only files actually created by this run.
    internal sealed class InstallTransaction : IDisposable
    {
        sealed class Entry
        {
            internal string Staged, Target, Hash;
            internal int Order;
            internal bool Moved;
        }
        readonly string root, stage, packageTarget, packageStage;
        readonly List<Entry> entries = new List<Entry>();
        readonly Stack<string> newFolders = new Stack<string>();

        internal InstallTransaction(string root, Mod package = null)
        {
            this.root = Paths.Check(root);
            stage = Paths.At(root, ".mio-stage-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(stage)) throw new IOException("暂存目录已存在。");
            if (package != null)
            {
                packageTarget = Paths.At(root, "mods/" + package.Folder);
                packageStage = Paths.At(stage, "package");
            }
            Directory.CreateDirectory(packageStage ?? stage);
        }

        internal void Stage(ZipArchiveEntry file, string relative, string expected)
        {
            if (file.Length > (expected == null ? 1024 * 1024 : 64 * 1024 * 1024))
                throw new InvalidDataException("文件过大 " + relative);
            string target = Paths.At(root, relative);
            bool bundled = packageTarget != null && Path.GetDirectoryName(target) == packageTarget;
            var item = new Entry
            {
                Target = target,
                Staged = bundled ? Paths.At(packageStage, Path.GetFileName(target)) : Paths.At(stage, entries.Count.ToString()),
                Order = bundled ? 2 : relative == Catalog.Proxy ? 3 :
                    relative.EndsWith("/mod.json", StringComparison.Ordinal) ? 1 : 0
            };
            if (File.Exists(item.Target))
            {
                if (bundled || expected == null || !Downloads.Matches(item.Target, expected))
                    throw new IOException("已有不同的文件，已停止安装 " + relative);
                return;
            }
            using (var input = file.Open())
            using (var output = new FileStream(item.Staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                entries.Add(item);
                input.CopyTo(output);
                if (output.Length != file.Length) throw new InvalidDataException("解压长度不符 " + relative);
            }
            if (expected == null)
            {
                using var hash = System.Security.Cryptography.SHA256.Create();
                using var stream = File.OpenRead(item.Staged);
                expected = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
            }
            item.Hash = expected;
            if (!Downloads.Matches(item.Staged, expected)) throw new InvalidDataException("文件校验失败 " + relative);
        }

        void EnsureDirectory(string path)
        {
            Paths.Check(path);
            if (Directory.Exists(path)) return;
            EnsureDirectory(Path.GetDirectoryName(path));
            Directory.CreateDirectory(path);
            newFolders.Push(path);
        }

        internal void Commit(Action verify)
        {
            var moved = new Stack<Entry>();
            try
            {
                foreach (var item in entries.OrderBy(e => e.Order))
                {
                    if (item.Moved) continue;
                    if (Detection.Running()) throw new IOException("检测到游戏启动，已中止安装。");
                    if (item.Order == 2)
                    {
                        // A newly installed mod always appears with its manifest, even if
                        // the launcher is terminated between filesystem operations.
                        var group = entries.Where(e => e.Order == 2).ToArray();
                        if (Directory.EnumerateFileSystemEntries(Paths.Check(packageStage)).Count() != group.Length ||
                            group.Any(e => !Downloads.Matches(Paths.Check(e.Staged), e.Hash)))
                            throw new InvalidDataException("暂存的模组文件已改变。");
                        EnsureDirectory(Path.GetDirectoryName(packageTarget));
                        Directory.Move(packageStage, Paths.Check(packageTarget));
                        newFolders.Push(packageTarget);
                        foreach (var part in group)
                        {
                            part.Moved = true;
                            moved.Push(part);
                        }
                        continue;
                    }
                    EnsureDirectory(Path.GetDirectoryName(item.Target));
                    if (!Downloads.Matches(Paths.Check(item.Staged), item.Hash))
                        throw new InvalidDataException("暂存文件已改变。");
                    File.Move(item.Staged, Paths.Check(item.Target));
                    item.Moved = true;
                    moved.Push(item);
                }
                verify();
            }
            catch (Exception error)
            {
                var retained = new List<string>();
                foreach (var item in moved)
                {
                    try
                    {
                        if (Downloads.Matches(Paths.Check(item.Target), item.Hash)) File.Delete(item.Target);
                        else retained.Add(item.Target);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { retained.Add(item.Target); }
                }
                foreach (var dir in newFolders) TryRemoveEmpty(dir);
                if (retained.Count != 0)
                    throw new IOException("安装被中断，以下文件已改变或被占用，无法自动撤销。\n" +
                        string.Join("\n", retained), error);
                throw;
            }
        }

        static void TryRemoveEmpty(string dir)
        {
            try { Directory.Delete(Paths.Check(dir), false); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            foreach (var entry in entries.Where(x => !x.Moved))
            {
                try { File.Delete(Paths.Check(entry.Staged)); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
            if (packageStage != null) TryRemoveEmpty(packageStage);
            TryRemoveEmpty(stage);
        }
    }
}
