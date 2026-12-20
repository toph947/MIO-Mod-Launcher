using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("MIO 模组启动器")]
[assembly: AssemblyProduct("MIO Mod Launcher")]
[assembly: AssemblyVersion("0.2.0.0")]
[assembly: AssemblyInformationalVersion("0.2.0-preview.1")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace MioLauncher
{
    internal sealed class Launcher
    {
        const string Title = "MIO 模组启动器";
        static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MioModLauncher");
        static readonly string SavedGame = Path.Combine(Home, "game-path.txt");
        static readonly string Cache = Path.Combine(Home, "cache");
        static readonly string SavedFeed = Path.Combine(Home, "catalog-v1.bin");
        static readonly Dictionary<string, BitmapImage> Images = new Dictionary<string, BitmapImage>();
        static readonly Brush Teal = Paint("#096E64"), Ink = Paint("#1B353B"), Muted = Paint("#526B72"),
            Warning = Paint("#944B17"), Pale = Paint("#E8F6F2");
        readonly Grid view;
        readonly Window window;
        readonly StackPanel rows;
        readonly DispatcherTimer monitor = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        Library library;
        bool installedOnly, busy, choosing;
        CancellationTokenSource pending;

        [STAThread]
        static void Main(string[] args)
        {
            try
            {
                using var single = new Mutex(true, @"Local\MioModLauncher.0", out bool first);
                if (!first)
                {
                    MessageBox.Show("启动器已打开，请切回现有窗口。", Title);
                    return;
                }
                var app = new Application();
                var shell = new Launcher();
                if (args.Contains("--left-monitor")) shell.OnLeftMonitor();
                app.Run(shell.window);
                GC.KeepAlive(single);
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动器遇到问题。\n" + ex.GetBaseException().Message, Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
        void OnLeftMonitor()
        {
            var display = System.Windows.Forms.Screen.AllScreens.OrderBy(s => s.Bounds.Left).First().WorkingArea;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.SourceInitialized += (_, __) =>
            {
                const uint noSizeOrFocus = 0x0001 | 0x0004 | 0x0010;
                var handle = new WindowInteropHelper(window).Handle;
                SetWindowPos(handle, IntPtr.Zero, display.Left + 12, display.Top + 12, 0, 0, noSizeOrFocus);
                var scale = VisualTreeHelper.GetDpi(window);
                int x = display.Left + Math.Max(0, (display.Width - (int)(window.Width * scale.DpiScaleX)) / 2);
                int y = display.Top + Math.Max(0, (display.Height - (int)(window.Height * scale.DpiScaleY)) / 2);
                SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, noSizeOrFocus);
            };
        }

        internal Launcher()
        {
            using var layout = Resource("Shell.xaml");
            view = (Grid)XamlReader.Load(layout);
            rows = Get<StackPanel>("Rows");
            var work = SystemParameters.WorkArea;
            window = new Window
            {
                Content = view, Title = "MIO Mod Launcher", MinWidth = Math.Min(760, work.Width),
                MinHeight = Math.Min(500, work.Height), Width = Math.Min(940, work.Width),
                Height = Math.Min(758, work.Height), WindowStartupLocation = WindowStartupLocation.CenterScreen,
                FontFamily = new FontFamily("Microsoft YaHei UI")
            };
            Get<Image>("Brand").Source = Icon("Orbit");
            Get<Image>("Drive").Source = Icon("Monitor");
            Get<Image>("EmptyIcon").Source = Icon("Package");
            Button("Locate").Content = Label("FolderOpen", "选择游戏");
            Button("Refresh").Content = Picture("RefreshCw", 16);
            Button("Vanilla").Content = Label("Gamepad2", "原版启动");
            Button("Launch").Content = Label("Play", "启动游戏");
            Button("Help").Content = Label("CircleHelp", "使用说明");
            Get<ScrollViewer>("Scroll").ScrollChanged += (_, __) =>
            {
                bool scrollbar = Get<ScrollViewer>("Scroll").ComputedVerticalScrollBarVisibility == Visibility.Visible;
                Get<Border>("ListHeader").Padding = new Thickness(18, 0,
                    18 + (scrollbar ? SystemParameters.VerticalScrollBarWidth : 0), 0);
            };
            Button("Help").Click += (_, __) => Help();
            Button("Locate").Click += async (_, __) => await Locate();
            Button("Refresh").Click += async (_, __) => await Reload(sync: true);
            Button("Browse").Click += (_, __) => SelectTab(false);
            Button("Mine").Click += (_, __) => SelectTab(true);
            Button("Explore").Click += (_, __) => SelectTab(false);
            Button("Cancel").Click += (_, __) => Cancel();
            Button("Prepare").Click += async (_, __) => await Install(null);
            Button("Vanilla").Click += async (_, __) => await Start(true);
            Button("Launch").Click += async (_, __) => await Start(false);
            window.PreviewKeyDown += async (_, e) =>
            {
                if (e.Key == Key.F5 && !busy) await Reload(sync: true);
                else if (e.Key == Key.Escape) Cancel();
            };
            window.Closing += (_, e) =>
            {
                if (!busy) { monitor.Stop(); return; }
                e.Cancel = true;
                Cancel();
                Status("正在结束当前操作，请稍后关闭。");
            };
            monitor.Tick += async (_, __) =>
            {
                if (!busy && !choosing && library != null && library.Running != Detection.Running()) await Reload();
            };
            window.Loaded += async (_, __) =>
            {
                await Reload(sync: true);
                monitor.Start();
            };
        }

        internal Grid View => view;
        T Get<T>(string name) where T : FrameworkElement => (T)view.FindName(name);
        Button Button(string name) => Get<Button>(name);
        static Stream Resource(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new FileNotFoundException("启动器缺少内置资源 " + name);
        static Brush Paint(string hex)
        {
            var result = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex);
            result.Freeze();
            return result;
        }
        static BitmapImage Icon(string name)
        {
            if (Images.TryGetValue(name, out var image)) return image;
            using var stream = Resource(name + ".png");
            image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            Images[name] = image;
            return image;
        }
        static Image Picture(string name, int size) => new Image { Width = size, Height = size, Source = Icon(name) };
        static StackPanel Label(string icon, string text)
        {
            var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(Picture(icon, 16));
            stack.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(7, 0, 0, 0) });
            System.Windows.Automation.AutomationProperties.SetName(stack, text);
            return stack;
        }

        void Status(string message, bool warn = false)
        {
            var status = Get<TextBlock>("Status");
            status.Text = message;
            status.Foreground = warn ? Warning : Muted;
        }

        void SetBusy(bool value, string message = null)
        {
            busy = value;
            rows.IsEnabled = !value;
            foreach (string id in new[] { "Locate", "Refresh", "Prepare", "Mine", "Browse", "Launch", "Vanilla", "Explore" })
                Button(id).IsEnabled = !value;
            Get<ProgressBar>("Progress").Visibility = value ? Visibility.Visible : Visibility.Hidden;
            Button("Cancel").Visibility = pending != null && value ? Visibility.Visible : Visibility.Collapsed;
            if (message != null) Status(message);
        }

        static string DetectGame(string selected)
        {
            if (!string.IsNullOrEmpty(selected) && File.Exists(Path.Combine(selected, "mio.exe"))) return selected;
            try
            {
                if (File.Exists(SavedGame) && new FileInfo(SavedGame).Length < 1024)
                {
                    string saved = File.ReadAllText(SavedGame).Trim();
                    if (saved.Length > 3 && saved[1] == ':' && saved[2] == '\\' &&
                        File.Exists(Path.Combine(saved, "mio.exe"))) return saved;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { }
            return Detection.FindGame();
        }

        async Task Sync(CancellationToken token)
        {
            var label = Get<TextBlock>("FeedStatus");
            label.Text = "正在检查模组更新…";
            label.Foreground = Muted;
            string result;
            try
            {
                var cached = await Task.Run(() => FeedCache.ReadCache(SavedFeed));
                if (cached != null) Catalog.Activate(cached);
                var feed = await Task.Run(() => Feed.FetchAsync(token), token);
                if (feed.Revision > Catalog.Active.Revision)
                {
                    try
                    {
                        await Task.Run(() => FeedCache.SaveCache(SavedFeed, feed), token);
                        var persisted = await Task.Run(() => FeedCache.ReadCache(SavedFeed), token);
                        if (persisted == null || persisted.Revision != feed.Revision ||
                            !Catalog.Activate(persisted))
                            throw new InvalidDataException("远程清单未能安全保存，仍使用当前清单。");
                        result = "清单已同步";
                        label.Foreground = Teal;
                        label.ToolTip = $"GitHub · 修订 {persisted.Revision} · F5 重新检测";
                    }
                    catch (Exception e) when (!(e is OperationCanceledException))
                    {
                        result = "使用现有清单";
                        label.ToolTip = "远程清单未持久化，未启用其中的新版本。" + e.Message;
                        label.Foreground = Warning;
                    }
                }
                else if (Catalog.Activate(feed))
                {
                    result = "清单已同步";
                    label.Foreground = Teal;
                    label.ToolTip = $"GitHub · 修订 {Catalog.Active.Revision} · F5 重新检测";
                }
                else
                {
                    result = "使用现有清单";
                    label.ToolTip = "已拒绝过期清单或历史版本变动。";
                    label.Foreground = Warning;
                }
            }
            catch (Exception e)
            {
                result = Catalog.Active == Feed.Bundled ? "使用内置清单" : "使用上次清单";
                label.ToolTip = (token.IsCancellationRequested ? "已跳过同步。" : e.Message) + "  按 F5 重试。";
                label.Foreground = Warning;
            }
            label.Text = result;
        }

        async Task Reload(string selected = null, string message = null, bool warning = false, bool sync = false)
        {
            if (busy) return;
            string keep = selected ?? library?.Root;
            using var source = new CancellationTokenSource();
            if (sync) pending = source;
            SetBusy(true, "正在检查游戏目录和前置…");
            Library result;
            try
            {
                if (sync)
                {
                    Button("Cancel").Content = "跳过检查";
                    Status("正在从 GitHub 检查模组更新…");
                    await Sync(source.Token);
                    Button("Cancel").Content = "取消下载";
                }
                result = await Task.Run(() => Library.Inspect(DetectGame(keep)));
            }
            catch (Exception e) { result = new Library(keep) { Problem = "检测失败。" + e.Message }; }
            pending = null;
            SetBusy(false);
            Render(result);
            if (message != null && (warning || result.Problem == null)) Status(message, warning);
        }

        async Task Locate()
        {
            var dialog = new OpenFileDialog { Title = "选择 MIO 游戏目录里的 mio.exe", Filter = "MIO 游戏程序|mio.exe",
                CheckFileExists = true, Multiselect = false, FileName = "mio.exe" };
            if (library?.Root != null) dialog.InitialDirectory = library.Root;
            if (dialog.ShowDialog(window) != true) return;
            if (!Path.GetFileName(dialog.FileName).Equals("mio.exe", StringComparison.OrdinalIgnoreCase)) return;
            string path = Path.GetDirectoryName(dialog.FileName);
            await Reload(path);
            if (!library.Game) return;
            try
            {
                Directory.CreateDirectory(Paths.Check(Home));
                File.WriteAllText(Paths.Check(SavedGame), path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Status("本次已选择游戏，但无法记住目录。", true);
            }
        }

        internal void Render(Library data)
        {
            library = data;
            var location = Get<TextBlock>("Location");
            location.Text = string.IsNullOrEmpty(data.Root) ? "尚未找到 MIO 游戏目录" : data.Root;
            location.ToolTip = location.Text;
            Get<Image>("Health").Source = Icon(data.Ready ? "CircleCheck" : data.Problem != null ? "TriangleAlert" : "Package");
            var deps = Get<TextBlock>("Dependencies");
            deps.Text = data.Problem != null ? data.Problem :
                string.Join("     ·     ", new[] { "Steam  r21756", data.Net ? ".NET 8 x64" : "待安装 .NET 8 x64",
                    data.Loader ? "Loader 2.0.3" : "待安装 Loader 2.0.3", data.Api ? "API 2.0.3" : "待安装 API 2.0.3" });
            deps.ToolTip = deps.Text;
            deps.Foreground = data.Problem != null ? Warning : Muted;
            Button("Prepare").Visibility = data.Ready || data.Problem != null ? Visibility.Collapsed : Visibility.Visible;
            Button("Prepare").IsEnabled = !data.Running;
            Button("Vanilla").IsEnabled = data.CanStart;
            Button("Launch").IsEnabled = data.CanStart && data.Ready && data.Active > 0 && data.LoadProblem == null;
            Button("Mine").Content = $"已安装  {data.Installed}";
            Button("Browse").Content = $"模组库  {Catalog.Mods.Length}";
            Status(data.Summary, data.Problem != null || data.LoadProblem != null);
            SelectTab(installedOnly, false);
        }

        internal void SelectTab(bool mine, bool reset = true)
        {
            if (library == null || busy) return;
            installedOnly = mine;
            if (reset) Get<ScrollViewer>("Scroll").ScrollToTop();
            Get<Border>("BrowseEdge").BorderBrush = mine ? Brushes.Transparent : Teal;
            Get<Border>("MineEdge").BorderBrush = mine ? Teal : Brushes.Transparent;
            Button("Browse").Foreground = mine ? Muted : Teal;
            Button("Mine").Foreground = mine ? Teal : Muted;
            Get<TextBlock>("Count").Text = library.UpdatesAvailable > 0 ? $"{library.UpdatesAvailable} 个可更新" :
                mine ? $"已启用 {library.Active} 个" :
                library.Game && library.Problem == null ? (library.Ready ? "运行前置已就绪" : "安装模组时自动补齐前置") : "Windows  x64";
            rows.Children.Clear();
            foreach (var mod in Catalog.Mods)
            {
                ModState state = library.States[mod];
                bool backups = library.Backups.TryGetValue(mod, out var history) && history.Any(b =>
                    !library.Versions.TryGetValue(mod, out var active) || b.Version.Version != active.Version);
                bool update = library.Outdated(mod);
                if (mine && ((state == ModState.Missing && !backups) || state == ModState.External)) continue;
                string status = state == ModState.Enabled ? "已启用" : state == ModState.Disabled ? "已停用" :
                    state == ModState.External ? "本地版本" : "未安装";
                string action = state == ModState.Enabled ? "停用" : state == ModState.Disabled ? "启用" :
                    state == ModState.External ? "查看详情" : "安装";
                bool editable = state == ModState.External || (library.Game && !library.Running && library.Problem == null);
                string current = library.Versions.TryGetValue(mod, out var found) ? found.Version : mod.Version;
                string extra = state == ModState.External ? null : update ? "更新" : backups ? "回退" : null;
                AddRow(mod.Icon, mod.Color, mod.Name, mod.Description, mod.Author,
                    state == ModState.External ? "未识别版本" : "v" + current, status,
                    action, editable, mod.Notes, async () =>
                    {
                        if (state == ModState.External) ShowInfo("保留本地版本", "检测到同名目录或其他位置的同 ID 模组。为保护现有安装，启动器不会覆盖或停用它。");
                        else if (state == ModState.Missing) await Install(mod);
                        else if (state == ModState.Disabled && !library.Ready) await Install(mod);
                        else await Toggle(mod, state == ModState.Disabled);
                    }, extra, () => ChooseVersion(mod),
                    update ? "可更新至 v" + mod.Version : "从本机备份恢复");
            }
            if (mine)
                foreach (var external in library.External)
                    AddRow("Puzzle", "#526B72", external.Name, "mods\\" + external.Folder, "手动安装", "仅查看",
                        external.Disabled ? "已停用" : "外部模组", "查看详情", true, external.Id,
                        () =>
                        {
                            ShowInfo(external.Name, $"位置  mods\\{external.Folder}\nID  {external.Id}\n\n启动器保留这些文件。请使用原安装方式管理此模组。");
                            return Task.CompletedTask;
                        });
            Get<StackPanel>("Empty").Visibility = rows.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        static TextBlock Text(string value, Brush color, double size, bool bold = false) =>
            new TextBlock { Text = value, Foreground = color, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };

        void AddRow(string icon, string color, string name, string description, string author, string version,
            string status, string action, bool editable, string notes, Func<Task> click, string extra = null,
            Func<Task> change = null, string hint = null)
        {
            var grid = new Grid { Margin = new Thickness(18, 0, 18, 0), MinHeight = 69 };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (int width in new[] { 134, 84, 152 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
            void Place(UIElement child, int column) { Grid.SetColumn(child, column); grid.Children.Add(child); }
            var info = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 9, 15, 9),
                ToolTip = description + "\n" + notes };
            info.Children.Add(new Border { CornerRadius = new CornerRadius(12), Background = Paint("#15" + color.Substring(1)),
                Child = Picture(icon, 24), Width = 44, Height = 44, Margin = new Thickness(0, 0, 14, 0) });
            var detail = Text(description, Muted, 12);
            detail.TextWrapping = TextWrapping.Wrap;
            detail.Margin = new Thickness(0, 4, 0, 0);
            info.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center,
                Children = { Text(name, Ink, 15, true), detail } });
            Place(info, 0);
            var number = Text(version, Muted, 12);
            number.Margin = new Thickness(0, 4, 0, 0);
            number.ToolTip = version;
            Place(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
                Children = { Text(author, Ink, 13), number } }, 1);
            var stateText = Text(status, status == "已启用" ? Teal : status == "本地版本" ? Warning : Muted, 12);
            if (status == "已启用")
            {
                var active = Label("CircleCheck", status);
                TextElement.SetForeground(active, Teal);
                Place(active, 2);
            }
            else Place(stateText, 2);
            bool add = action == "安装";
            var button = new Button { Width = extra == null ? 98 : 70,
                Content = add && extra == null ? Label("Download", action) : (object)action,
                Background = add ? Pale : Brushes.White, Foreground = add ? Teal : Ink, ToolTip = notes,
                BorderBrush = add ? Paint("#CCE9E1") : Paint("#D5E0E0"), IsEnabled = editable };
            System.Windows.Automation.AutomationProperties.SetName(button, action + name);
            button.Click += async (_, __) => await click();
            if (extra == null) Place(button, 3);
            else
            {
                var update = new Button { Width = 70, Content = extra, Background = Pale, Foreground = Teal,
                    BorderBrush = Paint("#B4E2D7"), ToolTip = hint, IsEnabled = editable, Margin = new Thickness(8, 0, 0, 0) };
                System.Windows.Automation.AutomationProperties.SetName(update, extra + name);
                update.Click += async (_, __) => await change();
                Place(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
                    Children = { button, update } }, 3);
            }
            rows.Children.Add(new Border { Child = grid, BorderBrush = Paint("#EAF0EF"),
                BorderThickness = new Thickness(0, 0, 0, 1) });
        }

        void Cancel()
        {
            if (pending == null) return;
            pending.Cancel();
            Button("Cancel").Visibility = Visibility.Collapsed;
            Status("正在取消，请稍候…");
        }

        async Task Run(string task, string success, Func<IProgress<string>, CancellationToken, Task> work, bool cancel = false)
        {
            if (busy) return;
            using var source = new CancellationTokenSource();
            if (cancel) pending = source;
            SetBusy(true, task);
            var progress = new Progress<string>(s =>
            {
                if (pending != source || source.IsCancellationRequested) return;
                Status(s);
                if (s.StartsWith("请在微软") || s.StartsWith("正在核对安装")) Button("Cancel").Visibility = Visibility.Collapsed;
            });
            bool failed = false;
            try { await Task.Run(() => work(progress, source.Token)); }
            catch (OperationCanceledException) { success = "已取消，尚未提交的安装文件已清理。"; }
            catch (Exception ex)
            {
                failed = true;
                success = ex is UnauthorizedAccessException ? "当前目录不可写，请检查游戏目录权限。" :
                    ex is Win32Exception win && win.NativeErrorCode == 1223 ? "已取消微软安装程序。" : ex.Message;
                ShowInfo("操作未完成", success);
            }
            finally { pending = null; SetBusy(false); }
            await Reload(message: success, warning: failed);
        }

        async Task Install(Mod mod)
        {
            var current = library;
            if (busy || current == null) return;
            List<Asset> plan;
            try { plan = current.Plan(mod); }
            catch (IOException ex) { ShowInfo("暂不能安装", ex.Message); await Reload(); return; }
            bool reenable = mod != null && current.States[mod] == ModState.Disabled;
            string list = string.Join("\n", plan.Select(a => "•  " + a.Name + (a is Mod m ? "  v" + m.Version : "") +
                "   (" + new Uri(a.Url).Host + ")"));
            string message = "将下载并安装以下组件\n\n" + list + "\n\n" +
                (plan.Contains(Catalog.Runtime) ? "请在微软窗口确认安装 .NET 8 x64。此旧版运行库已停止常规支持。\n\n" : "") +
                (mod != null ? mod.Notes + "\n\n" : "") +
                "模组会在游戏内运行，请只安装信任的内容。建议先备份存档。";
            if (MessageBox.Show(window, message, mod == null ? "安装运行前置" : (reenable ? "补齐前置并启用 " : "安装 ") + mod.Name,
                MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.OK) != MessageBoxResult.OK) return;
            await Run("正在准备下载…", mod == null ? "运行前置已就绪。" : $"{mod.Name} 已启用。下次启动游戏时加载。",
                async (progress, token) =>
                {
                    var installer = new Installer(Paths.Check(Cache));
                    await installer.InstallAsync(current.Root, mod, progress, token, plan);
                    if (reenable) current.Toggle(mod, true);
                }, true);
        }

        async Task ChooseVersion(Mod mod)
        {
            var current = library;
            if (busy || current == null) return;
            if (!current.Ready || current.LoadProblem != null)
            {
                ShowInfo("暂不能切换版本", current.LoadProblem ?? "请先点击「安装前置」，完成后再切换模组版本。");
                return;
            }
            bool installed = current.Versions.TryGetValue(mod, out var prior);
            var options = new ComboBox { Height = 34, VerticalContentAlignment = VerticalAlignment.Center };
            if (current.Outdated(mod)) options.Items.Add($"更新至 v{mod.Version}     {new Uri(mod.Url).Host}");
            if (current.Backups.TryGetValue(mod, out var backups))
                foreach (var item in backups.Where(x => x.Version.Version != prior?.Version)) options.Items.Add(item);
            if (options.Items.Count == 0) return;
            var dialog = new Window { Owner = window, Title = "切换版本", Width = 464, SizeToContent = SizeToContent.Height,
                FontFamily = window.FontFamily, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, Background = Brushes.White };
            var layout = new StackPanel { Margin = new Thickness(24) };
            dialog.Content = layout;
            layout.Children.Add(Text(mod.Name + (installed ? "  v" + prior.Version : "  未安装"), Ink, 18, true));
            var title = Text("选择新版或本机备份", Muted, 13);
            title.Margin = new Thickness(0, 18, 0, 7);
            layout.Children.Add(title);
            layout.Children.Add(options);
            var note = Text((installed ? "切换前会自动备份当前目录，并保留启用或停用状态。" : "将恢复备份中的模组和启用状态。") +
                "此操作不回退游戏存档或模组设置。\n\n备份保存在游戏目录的 .mio-backups 文件夹。\n" + mod.Notes, Muted, 13);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 14, 0, 22);
            layout.Children.Add(note);
            var cancel = new Button { Content = "取消", Width = 82, IsCancel = true,
                Style = (Style)view.FindResource("Base"), Margin = new Thickness(0, 0, 10, 0) };
            var confirm = new Button { Width = 128, Style = (Style)view.FindResource("Action") };
            options.SelectionChanged += (_, __) => confirm.Content = options.SelectedItem is Backup ? "从备份恢复" : "下载并更新";
            options.SelectedIndex = 0;
            confirm.Click += (_, __) => dialog.DialogResult = true;
            layout.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { cancel, confirm } });
            choosing = true;
            try { if (dialog.ShowDialog() != true) return; }
            finally { choosing = false; }
            if (options.SelectedItem is Backup backup)
                await Run("正在核对本地备份…", $"{mod.Name} 已恢复至 v{backup.Version.Version}。",
                    (_, __) => { Updates.Restore(current, mod, backup); return Task.CompletedTask; });
            else
                await Run("正在准备更新…", $"{mod.Name} 已更新至 v{mod.Version}，可点击「回退」恢复旧版。",
                    (progress, token) => Updates.UpgradeAsync(current, mod, Paths.Check(Cache), progress, token), true);
        }

        async Task Toggle(Mod mod, bool enable)
        {
            var current = library;
            await Run("正在更新模组状态…", mod.Name + (enable ? " 已启用。" : " 已停用，原有文件与设置已保留。"),
                (_, __) => { current.Toggle(mod, enable); return Task.CompletedTask; });
        }

        async Task Start(bool vanilla)
        {
            string root = library.Root;
            await Run("正在检查游戏文件…", vanilla ? "已请求原版启动。" : "已请求带模组启动。", async (_, __) =>
            {
                var info = Library.Inspect(root).StartInfo(vanilla);
                using var process = Process.Start(info);
                if (process == null) throw new IOException("游戏未能启动。请先打开 Steam。");
                await Task.Delay(1200);
                if (process.HasExited && !Detection.Running()) throw new IOException("游戏进程已退出，请确认 Steam 已启动并检查游戏完整性。");
            });
        }

        void ShowInfo(string title, string message) => MessageBox.Show(window, message, title,
            MessageBoxButton.OK, MessageBoxImage.Information);

        void Help()
        {
            using var reader = new StreamReader(Resource("LICENSE.txt"));
            var text = new TextBox
            {
                Text = "1   先打开 Steam，退出 MIO。未自动识别时，点击「选择游戏」并选中 mio.exe。\n\n" +
                    "2   在模组库点击「安装」。确认下载清单，等待自动补齐前置。如果弹出微软安装程序，请按提示完成安装。\n\n" +
                    "3   点击「启动游戏」加载已启用的模组。「原版启动」仅本次跳过 MIO Mod Loader。游戏运行时请先退出再调整模组。\n\n" +
                    "4   启动时自动检查新版，也可按 F5 刷新。网络异常时使用上次清单或内置清单。按 Esc 跳过同步或取消下载。\n\n" +
                    "5   在「已安装」中停用、启用或更新模组。点「回退」选择本机备份。有新版时，备份也在「更新」的下拉列表里。\n\n" +
                    "6   升级和回退会在游戏目录的 .mio-backups 下备份模组，保留当前开关状态。存档和 modconfig 不随之回退。外部模组仅列出。\n\n" +
                    "仅支持 Windows x64 的 Steam r21756。保留 Loader / API 2.0.3。若出现版本冲突，请先检查原安装，切勿直接覆盖。\n\n" +
                    string.Join("\n\n", Catalog.Mods.Select(m => m.Name + "    " + m.Author + "\n" + m.Notes)) +
                    "\n\n图标来源   Lucide\n\n" + reader.ReadToEnd(),
                IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Padding = new Thickness(20),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 14, Foreground = Ink
            };
            new Window { Owner = window, Title = "使用说明与致谢", Content = text, Width = Math.Min(560, window.ActualWidth),
                Height = Math.Min(550, window.ActualHeight), WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }
    }
}
