using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PortKiller.Features.KernelDiagnostics;
using PortKiller.Features.Settings;
using PortKiller.Features.Updates;
using PortKiller.Models;
using PortKiller.Modules.Ports;
using PortKiller.Native;
using PortKiller.Services;
using PortKiller.Updates;
using PortKiller.Views;
using SkiaSharp;

namespace PortKiller.Regression;

/// <summary>不显示窗口、不注入系统输入；通过固定数据、正式 XAML 和离屏位图验收显示绑定。</summary>
internal static class MockScreenshotChecks
{
    internal static async Task RunAsync(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var screenshots = new List<string>();
        var scanner = new MockScanner();
        var services = new PortToolServices(scanner, new ProcessManagerService(),
            new ProcessDetailService(), new HttpSysDiagnosticService());
        using var runtime = DesktopTestRuntime.Create(services);
        var ports = runtime.ViewModel;
        var rows = new[]
        {
            Row(80, 4, "System", MibTcpState.Listen, true),
            Row(443, 4, "System", MibTcpState.Listen, true),
            Row(3000, 41001, "Mock.Web.exe", MibTcpState.Listen),
            Row(5432, 41002, "Mock.Database.exe", MibTcpState.Listen),
            Row(8080, 41003, "Mock.Api.exe", MibTcpState.Listen),
            Row(9000, 41004, "Mock.Client.exe", MibTcpState.Established),
            Row(9001, 0, "Mock.Closed.exe", MibTcpState.TimeWait)
        };
        // 不启动工作区或详情查询；快照、列表与详情均使用明确的固定输入。
        runtime.Snapshots.Publish(rows);
        foreach (var row in rows) ports.FilteredItems.Add(row);
        ports.TotalCount = ports.FilteredCount = rows.Length;
        ports.ListeningCount = 5; ports.EstablishedCount = 1; ports.TimeWaitCount = 1; ports.KernelCount = 2;
        ports.ScanDurationText = "1.0 ms";
        runtime.Hud.IsHudVisible = true;
        Program.Assert(runtime.Hud.HudRows.Count == 4, "Mock HUD 未限制为共享快照的前四个监听端口。");
        var main = new MainWindow { DataContext = runtime.Shell, ShowActivated = false };
        var previousTheme = Application.Current!.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current.RequestedThemeVariant = theme;
                // 确保每轮主题验收都有完整的 7 条模拟数据，不受上一轮切换视图触发空筛选的影响。
                if (ports.FilteredItems.Count != rows.Length)
                {
                    ports.FilteredItems.Clear();
                    foreach (var row in rows) ports.FilteredItems.Add(row);
                    ports.TotalCount = ports.FilteredCount = rows.Length;
                    ports.ListeningCount = 5; ports.EstablishedCount = 1; ports.TimeWaitCount = 1; ports.KernelCount = 2;
                }
                runtime.Shell.Select("ports");
                runtime.Inspector.InspectorVisible = false;
                await Capture(main, new Size(1360, 840), $"{theme}-Ports", output, screenshots);
                Program.Assert(RenderedTexts(main).Any(t => t.Text == "Mock.Web.exe"),
                    "Mock 列表没有呈现固定进程数据。");
                Application.Current.TryGetResource("BgCard", theme, out var cardBrush);
                using (var image = SKBitmap.Decode(screenshots[^1]))
                foreach (var pill in main.GetVisualDescendants().OfType<Button>()
                    .Where(btn => btn.Classes.Contains("statPill") && !btn.Classes.Contains("active")))
                {
                    var origin = pill.TranslatePoint(new Point(4, pill.Bounds.Height / 2), (Control)main.Content!)!.Value;
                    var actual = image.GetPixel((int)origin.X, (int)origin.Y);
                    var expected = ((ISolidColorBrush)cardBrush!).Color;
                    Program.Assert(actual.Red == expected.R && actual.Green == expected.G && actual.Blue == expected.B,
                        "Mock 统计胶囊截图残留了上一主题的动画颜色。");
                }
                ports.IsWatchPanelOpen = true;
                ports.FavoritePortText = "3000";
                ports.FavoriteNote = "Mock 开发服务";
                await Capture(main, new Size(1100, 760), $"{theme}-PortWatch", output, screenshots);
                Program.Assert(main.GetVisualDescendants().OfType<TextBox>().Any(input => input.IsVisible && input.Text == "Mock 开发服务"),
                    "Mock 收藏编辑未完成绑定。");
                ports.IsWatchPanelOpen = false;
                var inspector = runtime.Inspector;
                inspector.ShowProcessResources = true;
                inspector.InspResourceText = "CPU 2.0% · 工作集 24.0 MiB · 私有内存 18.0 MiB";
                inspector.InspAccountText = @"MOCK\Developer";
                inspector.InspServiceText = "LocalWeb";
                inspector.InspName = "Mock.Web.exe"; inspector.InspApplicationName = "Mock Web Service";
                inspector.InspMeta = "PID 41001 · 端口 3000"; inspector.InspPillText = "LISTENING";
                inspector.InspExePath = @"C:\Mock\Mock.Web.exe"; inspector.InspStartTime = "2026-11-14 08:00:00";
                inspector.InspParent = "Mock.Host.exe (41000)"; inspector.InspPillListening = true;
                inspector.InspectorVisible = true;
                await Capture(main, new Size(1360, 840), $"{theme}-Inspector", output, screenshots);
                Program.Assert(RenderedTexts(main).Any(t => t.Text == inspector.InspExePath),
                    "Mock 详情没有呈现独立 Inspector 状态。");
                inspector.InspectorVisible = false;

                runtime.Shell.SwitchToolCommand.Execute("settings");
                foreach (string tab in new[] { "startup", "appearance", "fonts", "engine" })
                {
                    runtime.SettingsViewModel.SettingsTab = tab;
                    if (tab == "fonts")
                        await TypographyService.FontListCompletion.WaitAsync(TimeSpan.FromSeconds(10));
                    await Capture(main, new Size(1360, 840), $"{theme}-Settings-{tab}", output, screenshots);
                    Program.Assert(main.GetVisualDescendants().OfType<SettingsView>().Single().IsVisible,
                        "Shell 导航没有显示独立设置页面。");
                    var body = main.GetVisualDescendants().OfType<SettingsView>().Single()
                        .GetVisualDescendants().OfType<ScrollViewer>().First();
                    Program.Assert(body.GetVisualDescendants().OfType<TextBlock>()
                        .Any(text => RenderedTexts(main).Contains(text) && text.Bounds.Width > 0 && text.Bounds.Height > 0),
                        "Mock 设置正文没有完成离屏布局：" + tab);
                }
                runtime.Shell.Select("ports");
                // 切回端口页后的两组截图使用相同输入，不依赖切页是否重算列表。
                if (ports.FilteredItems.Count != rows.Length)
                {
                    ports.FilteredItems.ApplySnapshot(rows);
                    ports.FilteredCount = rows.Length;
                }
                ports.ExitConfirmText = "Mock：退出将停止当前监控任务。";
                ports.IsExitConfirmVisible = true;
                await Capture(main, new Size(1360, 840), $"{theme}-ExitConfirmation", output, screenshots);
                Program.Assert(main.FindControl<ContentControl>("ExitCard")!.IsVisible,
                    "Mock 退出确认模板未显示。");
                ports.CancelExitCommand.Execute(ports.ExitConfirmationId);
                Program.Assert(!ports.IsExitConfirmVisible, "Mock 取消退出没有清理确认状态。");

                // 独立诊断视图不 Activate，避免调用真实的静态 Windows 服务状态查询。
                var kernel = runtime.Kernel;
                kernel.KernelEmpty = false; kernel.KernelHeading = "检测到 2 个内核级端口占用";
                kernel.KernelSubheading = "Mock：80 / 443 由 HTTP.sys 持有";
                foreach (var row in rows.Take(2)) kernel.KernelItems.Add(row);
                kernel.CanExportReport = true;
                kernel.DiagnosticReport = "Mock HTTP.sys 报告\n端口 80：固定 URLACL 示例\n未执行系统命令或服务变更。";
                Application.Current.TryGetResource("BgBase", theme, out var background);
                var diagnostic = new MainWindow { Content = new Border { Background = (IBrush)background!,
                    Child = new KernelDiagnosticsView { DataContext = kernel } }, ShowActivated = false };
                try
                {
                    await Capture(diagnostic, new Size(1180, 700), $"{theme}-KernelOccupied", output, screenshots);
                    kernel.KernelEmpty = true; kernel.KernelHeading = "未检测到内核级端口占用";
                    await Capture(diagnostic, new Size(1180, 700), $"{theme}-KernelEmpty", output, screenshots);
                }
                finally { diagnostic.PrepareClose(); diagnostic.Close(); kernel.KernelItems.Clear(); }

                var hud = new HudWindow { DataContext = runtime.Hud };
                try { await Capture(hud, new Size(344, 330), $"{theme}-HUD", output, screenshots); }
                finally { hud.DataContext = null; hud.Close(); }

                var licenses = new FontLicensesWindow();
                try
                {
                    var documents = licenses.FindControl<ListBox>("FontDocuments")!;
                    foreach (var document in licenses.ViewModel.Documents)
                    {
                        documents.SelectedItem = document;
                        Program.Assert(document.Text.Length > 100, "内嵌字体授权原文缺失。");
                        await Capture(licenses, new Size(940, 700), $"{theme}-FontLicense-{screenshots.Count}", output, screenshots);
                    }
                }
                finally { licenses.Close(); }

                await CheckUpdates(theme, output, screenshots);
            }
            var buttons = main.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("wctl") || b.Classes.Contains("wctl-close")).ToArray();
            Program.Assert(buttons.Length == 3, "标题栏未同时包含三个窗口按钮。");
            foreach (var button in buttons)
            {
                ((IPseudoClasses)button.Classes).Set(":pointerover", true);
                try
                {
                    await Task.Delay(140);
                    await Capture(main, new Size(1180, 700), "Dark-TitleHover-" + Array.IndexOf(buttons, button), output, screenshots);
                    using var image = SKBitmap.Decode(screenshots[^1]);
                    var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, 0), (Control)main.Content!)!.Value;
                    Application.Current.TryGetResource("WctlHover", ThemeVariant.Dark, out var hover);
                    var expected = button.Classes.Contains("wctl-close") ? Color.Parse("#E81123") : ((ISolidColorBrush)hover!).Color;
                    var pixel = image.GetPixel((int)point.X, 0);
                    Program.Assert(pixel.Red == expected.R && pixel.Green == expected.G && pixel.Blue == expected.B,
                        "Mock 标题栏按钮悬停未覆盖窗口第 0 行像素。");
                }
                finally { ((IPseudoClasses)button.Classes).Set(":pointerover", false); }
            }
            Program.Assert(!main.IsVisible && !runtime.HasStarted && scanner.Queries == 0,
                "Mock 截图意外显示主窗口、启动 Runtime 或查询真实进程快照。");
            await File.WriteAllLinesAsync(Path.Combine(output, "screenshots.sha256"), screenshots
                .Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) + "  " + Path.GetFileName(path)));
            Console.WriteLine($"PASS Mock 离屏截图 {screenshots.Count} 张：端口、详情、设置四组、诊断空/占用、HUD、字体授权、更新全状态及确认");
            Console.WriteLine("PASS Mock 隔离：未显示窗口、未启动采集/托盘/更新/自启动，未注入系统输入");
        }
        finally
        {
            main.PrepareClose(); main.Close(); await runtime.StopAsync();
            Application.Current.RequestedThemeVariant = previousTheme;
        }
    }

    private static async Task CheckUpdates(ThemeVariant theme, string output, List<string> screenshots)
    {
        int installs = 0;
        using var vm = new UpdateViewModel(beginInstall: () => true,
            install: () => { installs++; return Task.FromResult<string?>("Mock 安装失败，继续保留当前程序。"); });
        var window = new UpdateWindow(vm) { ShowActivated = false };
        var manifest = new UpdateManifest { Version = "0.2.0", Size = 1000000, ReleaseNotes = ["Mock：隔离更新状态验收", "未访问远程服务或安装软件。"] };
        try
        {
            foreach (var stage in Enum.GetValues<UpdateStage>())
            {
                vm.Apply(new(stage, "Mock " + stage, manifest, 620000, 100000,
                    Failure: stage == UpdateStage.Failed ? UpdateFailure.Network : UpdateFailure.None));
                await Capture(window, new Size(560, 400), $"{theme}-Update-{stage}", output, screenshots);
                Program.Assert(RenderedTexts(window).Any(t => t.Text == vm.Title),
                    $"{theme}/{stage} 更新状态标题未绑定。");
            }
            vm.Apply(new(UpdateStage.Ready, "Mock 更新已就绪", manifest, manifest.Size));
            vm.RequestRestartConfirmation();
            Program.Assert(vm.IsConfirming && installs == 0, "Mock 更新未经确认就执行安装。");
            await Capture(window, new Size(560, 400), $"{theme}-Update-RestartConfirmation", output, screenshots);
            vm.CancelConfirmationCommand.Execute(vm.RestartConfirmationId);
            Program.Assert(!vm.IsConfirming && installs == 0, "Mock 取消重启仍执行安装。");
            vm.RequestRestartConfirmation();
            await vm.ConfirmRestartCommand.ExecuteAsync(vm.RestartConfirmationId);
            Program.Assert(installs == 1 && !vm.IsInstalling && vm.Notice.Contains("Mock 安装失败", StringComparison.Ordinal),
                "Mock 安装失败没有释放安装状态或显示错误。");
            await Capture(window, new Size(560, 400), $"{theme}-Update-InstallFailure", output, screenshots);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }
        finally { window.CloseForShutdown(); }
    }

    private static async Task Capture(Window window, Size size, string name, string output, List<string> screenshots)
    {
        Program.Assert(!window.IsVisible, "离屏验收窗口意外可见。");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        window.Width = size.Width; window.Height = size.Height;
        var root = (Control)window.Content!;
        root.Width = size.Width; root.Height = size.Height;
        // 隐藏窗口不自动传播所有布局失效；强制重算子树，避免截到前一个页签的缓存布局。
        foreach (var child in root.GetVisualDescendants().OfType<Control>().Reverse())
        { child.Transitions = null; child.InvalidateMeasure(); child.InvalidateArrange(); }
        root.Transitions = null;
        root.InvalidateMeasure(); window.InvalidateMeasure();
        window.Measure(size); window.Arrange(new Rect(default, size)); window.UpdateLayout();
        root.Measure(size); root.Arrange(new Rect(default, size));
        File.WriteAllLines(Path.Combine(output, name + ".layout.txt"), root.GetVisualDescendants().OfType<Control>()
            .Where(control => control.GetType().Name.Contains("Scroll", StringComparison.Ordinal) || control is TextBlock text && RenderedTexts(window).Contains(text))
            .Select(control => $"{control.GetType().Name}/{control.Name}: visible={control.IsVisible}, bounds={control.Bounds}, desired={control.DesiredSize}, text={(control as TextBlock)?.Text}"));
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)size.Width, (int)size.Height), new Vector(96, 96));
        bitmap.Render(root);
        string path = Path.Combine(output, name + ".png");
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
        using var decoded = SKBitmap.Decode(path);
        Program.Assert(decoded != null && decoded.Width == (int)size.Width && decoded.Height == (int)size.Height,
            "Mock 截图尺寸错误或 PNG 无法解码。");
        var colors = new HashSet<uint>();
        for (int y = 0; y < decoded!.Height; y += 8)
        for (int x = 0; x < decoded.Width; x += 8) colors.Add((uint)decoded.GetPixel(x, y));
        Program.Assert(colors.Count > 12, "Mock 截图为空白或控件未渲染：" + name);
        screenshots.Add(path);
    }

    private static IEnumerable<TextBlock> RenderedTexts(Window window) => window.GetVisualDescendants().OfType<TextBlock>()
        .Where(text => text.IsVisible && text.GetVisualAncestors().OfType<Control>()
            .Where(ancestor => ancestor is not Window).All(ancestor => ancestor.IsVisible));

    private static PortConnectionItem Row(int port, int pid, string process, MibTcpState state, bool protect = false)
        => new() { Protocol = "TCP", IpVersion = "IPv4", LocalAddress = "127.0.0.1", LocalPort = port,
            Pid = pid, ProcessName = process, RawState = state, IsSystemProtected = protect,
            State = state == MibTcpState.Listen ? "LISTENING" : state == MibTcpState.TimeWait ? "TIME_WAIT" : "ESTABLISHED" };

    private sealed class MockScanner : NetworkScannerService
    {
        internal int Queries;
        public override Dictionary<int, ProcessSnapshotItem> GetProcessSnapshotMap()
        { Queries++; throw new InvalidOperationException("Mock 截图不允许读取真实进程。"); }
    }
}
