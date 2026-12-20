using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MioLauncher
{
    internal sealed class Backup
    {
        internal Mod Version;
        internal string Folder, Digest;
        internal bool Disabled;
        internal DateTime Created;

        public override string ToString() => $"v{Version.Version}     {Created.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
    }

    internal static class Updates
    {
        const string Stamp = "yyyyMMdd-HHmmss-fffffff";
        const string Pending = ".mio-update.pending";
        static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        static string Store(string root, Mod mod) => Paths.At(root, ".mio-backups/" + mod.Folder);
        static string Live(string root, Mod mod) => Paths.At(root, "mods/" + mod.Folder);
        static string Relative(string root, string path) =>
            path.Substring(Paths.Check(root).TrimEnd('\\').Length + 1).Replace('\\', '/');

        sealed class PendingState
        {
            internal string Folder, Stage, Backup, Live, Phase;
        }

        internal static string RecoverPending(string root)
        {
            string file;
            try { file = Paths.At(root, Pending); }
            catch (Exception e) when (e is IOException || e is ArgumentException) { return e.Message; }
            if (!File.Exists(file)) return null;
            try
            {
                if (new FileInfo(file).Length > 4096) return "检测到损坏的更新事务记录：" + file;
                string[] lines = File.ReadAllLines(file);
                if (lines.Length != 6 || lines[0] != "1" ||
                    string.IsNullOrWhiteSpace(lines[1]) || string.IsNullOrWhiteSpace(lines[2]) ||
                    string.IsNullOrWhiteSpace(lines[3]) || string.IsNullOrWhiteSpace(lines[4]))
                    return "检测到无法识别的更新事务记录，请检查 " + file;
                var state = new PendingState { Folder = lines[1], Stage = lines[2], Backup = lines[3],
                    Live = lines[4], Phase = lines[5] };
                string stage = Paths.At(root, state.Stage), backup = Paths.At(root, state.Backup),
                    backupFiles = Paths.At(backup, "files"), live = Paths.At(root, state.Live);
                if (!state.Stage.StartsWith(".mio-update-", StringComparison.Ordinal) ||
                    !state.Live.Equals("mods/" + state.Folder, StringComparison.OrdinalIgnoreCase) ||
                    !state.Backup.StartsWith(".mio-backups/", StringComparison.OrdinalIgnoreCase) ||
                    (state.Phase != "prepared" && state.Phase != "old-moved" && state.Phase != "new-moved"))
                    return "检测到可疑的更新事务记录，请检查 " + file;

                bool hasLive = Directory.Exists(live), hasBackup = Directory.Exists(backupFiles);
                if (!hasLive && hasBackup)
                {
                    Directory.CreateDirectory(Paths.At(root, "mods"));
                    Directory.Move(backupFiles, live);
                    TryDeleteEmpty(backup);
                    RemoveOwned(stage);
                    File.Delete(file);
                    return null;
                }
                if (hasLive && !hasBackup && (state.Phase == "prepared" || state.Phase == "new-moved"))
                {
                    RemoveOwned(stage);
                    File.Delete(file);
                    return null;
                }
                if (hasLive && hasBackup && state.Phase == "new-moved")
                {
                    // Both directories are complete after the atomic renames. Keep the
                    // backup for the user's rollback choice and clear only the journal.
                    RemoveOwned(stage);
                    File.Delete(file);
                    return null;
                }
                if (hasLive && hasBackup && state.Phase == "old-moved" &&
                    !Directory.Exists(Paths.At(stage, "mods/" + state.Folder)))
                {
                    // The second atomic rename completed, but the process stopped
                    // before it could advance the journal phase.
                    RemoveOwned(stage);
                    File.Delete(file);
                    return null;
                }
                return "上次模组切换未完成，已保留现场。请检查 " + file;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                                      e is InvalidDataException || e is ArgumentException)
            {
                return "无法恢复上次模组切换：" + e.Message;
            }
        }

        static void WritePending(string root, Mod mod, string stage, string backup, string live, string phase)
        {
            string path = Paths.At(root, Pending);
            string temp = Paths.At(root, Pending + "." + Guid.NewGuid().ToString("N"));
            byte[] data = Encoding.UTF8.GetBytes(string.Join("\n", "1", mod.Folder, Relative(root, stage),
                Relative(root, backup), Relative(root, live), phase));
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data, 0, data.Length);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        static void ClearPending(string root)
        {
            try { File.Delete(Paths.At(root, Pending)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        static void RemoveOwned(string directory)
        {
            string path = Paths.Check(directory);
            if (!Directory.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("更新目录是链接，已停止恢复。");
            if (!Path.GetFileName(path).StartsWith(".mio-update-", StringComparison.Ordinal) &&
                !Path.GetFileName(path).Equals("files", StringComparison.Ordinal))
                throw new IOException("拒绝删除未知恢复目录。");
            Directory.Delete(path, true);
        }

        static void TryDeleteEmpty(string directory)
        {
            try { Directory.Delete(Paths.Check(directory), false); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        // Only read the small index on refresh. Recheck the entire tree before restoring.
        internal static Backup[] List(string root, Mod mod)
        {
            string store = Store(root, mod);
            var results = new List<Backup>();
            if (!Directory.Exists(store)) return results.ToArray();
            foreach (string dir in Directory.EnumerateDirectories(store))
            {
                string key = Path.GetFileName(dir);
                if (key.Length != Stamp.Length + 9 || !DateTime.TryParseExact(key.Substring(0, Stamp.Length), Stamp,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) continue;
                string record = Paths.At(dir, "index.txt"), folder = Paths.At(dir, "files");
                if (!Directory.Exists(folder) || !File.Exists(record) || new FileInfo(record).Length > 1024) continue;
                string[] lines = File.ReadAllLines(record);
                if (lines.Length != 4 || lines[0] != mod.Id || (lines[2] != Library.On && lines[2] != Library.Off) ||
                    lines[3].Length != 64 || !lines[3].All(Uri.IsHexDigit)) continue;
                Mod release = Catalog.Active.Versions(mod).FirstOrDefault(x => x.Version == lines[1]);
                if (release != null) results.Add(new Backup { Version = release, Folder = folder,
                    Disabled = lines[2] == Library.Off, Digest = lines[3], Created = date });
            }
            return results.OrderByDescending(x => x.Created).ToArray();
        }

        // Include relative names and empty directories. Never follow links, even in player data.
        sealed class Tree
        {
            internal readonly SortedDictionary<string, string> Entries = new SortedDictionary<string, string>(Names);
            internal readonly string Digest;
            internal Tree(string folder, Mod version, bool disabled)
            {
                using var sha = SHA256.Create();
                string Hash(Stream stream) => BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                void Walk(string current)
                {
                    foreach (string path in Directory.EnumerateFileSystemEntries(Paths.Check(current)))
                    {
                        string key = path.Substring(folder.Length + 1);
                        if (Directory.Exists(Paths.Check(path)))
                        {
                            Entries.Add(key, null);
                            Walk(path);
                        }
                        else
                        {
                            using var file = File.OpenRead(path);
                            Entries.Add(key, Hash(file));
                        }
                    }
                }
                Walk(folder);
                string manifest = disabled ? Library.Off : Library.On;
                if (!Entries.TryGetValue(version.Main, out var dll) || dll != version.Files[version.Main] ||
                    !Entries.TryGetValue(manifest, out var json) || json != version.Files[Library.On] ||
                    Entries.ContainsKey(disabled ? Library.On : Library.Off))
                    throw new IOException("模组文件与版本记录不符。请刷新后重试。");
                var text = new StringBuilder();
                foreach (var entry in Entries) text.Append(entry.Key).Append('\0').Append(entry.Value ?? "-").Append('\n');
                using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(text.ToString()));
                Digest = Hash(bytes);
            }
        }

        static void Verify(Backup backup)
        {
            if (new Tree(backup.Folder, backup.Version, backup.Disabled).Digest != backup.Digest)
                throw new IOException("备份内容已改变，已停止切换版本。");
        }

        static void Check(Library expected, Mod latest)
        {
            var now = Library.Inspect(expected.Root);
            now.RequireWritable();
            if (!now.Ready || now.LoadProblem != null) throw new IOException(now.LoadProblem ?? "请先安装运行前置。");
            if (now.States[latest] == ModState.External || now.States[latest] != expected.States[latest] ||
                (now.Versions.TryGetValue(latest, out var version) &&
                (!expected.Versions.TryGetValue(latest, out var prior) || version.Version != prior.Version)))
                throw new IOException("模组版本或启用状态已改变，请刷新后重试。");
        }

        internal static async Task UpgradeAsync(Library expected, Mod latest, string cache,
            IProgress<string> progress, CancellationToken token)
        {
            if (!expected.Outdated(latest)) throw new IOException("当前没有可用更新。");
            Check(expected, latest);
            string zip = await Downloads.FetchAsync(latest, cache, progress, token).ConfigureAwait(false);
            progress?.Report("正在核对安装文件、备份旧版…");
            Switch(expected, latest, zip, null, token);
        }

        internal static void Restore(Library expected, Mod latest, Backup backup)
        {
            if (backup == null) throw new ArgumentNullException(nameof(backup));
            Switch(expected, latest, null, backup, CancellationToken.None);
        }

        // Build a complete replacement outside mods. A committed backup remains discoverable
        // even if the process stops between the two same-volume directory renames.
        internal static void Switch(Library expected, Mod latest, string zip, Backup restore,
            CancellationToken token, Action afterBackup = null)
        {
            token.ThrowIfCancellationRequested();
            Check(expected, latest);
            string root = expected.Root, live = Live(root, latest);
            bool present = expected.Versions.TryGetValue(latest, out var old);
            if (restore == null && !expected.Outdated(latest)) throw new IOException("没有可升级的旧版。");
            if (restore != null)
            {
                restore = List(root, latest).FirstOrDefault(b => b.Folder == restore.Folder &&
                    b.Digest == restore.Digest && b.Version.Version == restore.Version.Version && b.Disabled == restore.Disabled)
                    ?? throw new IOException("备份记录已改变，请刷新后重试。");
                Verify(restore);
            }
            var target = restore?.Version ?? latest;
            bool disabled = present ? expected.States[latest] == ModState.Disabled : restore.Disabled;
            string manifest = disabled ? Library.Off : Library.On;
            var original = present ? new Tree(live, old, disabled) : null;
            string stage = Paths.At(root, ".mio-update-" + Guid.NewGuid().ToString("N").Substring(0, 16));
            if (Directory.Exists(stage)) throw new IOException("暂存目录已存在。");
            Directory.CreateDirectory(stage);
            string staged = Live(stage, latest);
            var scratch = new List<string>();
            bool movedOld = false, movedNew = false;
            Backup saved = null;
            Tree prepared = null;
            string record = null;
            try
            {
                if (restore == null)
                {
                    using var tx = new InstallTransaction(stage, latest);
                    Installer.Stage(tx, latest, zip, token);
                    tx.Commit(() => { });
                    scratch.AddRange(Directory.GetFiles(staged).Where(f => latest.Files.ContainsKey(Path.GetFileName(f)) ||
                        Installer.Documents.Contains(Path.GetFileName(f), Names)));
                    if (disabled)
                    {
                        string off = Paths.At(staged, Library.Off);
                        File.Move(Paths.At(staged, Library.On), off);
                        scratch.Add(off);
                    }
                }
                else
                {
                    Directory.CreateDirectory(staged);
                    Copy(target.Main, target.Main);
                    Copy(restore.Disabled ? Library.Off : Library.On, manifest);
                    void Copy(string from, string to)
                    {
                        string file = Paths.At(staged, to);
                        File.Copy(Paths.At(restore.Folder, from), file);
                        scratch.Add(file);
                    }
                }
                // Keep current player files, including changes made since the backup. A
                // current same-name document wins over the package or backup copy, so a
                // hand-edited README or release note is never replaced by an upgrade.
                string source = present ? live : restore.Folder;
                var extras = original ?? new Tree(source, target, disabled);
                foreach (string doc in Installer.Documents)
                {
                    string current = Paths.At(source, doc);
                    if (File.Exists(current))
                    {
                        string destination = Paths.At(staged, doc);
                        File.Copy(current, destination, true);
                        scratch.Add(destination);
                    }
                    else if (restore != null)
                    {
                        string oldDoc = Paths.At(restore.Folder, doc);
                        if (File.Exists(oldDoc) && !File.Exists(Paths.At(staged, doc)))
                        {
                            string destination = Paths.At(staged, doc);
                            File.Copy(oldDoc, destination);
                            scratch.Add(destination);
                        }
                    }
                }
                foreach (var entry in extras.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string name = entry.Key;
                    if (Names.Equals(name, target.Main) || Names.Equals(name, Library.On) || Names.Equals(name, Library.Off)
                        || Installer.Documents.Contains(name, Names)) continue;
                    string path = Paths.At(staged, name);
                    if (entry.Value == null) Directory.CreateDirectory(path);
                    else
                    {
                        File.Copy(Paths.At(source, name), path);
                        if (!Downloads.Matches(path, entry.Value)) throw new IOException("复制期间文件已改变。");
                    }
                    scratch.Add(path);
                }
                prepared = new Tree(staged, target, disabled);
                if (restore != null) Verify(restore);
                Check(expected, latest);
                token.ThrowIfCancellationRequested();
                if (present)
                {
                    string key = DateTime.UtcNow.ToString(Stamp, CultureInfo.InvariantCulture) + "-" +
                        Guid.NewGuid().ToString("N").Substring(0, 8);
                    record = Paths.At(Store(root, latest), key);
                    Directory.CreateDirectory(record);
                    saved = new Backup { Folder = Paths.At(record, "files"), Version = old,
                        Disabled = disabled, Digest = original.Digest };
                    foreach (string keyName in original.Entries.Keys) Paths.At(saved.Folder, keyName);
                    using (var stream = new FileStream(Paths.At(record, "index.txt"), FileMode.CreateNew, FileAccess.Write))
                    {
                        byte[] data = Encoding.UTF8.GetBytes(string.Join("\n", old.Id, old.Version, manifest, original.Digest));
                        stream.Write(data, 0, data.Length);
                        stream.Flush(true);
                    }
                    WritePending(root, latest, stage, record, live, "prepared");
                    if (Detection.Running()) throw new IOException("请先退出 MIO。");
                    Directory.Move(Paths.Check(live), Paths.Check(saved.Folder));
                    movedOld = true;
                    WritePending(root, latest, stage, record, live, "old-moved");
                    Verify(saved);
                    afterBackup?.Invoke();
                }
                if (new Tree(staged, target, disabled).Digest != prepared.Digest)
                    throw new IOException("暂存文件已改变。");
                if (Detection.Running()) throw new IOException("请先退出 MIO。");
                Directory.CreateDirectory(Paths.At(root, "mods"));
                Directory.Move(Paths.Check(staged), Paths.Check(live));
                movedNew = true;
                if (present) WritePending(root, latest, stage, record, live, "new-moved");
                var result = Library.Inspect(root);
                if (!result.Ready || result.LoadProblem != null || !result.Versions.TryGetValue(latest, out var installed) ||
                    installed.Version != target.Version || result.States[latest] != (disabled ? ModState.Disabled : ModState.Enabled) ||
                    new Tree(live, target, disabled).Digest != prepared.Digest)
                    throw new IOException("切换后的模组校验失败。" + result.LoadProblem);
                ClearPending(root);
            }
            catch (Exception failure) when (movedOld || movedNew)
            {
                try
                {
                    if (movedNew)
                    {
                        if (Detection.Running() || new Tree(live, target, disabled).Digest != prepared.Digest)
                            throw new IOException("模组正在使用或已改变。");
                        Directory.Move(Paths.Check(live), Paths.Check(staged));
                    }
                    if (movedOld) Directory.Move(Paths.Check(saved.Folder), Paths.Check(live));
                    ClearPending(root);
                }
                catch (Exception recovery)
                {
                    throw new IOException("未能自动撤销，已保留现场。请退出游戏后检查 " +
                        (saved?.Folder ?? live) + "\n" + recovery.Message, failure);
                }
                throw;
            }
            finally
            {
                // Delete only the GUID-named staging directory created by this operation.
                // A foreign directory at the same path is never recursively removed.
                try { RemoveOwned(stage); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
        }

        static void Clean(string name, bool directoryOnly = false)
        {
            try
            {
                string path = Paths.Check(name);
                if (Directory.Exists(path)) Directory.Delete(path, false);
                else if (!directoryOnly) File.Delete(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
    }
}
