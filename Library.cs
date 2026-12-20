using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace MioLauncher
{
    internal enum ModState { Missing, Enabled, Disabled, External }

    [DataContract]
    internal sealed class Manifest
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "main")] public string Main { get; set; }
        [DataMember(Name = "dependencies")] public string[] Dependencies { get; set; }
        public string Folder;
        public bool Disabled;

        public static Manifest Read(string file)
        {
            using var stream = File.OpenRead(file);
            if (stream.Length > 256 * 1024) throw new InvalidDataException("模组清单过大。");
            var item = (Manifest)new DataContractJsonSerializer(typeof(Manifest)).ReadObject(stream);
            if (string.IsNullOrWhiteSpace(item?.Id) || string.IsNullOrWhiteSpace(item.Name) ||
                string.IsNullOrWhiteSpace(item.Main)) throw new InvalidDataException("模组清单缺少必要字段。");
            item.Dependencies ??= Array.Empty<string>();
            item.Folder = Path.GetFileName(Path.GetDirectoryName(file));
            item.Disabled = Path.GetFileName(file).Equals(Library.Off, StringComparison.OrdinalIgnoreCase);
            return item;
        }
    }

    internal static class Paths
    {
        // Reject links in every existing ancestor, including the game and mod directories.
        internal static string Check(string path)
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.Length >= 248)
                throw new IOException("请使用较短的本地磁盘路径。");
            for (string p = full; p != null; p = Path.GetDirectoryName(p))
            {
                try
                {
                    if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("为避免写入其他目录，暂不支持链接或联接点。\n" + p);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            return full;
        }

        internal static string At(string root, string relative)
        {
            string folder = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            string file = Check(Path.Combine(folder, relative.Replace('/', '\\')));
            if (!file.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文件不在目标目录内。");
            return file;
        }
    }

    internal sealed class Library
    {
        internal const string On = "mod.json", Off = "mod.json.mio-disabled";
        internal readonly string Root;
        internal readonly Dictionary<Mod, ModState> States = new Dictionary<Mod, ModState>();
        internal readonly Dictionary<Mod, Mod> Versions = new Dictionary<Mod, Mod>();
        internal readonly Dictionary<Mod, Backup[]> Backups = new Dictionary<Mod, Backup[]>();
        internal bool Outdated(Mod latest) => Versions.TryGetValue(latest, out var installed) &&
            installed.Version != latest.Version;
        internal int UpdatesAvailable => Versions.Keys.Count(Outdated);
        internal readonly List<Manifest> External = new List<Manifest>();
        readonly List<Manifest> manifests = new List<Manifest>();
        internal bool Game, Net, Running, Loader, Api, ProxySafe;
        internal string Problem, LoadProblem;
        internal bool Ready => Game && Net && Loader && Api && Problem == null;
        internal bool CanStart => Game && !Running && ProxySafe;
        internal int Active => States.Values.Count(s => s == ModState.Enabled) + External.Count(x => !x.Disabled);
        internal int Installed => States.Values.Count(s => s == ModState.Enabled || s == ModState.Disabled) + External.Count;
        internal string Summary => Problem ?? (Running ? "游戏正在运行，请退出后再调整模组。" :
            LoadProblem ?? (!Ready ? "选择模组并安装，启动器会自动补齐前置。" :
            Active > 0 ? $"已启用 {Active} 个模组，可以启动游戏。" : "请选择要安装或启用的模组。"));

        internal Library(string root)
        {
            Root = root;
            foreach (var mod in Catalog.Mods) States[mod] = ModState.Missing;
        }

        internal static Library Inspect(string root)
        {
            var lib = new Library(root) { Running = Detection.Running(), Net = Detection.HasNet8() };
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                lib.Problem = "未找到 MIO。点击「选择游戏」，选中游戏目录里的 mio.exe。";
                return lib;
            }
            try
            {
                lib.Scan();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                lib.Problem = e.Message;
            }
            return lib;
        }

        void Scan()
        {
            string exe = Paths.At(Root, "mio.exe");
            if (!Downloads.Matches(exe, Catalog.GameHash))
            {
                Problem = File.Exists(exe) ? "未识别的游戏版本。当前仅支持 Steam r21756，请通过 Steam 启动原版。" :
                    "目录中没有 mio.exe，请重新选择游戏。";
                return;
            }
            Game = true;
            string recovery = Updates.RecoverPending(Root);
            if (recovery != null)
            {
                Problem = recovery;
                return;
            }
            string proxy = Paths.At(Root, Catalog.Proxy);
            ProxySafe = !Directory.Exists(proxy) && (!File.Exists(proxy) || Downloads.Matches(proxy, Catalog.LoaderFiles[Catalog.Proxy]));
            Loader = CheckRequired(Root, Catalog.LoaderFiles, Catalog.LoaderDir);
            string mods = Paths.At(Root, "mods");
            if (File.Exists(mods)) throw new IOException("mods 被同名文件占用。");
            if (Directory.Exists(mods))
            {
                foreach (var folder in Directory.EnumerateDirectories(mods))
                {
                    string on = Paths.At(folder, On), off = Paths.At(folder, Off);
                    if (!File.Exists(on) && !File.Exists(off)) continue;
                    if (File.Exists(on) && File.Exists(off))
                        throw new IOException($"「{Path.GetFileName(folder)}」中同时有启用和停用清单，请检查。");
                    try
                    {
                        manifests.Add(Manifest.Read(File.Exists(on) ? on : off));
                    }
                    catch (Exception e) when (e is SerializationException || e is System.Xml.XmlException ||
                                              e is InvalidDataException || e is FormatException)
                    {
                        throw new IOException($"无法识别 {Path.GetFileName(folder)} 的模组清单。请先检查该文件。", e);
                    }
                }
            }
            string api = Paths.At(mods, Catalog.ApiFolder);
            if (manifests.Any(m => Same(m.Id, Catalog.ApiId) && (!Same(m.Folder, Catalog.ApiFolder) || m.Disabled)))
                Problem ??= "已有另一份或停用的 Modding API，无法自动替换。";
            else
                Api = CheckRequired(api, Catalog.ApiFiles, "");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in manifests.Where(m => !m.Disabled))
                if (!seen.Add(item.Id)) LoadProblem ??= "检测到重复的模组 ID，请检查 " + item.Folder + "。";
            foreach (var item in manifests.Where(m => !m.Disabled))
            {
                string missing = item.Dependencies.FirstOrDefault(id => !seen.Contains(id) &&
                    !Same(id, Catalog.ApiId));
                if (missing != null) LoadProblem ??= $"「{item.Name}」缺少依赖 {missing}。";
            }
            External.AddRange(manifests.Where(x => !Same(x.Id, Catalog.ApiId)));
            foreach (var mod in Catalog.Mods)
            {
                string dir = Paths.At(mods, mod.Folder);
                Backups[mod] = Updates.List(Root, mod);
                var matches = manifests.Where(m => Same(m.Id, mod.Id)).ToArray();
                if (!File.Exists(dir) && !Directory.Exists(dir) && matches.Length == 0) continue;
                States[mod] = ModState.External;
                if (matches.Length != 1 || !Same(matches[0].Folder, mod.Folder)) continue;
                var item = matches[0];
                var installed = Catalog.Active.Versions(mod).FirstOrDefault(candidate =>
                    Downloads.Matches(Paths.At(dir, candidate.Main), candidate.Files[candidate.Main]) &&
                    Downloads.Matches(Paths.At(dir, item.Disabled ? Off : On), candidate.Files[On]));
                if (installed == null) continue;
                Versions[mod] = installed;
                States[mod] = item.Disabled ? ModState.Disabled : ModState.Enabled;
                External.Remove(item);
            }
        }

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        bool CheckRequired(string root, Dictionary<string, string> files, string subdir)
        {
            int found = 0;
            foreach (var pair in files)
            {
                string path = Paths.At(root, pair.Key);
                if (!File.Exists(path) && !Directory.Exists(path)) continue;
                if (Directory.Exists(path) || !Downloads.Matches(path, pair.Value))
                {
                    Problem ??= $"已有不同版本的 {Path.GetFileName(path)}，已停止安装，不会覆盖原文件。";
                    return false;
                }
                found++;
            }
            string folder = subdir == "" ? root : Paths.At(root, subdir);
            if (found < files.Count && (File.Exists(folder) ||
                (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any() &&
                 !files.Keys.Any(file => file != Catalog.Proxy && File.Exists(Paths.At(root, file))))))
            {
                Problem ??= $"已有未知内容占用了 {Path.GetFileName(folder)}，请先检查。";
                return false;
            }
            return found == files.Count;
        }

        internal void RequireWritable()
        {
            if (!Game || Problem != null) throw new IOException(Problem ?? "请先选择游戏。");
            if (Running || Detection.Running()) throw new IOException("请先退出 MIO。");
        }

        internal List<Asset> Plan(Mod mod)
        {
            RequireWritable();
            var result = new List<Asset>();
            if (mod != null && States[mod] == ModState.External)
                throw new IOException("同名目录或模组 ID 已存在，保留现有文件。");
            if (!Net) result.Add(Catalog.Runtime);
            if (!Loader) result.Add(Catalog.Loader);
            if (!Api) result.Add(Catalog.Api);
            if (mod != null && States[mod] == ModState.Missing) result.Add(mod);
            return result;
        }

        internal void Toggle(Mod mod, bool enable)
        {
            var current = Inspect(Root);
            current.RequireWritable();
            if (current.States[mod] != (enable ? ModState.Disabled : ModState.Enabled))
                throw new IOException("模组状态已改变，请刷新后重试。");
            if (enable && !current.Ready) throw new IOException("请先安装运行前置。");
            if (!enable)
            {
                var used = current.manifests.FirstOrDefault(x => !x.Disabled && x.Dependencies.Contains(mod.Id, StringComparer.OrdinalIgnoreCase));
                if (used != null) throw new IOException($"「{used.Name}」仍依赖该模组，不能停用。");
            }
            string dir = Paths.At(Root, "mods/" + mod.Folder);
            File.Move(Paths.At(dir, enable ? Off : On), Paths.At(dir, enable ? On : Off));
        }

        internal ProcessStartInfo StartInfo(bool vanilla)
        {
            if (!CanStart) throw new IOException(Running ? "MIO 正在运行。" : Problem ?? "请检查游戏目录。");
            if (!vanilla && (!Ready || LoadProblem != null || Active == 0)) throw new IOException(Summary);
            return new ProcessStartInfo(Paths.At(Root, "mio.exe"), vanilla ? "--vanilla" : "")
                { WorkingDirectory = Root, UseShellExecute = false };
        }
    }
}
