using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MioLauncher
{
    internal static class Checks
    {
        static int checks;
        static string area, scratch;
        static void Assert(bool condition, string test)
        {
            if (!condition) throw new InvalidOperationException("FAIL " + test);
            Console.WriteLine($"PASS {++checks}  {test}");
        }
        static void Blocked(Action action, string test)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is OperationCanceledException ||
                                        ex is InvalidOperationException || ex is UnauthorizedAccessException)
            {
                Assert(true, test + " / " + ex.GetType().Name);
                return;
            }
            throw new InvalidOperationException("FAIL expected refusal: " + test);
        }

        [STAThread]
        static int Main(string[] args)
        {
            // Isolated handoff fixture. No window, Steam, game executable or mod code.
            if (args.Length == 1 && args[0] == "--probe-exit") return 0;
            if (args.Length == 1 && args[0] == "--probe-running")
            {
                for (int i = 0; i < 200 && !File.Exists("probe.stop"); i++) Thread.Sleep(100);
                return 0;
            }
            if (args.Length != 1 && args.Length != 3)
            {
                Console.Error.WriteLine("Checks.exe <test-parent> [<mio.exe> <package-cache>]");
                return 2;
            }
            try
            {
                area = Paths.Check(args[0]);
                scratch = Paths.At(area, "mio-check-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(scratch);
                new Application();
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                Smoke();
                FeedChecks.Run(Assert);
                UpdateChecks.Run(Assert, scratch);
                ProductionStartup();
                if (args.Length == 3) Integrated(Paths.Check(args[1]), Paths.Check(args[2]));
                Console.WriteLine($"PASS {checks} checks completed.");
                return 0;
            }
            catch (Exception e)
            {
                for (var cause = e; cause != null; cause = cause.InnerException)
                    Console.Error.WriteLine(cause.GetType().Name + " " + cause.Message + "\n" + cause.StackTrace);
                return 1;
            }
            finally
            {
                if (scratch != null && Directory.Exists(scratch) && Paths.Check(scratch) == scratch &&
                    Path.GetDirectoryName(scratch) == area.TrimEnd('\\') && Path.GetFileName(scratch).StartsWith("mio-check-"))
                    Directory.Delete(scratch, true);
            }
        }

        static void ProductionStartup()
        {
            // Exercise the built release resources and the real startup event without
            // displaying a window, writing launcher preferences or starting MIO.
            var binary = Assembly.LoadFile(Path.GetFullPath(@"dist\MioModLauncher.exe"));
            Assert(!binary.GetManifestResourceNames().Any(x => x.EndsWith(".dll") || x.EndsWith(".zip")) &&
                   binary.GetType("MioLauncher.Checks") == null, "production EXE excludes tests and packages");
            Type type = binary.GetType("MioLauncher.Launcher", true);
            object instance = Activator.CreateInstance(type, true);
            object Field(string name) => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(instance);
            var window = (Window)Field("window");
            var view = (Grid)window.Content;
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var frame = new DispatcherFrame();
            var limit = DateTime.UtcNow.AddSeconds(20);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (_, __) =>
            {
                if (Field("library") != null || DateTime.UtcNow >= limit) frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            ((DispatcherTimer)Field("monitor")).Stop();
            Assert(!(bool)Field("busy") && ((StackPanel)view.FindName("Rows")).Children.Count == 5,
                "production startup and asynchronous auto-detection");
            ((Button)view.FindName("Mine")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert((bool)Field("installedOnly"), "production installed tab click");
            ((Button)view.FindName("Browse")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(!(bool)Field("installedOnly"), "production library tab click");
        }

        static void Smoke()
        {
            Assert(Catalog.Mods.Select(m => m.Id).Distinct().Count() == 5, "unique mod ids");
            Assert(Catalog.Mods.Cast<Asset>().Concat(new[] { Catalog.Api, Catalog.Loader, Catalog.Runtime }).All(
                a => Downloads.IsAllowed(new Uri(a.Url)) && a.Hash.Length == (a == Catalog.Runtime ? 128 : 64)), "pinned URLs and digests");
            Assert(!Downloads.IsAllowed(new Uri("http://github.com/x")) &&
                !Downloads.IsAllowed(new Uri("https://github.com.example.org/x")) &&
                !Downloads.IsAllowed(new Uri("https://github.com:444/x")), "reject wrong host, port and scheme");
            Blocked(() => Paths.At(scratch, "../outside"), "reject path escape");
            Assert(!Library.Inspect(null).CanStart, "missing game");
            var lib = new Library(@"D:\SteamLibrary\steamapps\common\MIO") { Game = true };
            Assert(lib.Plan(Catalog.Teleport).SequenceEqual(new Asset[] {
                Catalog.Runtime, Catalog.Loader, Catalog.Api, Catalog.Teleport }), "new PC receives all required packages");
            lib.Running = true;
            Blocked(() => lib.Plan(Catalog.Teleport), "running game blocks writes");
            lib.Running = false;
            lib.Net = true;
            lib.ProxySafe = true;
            var shell = new Launcher();
            shell.Render(lib);
            Assert(((StackPanel)shell.View.FindName("Rows")).Children.Count == 5, "load embedded WPF layout and icons");
            Render(shell, "library", 924, 711);
            Assert(((ScrollViewer)shell.View.FindName("Scroll")).ScrollableHeight == 0,
                "default window shows all five packages");
            shell.SelectTab(true);
            Assert(((StackPanel)shell.View.FindName("Rows")).Children.Count == 0 &&
                ((StackPanel)shell.View.FindName("Empty")).Visibility == Visibility.Visible, "empty installed tab");
            lib.Api = lib.Loader = true;
            lib.States[Catalog.Teleport] = ModState.Enabled;
            lib.States[Catalog.Mods[1]] = ModState.Disabled;
            shell.Render(lib);
            Assert(((StackPanel)shell.View.FindName("Rows")).Children.Count == 2 &&
                ((Button)shell.View.FindName("Launch")).IsEnabled, "installed and disabled filter, launch button");
            Render(shell, "installed", 744, 458);
            shell.SelectTab(false);
            Render(shell, "preview", 924, 711);
            Render(shell, "compact", 744, 458);
            shell.Render(Library.Inspect(null));
            Assert(!((Button)shell.View.FindName("Launch")).IsEnabled &&
                !((Button)shell.View.FindName("Vanilla")).IsEnabled, "missing game disables launch buttons");
            TestSteam();
            TestHandoff();
            Rollback();
        }

        static void Render(Launcher shell, string name, int width, int height)
        {
            var grid = shell.View;
            grid.Measure(new Size(width, height));
            grid.Arrange(new Rect(0, 0, width, height));
            grid.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(grid);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory("build");
            using var output = File.Create(Path.Combine("build", name + ".png"));
            png.Save(output);
        }

        static void TestSteam()
        {
            var steam = Path.Combine(scratch, "Steam");
            var library = Path.Combine(scratch, "中文 游戏库");
            string vdf = Path.Combine(Directory.CreateDirectory(Path.Combine(steam, "steamapps")).FullName, "libraryfolders.vdf");
            string acf = Path.Combine(library, "steamapps", "appmanifest_1672810.acf");
            string game = Directory.CreateDirectory(Path.Combine(library, "steamapps", "common", "MIO")).FullName;
            File.WriteAllText(Path.Combine(game, "mio.exe"), "stub");
            string path = library.Replace("\\", "\\\\");
            File.WriteAllText(vdf, "\"libraryfolders\" { \"1\" { \"path\" \"" + path + "\" } }");
            File.WriteAllText(acf, "\"AppState\" { \"appid\" \"1672810\" \"installdir\" \"MIO\" }");
            Assert(Detection.FindInSteam(steam) == game, "non-default Steam library and Unicode path");
            File.WriteAllText(vdf, "LibraryFolders { \"12\" \"" + path + "\" }");
            Assert(Detection.FindInSteam(steam) == game, "legacy VDF");
            File.WriteAllText(acf, "AppState { appid 1 installdir MIO }");
            Assert(Detection.FindInSteam(steam) == null, "different Steam app id");
            File.WriteAllText(acf, "AppState { appid 1672810 installdir MIO");
            Assert(Detection.FindInSteam(steam) == null, "truncated ACF");
            File.WriteAllText(vdf, "libraryfolders { \"bad");
            Assert(Detection.FindInSteam(steam) == null, "truncated VDF");
            Assert(!Library.Inspect(game).Game, "unrecognized game build blocked");
        }

        static void TestHandoff()
        {
            int elapsed = 0;
            bool Observe(Func<int, int?> pid)
            {
                elapsed = 0;
                return Detection.WaitForGameAsync(() => pid(elapsed), ms =>
                {
                    elapsed += ms;
                    return Task.CompletedTask;
                }).GetAwaiter().GetResult();
            }
            Assert(Observe(_ => 1) && elapsed == 1250, "first game process remains active");
            Assert(Observe(t => t < 500 ? 1 : t < 3500 ? null : 2) && elapsed == 4750,
                "Steam replacement after a three-second gap");
            Assert(Observe(t => t < 1000 ? 1 : 2) && elapsed == 2250, "new PID restarts stability check");
            Assert(!Observe(t => t < 750 ? 1 : null) && elapsed == 15000, "short process followed by timeout");
            Assert(!Observe(t => t < 14500 ? null : 2) && elapsed == 15000, "late appearance is not yet stable");
            Assert(!Observe(_ => null) && elapsed == 15000, "unavailable process info never confirms startup");

            string path = Path.Combine(scratch, "LaunchProbe.exe");
            ProcessStartInfo Probe(string arg) => new ProcessStartInfo(path, arg)
                { WorkingDirectory = scratch, UseShellExecute = false, CreateNoWindow = true };
            bool refused = false;
            try { Detection.StartGameAsync(Probe("--probe-exit")).GetAwaiter().GetResult(); }
            catch (System.ComponentModel.Win32Exception) { refused = true; }
            Assert(refused, "missing executable preserves Process.Start failure");
            File.Copy(Assembly.GetExecutingAssembly().Location, path);
            var handoff = Detection.StartGameAsync(Probe("--probe-exit"));
            Thread.Sleep(1750);
            using var replacement = Process.Start(Probe("--probe-running"));
            try
            {
                bool confirmed = handoff.GetAwaiter().GetResult();
                bool sameName = Detection.GameProcessId(Path.Combine(scratch, "other", "LaunchProbe.exe")).HasValue;
                bool correctPath = Detection.GameProcessId(path) == replacement.Id;
                Assert(confirmed && correctPath && !sameName, "live process handoff only accepts the selected path");
            }
            finally
            {
                File.WriteAllText(Path.Combine(scratch, "probe.stop"), "");
                replacement.WaitForExit();
            }
        }

        static void Rollback()
        {
            string root = Directory.CreateDirectory(Path.Combine(scratch, "transaction")).FullName;
            using var stream = new MemoryStream();
            using (var output = new ZipArchive(stream, ZipArchiveMode.Create, true))
            {
                using var file = new StreamWriter(output.CreateEntry("doc").Open());
                file.Write("new data");
            }
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            string existing = Path.Combine(root, "existing.txt");
            using (var tx = new InstallTransaction(root))
            {
                tx.Stage(zip.GetEntry("doc"), "new/first.txt", null);
                tx.Stage(zip.GetEntry("doc"), "existing.txt", null);
                File.WriteAllText(existing, "user");
                Blocked(() => tx.Commit(() => { }), "late collision during commit");
                Assert(File.ReadAllText(existing) == "user" && !Directory.Exists(Path.Combine(root, "new")),
                    "preserve original and roll back new file");
            }
            var mod = Catalog.Teleport;
            string folder = Path.Combine(root, "mods", mod.Folder);
            using (var tx = new InstallTransaction(root, mod))
            {
                tx.Stage(zip.GetEntry("doc"), "mods/" + mod.Folder + "/mod.json", null);
                tx.Stage(zip.GetEntry("doc"), "mods/" + mod.Folder + "/README.md", null);
                Assert(!Directory.Exists(folder), "incomplete mod is not exposed to loader");
                Blocked(() => tx.Commit(() =>
                {
                    if (!File.Exists(Path.Combine(folder, "mod.json")) || !File.Exists(Path.Combine(folder, "README.md")))
                        throw new Exception("missing committed mod files");
                    throw new IOException("intentional");
                }), "post-install error after entire mod directory committed");
                Assert(!Directory.Exists(folder), "entire mod rolled back");
            }
            using (var tx = new InstallTransaction(root, mod))
            {
                tx.Stage(zip.GetEntry("doc"), "mods/" + mod.Folder + "/mod.json", null);
                Directory.CreateDirectory(folder);
                string userFile = Path.Combine(folder, "player.txt");
                File.WriteAllText(userFile, "my data");
                Blocked(() => tx.Commit(() => { }), "late mod folder conflict");
                Assert(File.ReadAllText(userFile) == "my data" && !File.Exists(Path.Combine(folder, "mod.json")),
                    "preserve concurrent installation");
                File.Delete(userFile);
                Directory.Delete(folder);
                Directory.Delete(Path.GetDirectoryName(folder));
            }
            using (var tx = new InstallTransaction(root))
            {
                tx.Stage(zip.GetEntry("doc"), "other/one.txt", null);
                tx.Stage(zip.GetEntry("doc"), "other/two.txt", null);
                Blocked(() => tx.Commit(() => throw new IOException("intentional")), "reject post-install failure");
                Assert(!Directory.Exists(Path.Combine(root, "other")), "post-install rollback");
            }
            Assert(!Directory.EnumerateDirectories(root).Any(), "no leftover transaction folders");
        }

        static void Integrated(string exe, string cache)
        {
            Assert(Detection.HasNet8() && !Detection.Running(), "integration requires .NET 8 x64 and closed game");
            Assert(Downloads.Matches(exe, Catalog.GameHash), "real Steam game digest");
            var location = Detection.FindGame();
            if (location != null)
            {
                var live = Library.Inspect(location);
                Console.WriteLine($"Read-only Steam detection: game={live.Game}, ready={live.Ready}, managed={live.Installed-live.External.Count}, external={live.External.Count}, issue={live.Problem}");
                Assert(live.Game, "read-only real game detection");
            }
            string root = Directory.CreateDirectory(Path.Combine(scratch, "独立 MIO")).FullName;
            File.Copy(exe, Path.Combine(root, "mio.exe"));
            string proxy = Path.Combine(root, Catalog.Proxy);
            string gameDoc = Path.Combine(root, "INSTALL.txt");
            File.WriteAllText(gameDoc, "existing user document");
            var installer = new Installer(cache);
            var original = Library.Inspect(root);
            Assert(original.Game && !original.Loader && !original.Api && original.CanStart, "clean Steam install");
            Blocked(() => installer.InstallAsync(root, Catalog.Teleport, null, CancellationToken.None,
                new List<Asset> { Catalog.Teleport }).GetAwaiter().GetResult(), "require confirmation for new dependencies");
            Assert(original.StartInfo(true).Arguments == "--vanilla", "vanilla launch arguments only");
            Blocked(() => original.StartInfo(false), "modded start requires installed mods");
            File.WriteAllText(proxy, "another loader");
            Blocked(() => Library.Inspect(root).Plan(Catalog.Teleport), "unknown proxy");
            Assert(!Library.Inspect(root).CanStart && File.ReadAllText(proxy) == "another loader", "unknown proxy retained");
            File.Delete(proxy);
            var alt = Directory.CreateDirectory(Path.Combine(root, "mods", "my-original-mod")).FullName;
            string ext = Path.Combine(alt, Library.On);
            File.WriteAllText(ext, "{invalid");
            var bad = Library.Inspect(root);
            Assert(bad.Problem != null && bad.CanStart, "invalid external manifest blocks changes only");
            string manifest = "{\"id\":\"" + Catalog.Teleport.Id + "\",\"name\":\"external\",\"main\":\"user.dll\"}";
            File.WriteAllText(ext, manifest);
            Blocked(() => Library.Inspect(root).Plan(Catalog.Teleport), "same id in other folder");
            Assert(File.ReadAllText(ext) == manifest, "external mod retained");
            File.Delete(ext);
            string corrupt = Path.Combine(root, "bad.zip");
            File.WriteAllText(corrupt, "truncated");
            Blocked(() => Installer.Apply(root, Catalog.Teleport, new Dictionary<Asset, string> { [Catalog.Loader] = corrupt },
                CancellationToken.None), "wrong package hash");
            Assert(!File.Exists(proxy) && !Directory.Exists(Path.Combine(root, Catalog.LoaderDir)), "no game writes on corrupt package");
            Blocked(() => installer.InstallAsync(root, Catalog.Teleport, null, new CancellationToken(true)).GetAwaiter().GetResult(), "cancel before download");
            foreach (var mod in Catalog.Mods)
            {
                installer.InstallAsync(root, mod, null, CancellationToken.None).GetAwaiter().GetResult();
                var lib = Library.Inspect(root);
                Assert(lib.Ready && lib.States[mod] == ModState.Enabled, "install and verify " + mod.Folder);
                Assert(lib.Plan(mod).Count == 0, "idempotent " + mod.Folder);
                lib.Toggle(mod, false);
                Assert(Library.Inspect(root).States[mod] == ModState.Disabled, "disable " + mod.Folder);
                lib.Toggle(mod, true);
                Assert(Library.Inspect(root).States[mod] == ModState.Enabled, "enable " + mod.Folder);
            }
            string map = Path.Combine(root, "mods", Catalog.Teleport.Folder);
            Assert(!File.Exists(Path.Combine(map, "Install.ps1")) && File.Exists(Path.Combine(map, "LICENSE")) &&
                File.Exists(Path.Combine(map, "THIRD_PARTY_NOTICES.md")), "skip scripts, keep notices");
            Assert(File.ReadAllText(gameDoc) == "existing user document", "preserve game documentation");
            var final = Library.Inspect(root);
            Assert(final.Active == 5 && final.StartInfo(false).WorkingDirectory == root && final.StartInfo(false).Arguments == "",
                "modded launch targets chosen folder without launching");
            TestUpgradeAndRollback(root, cache);
            File.WriteAllText(ext, "{\"id\":\"local.other\",\"name\":\"external\",\"main\":\"user.dll\",\"dependencies\":[\"" + Catalog.Teleport.Id + "\"]}");
            Blocked(() => final.Toggle(Catalog.Teleport, false), "protect dependent external mod");
            File.Delete(ext);
            File.WriteAllText(Path.Combine(map, Library.Off), "other file");
            Blocked(() => final.Toggle(Catalog.Teleport, false), "reserved filename conflict");
            File.Delete(Path.Combine(map, Library.Off));
            string binds = Path.Combine(root, Catalog.LoaderDir, "MioBinds.dll");
            File.Delete(binds);
            installer.InstallAsync(root, null, null, CancellationToken.None).GetAwaiter().GetResult();
            Assert(Library.Inspect(root).Ready && Downloads.Matches(binds, Catalog.LoaderFiles["mio-mod-loader/MioBinds.dll"]),
                "repair missing loader component");
            File.AppendAllText(binds, "different build");
            Blocked(() => Library.Inspect(root).Plan(Catalog.Mods[0]), "block changed dependency");
            Assert(!Directory.GetDirectories(root, ".mio-stage-*").Any(), "no leftover game stages");
        }

        static void TestUpgradeAndRollback(string root, string cache)
        {
            string oldZip = Path.Combine(Path.GetDirectoryName(cache), "historical", "NativeMapTeleport-0.2.7-beta.1.zip");
            Assert(File.Exists(oldZip), "historical teleport package available for update test");
            string extracted = Path.Combine(scratch, "old-teleport");
            Directory.CreateDirectory(extracted);
            ZipFile.ExtractToDirectory(oldZip, extracted);
            string map = Path.Combine(root, "mods", Catalog.Teleport.Folder);
            File.WriteAllText(Path.Combine(map, "README.md"), "user-edited README");
            File.Copy(Path.Combine(extracted, Catalog.Teleport.Main), Path.Combine(map, Catalog.Teleport.Main), true);
            File.Copy(Path.Combine(extracted, "mod.json"), Path.Combine(map, "mod.json"), true);
            var old = Library.Inspect(root);
            Assert(old.Versions[Catalog.Teleport].Version == "0.2.7-beta.1", "detect installed historical teleport version");
            Updates.UpgradeAsync(old, Catalog.Teleport, cache, null, CancellationToken.None).GetAwaiter().GetResult();
            var upgraded = Library.Inspect(root);
            Assert(upgraded.Versions[Catalog.Teleport].Version == Catalog.Teleport.Version &&
                upgraded.Backups[Catalog.Teleport].Any(x => x.Version.Version == "0.2.7-beta.1") &&
                File.ReadAllText(Path.Combine(map, "README.md")) == "user-edited README",
                "upgrade backs up historical version and preserves user README");
            upgraded.Toggle(Catalog.Teleport, false);
            var disabled = Library.Inspect(root);
            var backup = disabled.Backups[Catalog.Teleport].First(x => x.Version.Version == "0.2.7-beta.1");
            Updates.Restore(disabled, Catalog.Teleport, backup);
            var restored = Library.Inspect(root);
            Assert(restored.Versions[Catalog.Teleport].Version == "0.2.7-beta.1" &&
                restored.States[Catalog.Teleport] == ModState.Disabled &&
                File.ReadAllText(Path.Combine(map, "README.md")) == "user-edited README",
                "rollback restores version and disabled state while preserving user README");
        }
    }
}
