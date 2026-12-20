#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace MioLauncher
{
    internal static class Detection
    {
        private const string SteamKey = @"SOFTWARE\Valve\Steam";
        private const string GameManifest = "appmanifest_1672810.acf";
        private const string NetX64Key = @"SOFTWARE\dotnet\Setup\InstalledVersions\x64";

        internal static string? FindGame()
        {
            foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
                {
                    foreach (string value in new[] { "SteamPath", "InstallPath" })
                    {
                        string? steamRoot = ReadRegistryPath(hive, view, SteamKey, value);
                        if (steamRoot != null && FindInSteam(steamRoot) is string game)
                            return game;
                    }
                }
            }

            return null;
        }

        internal static string? FindInSteam(string steamRoot)
        {
            string? root = FullPath(steamRoot);
            if (root == null)
                return null;

            string? game = FindInLibrary(root);
            if (game != null)
                return game;

            var libraries = ReadKeyValues(Path.Combine(root, "steamapps", "libraryfolders.vdf"), "libraryfolders");
            if (libraries == null)
                return null;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
            foreach (var entry in libraries)
            {
                if (!int.TryParse(entry.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    continue;

                // 旧版将库路径直接写在编号后，新版将路径放在编号对象的 path 字段中。
                string? library = entry.Value as string;
                if (entry.Value is Dictionary<string, object> folder && folder.TryGetValue("path", out object path))
                    library = path as string;

                string? libraryRoot = FullPath(library);
                if (libraryRoot != null && visited.Add(libraryRoot) && FindInLibrary(libraryRoot) is string found)
                    return found;
            }

            return null;
        }

        internal static bool HasNet8()
        {
            if (!Environment.Is64BitOperatingSystem)
                return false;

            // x64 安装位置也登记在 32 位注册表视图中。
            string? registered = ReadRegistryPath(RegistryHive.LocalMachine, RegistryView.Registry32, NetX64Key, "InstallLocation");
            if (HasNet8In(registered))
                return true;

            string? programFiles = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(programFiles))
                programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            string? nativeProgramFiles = FullPath(programFiles);
            if (nativeProgramFiles == null)
                return false;

            string dotnet = Path.Combine(nativeProgramFiles, "dotnet");
            return HasNet8In(dotnet) || HasNet8In(Path.Combine(dotnet, "x64"));
        }

        internal static bool Running()
        {
            try
            {
                Process[] processes = Process.GetProcessesByName("mio");
                foreach (Process process in processes)
                    process.Dispose();
                return processes.Length != 0;
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || IsPathError(ex))
            {
                // 无法确认游戏已经退出时，维持运行状态以阻止后续文件操作。
                return true;
            }
        }

        // A failed process query must block writes in Running(), but cannot confirm a launch.
        internal static int? GameProcessId(string executable)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)); }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || IsPathError(ex))
            {
                return null;
            }
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase)
                            && !process.HasExited) return process.Id;
                    }
                    catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || IsPathError(ex))
                    {
                        // The first process can disappear while Steam is starting its replacement.
                    }
                }
                return null;
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        internal static async Task<bool> WaitForGameAsync(Func<int?> sample, Func<int, Task> delay)
        {
            // Allow a gap during Steam handoff. Require the same PID for at least 1.25 s.
            const int interval = 250, limit = 15000;
            int? previous = null;
            int stable = 0;
            for (int elapsed = 0; elapsed <= limit; elapsed += interval)
            {
                if (elapsed > 0) await delay(interval).ConfigureAwait(false);
                int? pid = sample();
                stable = pid.HasValue && pid == previous ? stable + interval : 0;
                if (stable >= 1250) return true;
                previous = pid;
            }
            return false;
        }

        internal static async Task<bool> StartGameAsync(ProcessStartInfo info)
        {
            using var process = Process.Start(info) ?? throw new IOException("游戏未能启动。请先打开 Steam。");
            return await WaitForGameAsync(() => GameProcessId(info.FileName), Task.Delay).ConfigureAwait(false);
        }

        private static string? FindInLibrary(string root)
        {
            string steamApps = Path.Combine(root, "steamapps");
            var manifest = ReadKeyValues(Path.Combine(steamApps, GameManifest), "AppState");
            if (manifest == null || !manifest.TryGetValue("appid", out object appId) || appId as string != "1672810" ||
                !manifest.TryGetValue("installdir", out object value) || value is not string directory)
                return null;

            if (string.IsNullOrWhiteSpace(directory) || directory.EndsWith(".", StringComparison.Ordinal) ||
                directory.EndsWith(" ", StringComparison.Ordinal) ||
                directory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;

            string? game = FullPath(Path.Combine(steamApps, "common", directory));
            return game != null && File.Exists(Path.Combine(game, "mio.exe")) ? game : null;
        }

        private static string? ReadRegistryPath(RegistryHive hive, RegistryView view, string keyPath, string name)
        {
            try
            {
                using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
                using RegistryKey? key = baseKey.OpenSubKey(keyPath);
                return key?.GetValue(name) as string;
            }
            catch (Exception ex) when (IsPathError(ex))
            {
                return null;
            }
        }

        private static string? FullPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            try
            {
                // 驱动器相对路径（如 C:Steam）和根相对路径（如 \Steam）都依赖当前目录。
                if ((Path.GetPathRoot(path)?.Length ?? 0) <= 2)
                    return null;

                return Path.GetFullPath(path);
            }
            catch (Exception ex) when (IsPathError(ex))
            {
                return null;
            }
        }

        private static bool IsPathError(Exception ex) =>
            ex is ArgumentException || ex is IOException || ex is NotSupportedException ||
            ex is SecurityException || ex is UnauthorizedAccessException;

        private static bool HasNet8In(string? root)
        {
            string? fullRoot = FullPath(root);
            if (fullRoot == null)
                return false;

            try
            {
                string framework = Path.Combine(fullRoot, "shared", "Microsoft.NETCore.App");
                foreach (string directory in Directory.EnumerateDirectories(framework))
                {
                    string name = Path.GetFileName(directory);
                    if (Version.TryParse(name, out Version version) && version.Major == 8 &&
                        version.Minor == 0 && version.Build >= 0 && version.Revision == -1 &&
                        name == version.ToString() &&
                        File.Exists(Path.Combine(directory, "System.Private.CoreLib.dll")) &&
                        IsX64Binary(Path.Combine(directory, "coreclr.dll")))
                        return true;
                }
            }
            catch (Exception ex) when (IsPathError(ex))
            {
                return false;
            }

            return false;
        }

        private static bool IsX64Binary(string path)
        {
            try
            {
                using var reader = new BinaryReader(File.OpenRead(path));
                if (reader.BaseStream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D)
                    return false;

                // PE 的 COFF Machine 字段区分 x64、x86 和 ARM64。
                reader.BaseStream.Position = 0x3C;
                int headerOffset = reader.ReadInt32();
                if (headerOffset < 0x40 || headerOffset > reader.BaseStream.Length - 6)
                    return false;

                reader.BaseStream.Position = headerOffset;
                return reader.ReadUInt32() == 0x00004550 && reader.ReadUInt16() == 0x8664;
            }
            catch (Exception ex) when (IsPathError(ex))
            {
                return false;
            }
        }

        private static Dictionary<string, object>? ReadKeyValues(string path, string rootName)
        {
            try
            {
                var reader = new KeyValuesReader(File.ReadAllText(path));
                var document = reader.ReadEntries(false, 0);
                return document.TryGetValue(rootName, out object root) ? root as Dictionary<string, object> : null;
            }
            catch (Exception ex) when (ex is InvalidDataException || IsPathError(ex))
            {
                return null;
            }
        }

        private sealed class KeyValuesReader
        {
            private readonly string text;
            private int position;

            internal KeyValuesReader(string text) => this.text = text;

            internal Dictionary<string, object> ReadEntries(bool nested, int depth)
            {
                if (depth > 64)
                    throw new InvalidDataException("Steam 配置对象的嵌套层数过多。");

                var entries = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    SkipTrivia();
                    if (nested ? Consume('}') : position == text.Length)
                        return entries;

                    string key = ReadText();
                    SkipTrivia();
                    entries[key] = Consume('{') ? ReadEntries(true, depth + 1) : ReadText();
                }
            }

            private string ReadText()
            {
                if (Consume('"'))
                {
                    var value = new StringBuilder();
                    while (position < text.Length)
                    {
                        char current = text[position++];
                        if (current == '"')
                            return value.ToString();

                        if (current == '\\' && position < text.Length &&
                            (text[position] == '\\' || text[position] == '"'))
                            current = text[position++];

                        value.Append(current);
                    }

                    throw new InvalidDataException("Steam 配置字符串缺少结束引号。");
                }

                int start = position;
                while (position < text.Length && !char.IsWhiteSpace(text[position]) &&
                       text[position] != '{' && text[position] != '}' && text[position] != '"')
                    position++;

                if (start == position)
                    throw new InvalidDataException("Steam 配置缺少键或值。");

                return text.Substring(start, position - start);
            }

            private void SkipTrivia()
            {
                while (position < text.Length)
                {
                    if (char.IsWhiteSpace(text[position]))
                    {
                        position++;
                    }
                    else if (text[position] == '/' && position + 1 < text.Length && text[position + 1] == '/')
                    {
                        position += 2;
                        while (position < text.Length && text[position] != '\r' && text[position] != '\n')
                            position++;
                    }
                    else
                    {
                        return;
                    }
                }
            }

            private bool Consume(char expected)
            {
                if (position == text.Length || text[position] != expected)
                    return false;

                position++;
                return true;
            }
        }
    }
}
