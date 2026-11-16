using System.ComponentModel;
using PortKiller.Models;
using PortKiller.Native;
using PortKiller.ViewModels;

namespace PortKiller.Regression;

internal static class ArchitectureChecks
{
    internal static void DesktopLayerBoundaries()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PortKill.Desktop.slnx")))
            directory = directory.Parent;
        Program.Assert(directory != null, "源码约束需要仓库工作区。");
        string desktop = Path.Combine(directory!.FullName, "src", "PortKiller.Desktop");
        foreach (string file in Directory.EnumerateFiles(Path.Combine(desktop, "Application"), "*.cs", SearchOption.AllDirectories))
        {
            string source = File.ReadAllText(file);
            Program.Assert(!System.Text.RegularExpressions.Regex.IsMatch(source,
                @"\b(Avalonia|CommunityToolkit|PortConnectionItem|ViewModel|Dispatcher)\b|PortKiller\.(Features|Bootstrap|Hosting|Presentation|Shell)"),
                $"Application 反向依赖界面或宿主：{Path.GetRelativePath(desktop, file)}。");
        }
        foreach (string feature in new[] { "Ports", "Settings", "KernelDiagnostics", "Updates" })
        foreach (string file in Directory.EnumerateFiles(Path.Combine(desktop, "Features", feature, "ViewModels"), "*.cs"))
        {
            string source = File.ReadAllText(file);
            Program.Assert(!System.Text.RegularExpressions.Regex.IsMatch(source,
                @"PortKiller\.Bootstrap|Application\.Current|\bDispatcher\b|new\s+(NetworkScannerService|ProcessManagerService|HttpSysDiagnosticService|PortToolServices)\b"),
                $"功能 VM 构建系统服务或直接操作全局 UI：{Path.GetRelativePath(desktop, file)}。");
        }
        foreach (string file in Directory.EnumerateFiles(Path.Combine(desktop, "Features", "Ports", "ViewModels"), "PortsViewModel*.cs", SearchOption.AllDirectories))
        {
            string source = File.ReadAllText(file);
            Program.Assert(!System.Text.RegularExpressions.Regex.IsMatch(source,
                @"\b(ShellViewModel|DesktopCoordinator|SettingsViewModel|KernelDiagnosticsViewModel|UpdateViewModel|DesktopUpdateWorkflow|HudViewModel)\b|PortKiller\.Features\.(Settings|KernelDiagnostics|Updates)"),
                $"端口 VM 重新依赖导航或其他功能模型：{Path.GetRelativePath(desktop, file)}。");
            Program.Assert(!System.Text.RegularExpressions.Regex.IsMatch(source,
                @"\b(Inspector|Settings|Kernel|Hud|UpdateUi)\s*\.\s*Dispose\s*\("),
                $"端口 VM 越权释放其他状态所有者：{Path.GetRelativePath(desktop, file)}。");
        }
        string mainView = File.ReadAllText(Path.Combine(desktop, "Shell", "Views", "MainWindow.axaml"));
        Program.Assert(!System.Text.RegularExpressions.Regex.IsMatch(mainView,
            @"\bPorts\.(VersionLabel\w*|Update\w*|IsUpdate\w*|OpenUpdate\w*|ToggleHud\w*|ShowInspector)\b"),
            "Shell 界面的全局入口仍通过端口 VM 转发。");
        string portsView = File.ReadAllText(Path.Combine(desktop, "Features", "Ports", "Views", "PortsView.axaml"));
        Program.Assert(!portsView.Contains("shell:ShellViewModel", StringComparison.Ordinal)
            && !portsView.Contains("PortKiller.Shell", StringComparison.Ordinal)
            && !portsView.Contains("OpenUpdateEntryCommand", StringComparison.Ordinal),
            "端口视图反向查找 Shell 或直接执行全局更新入口。");
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(desktop, "PortKiller.Desktop.csproj"));
        Program.Assert(project.Descendants("PublishAot").Any(x => x.Value == "true") &&
            project.Descendants("AvaloniaUseCompiledBindingsByDefault").Any(x => x.Value == "true"),
            "迁移关闭了 AOT 或编译绑定。");
    }

    internal static void Snapshot_IsIndependentAndRowsAreReused()
    {
        var references = typeof(PortConnection).Assembly.GetReferencedAssemblies();
        Program.Assert(references.All(x => x.Name is not "PortKiller" &&
            !x.Name!.StartsWith("Avalonia") && !x.Name.StartsWith("CommunityToolkit")),
            "端口模块反向依赖桌面或界面框架。");
        Program.Assert(!typeof(INotifyPropertyChanged).IsAssignableFrom(typeof(PortConnection)),
            "系统快照包含界面通知状态。");
        var vm = DesktopTestRuntime.Create().ViewModel;
        try
        {
            PortConnection Make(MibTcpState state, uint rawPort) => new()
            {
                LocalAddress = "127.0.0.1", LocalPort = 18080, RemoteAddress = "127.0.0.1",
                RemotePort = 28080, Pid = 123456, ProcessName = "architecture-check.exe",
                State = NetworkScannerServiceState(state), RawState = state, RawLocalPort = rawPort
            };
            var first = Make(MibTcpState.Established, 100);
            vm.ApplyScanResult(new ScanResult { Items = new[] { first } }, true);
            var row = vm.FilteredItems.Single();
            Program.Assert(!ReferenceEquals(first, row) && row.RawLocalPort == 100,
                "纯快照没有转换为独立显示行或丢失原生操作参数。");
            row.IsChecked = true;
            int changes = 0;
            row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(row.IsTimeWait)) changes++; };
            var second = Make(MibTcpState.TimeWait, 200);
            vm.ApplyScanResult(new ScanResult { Items = new[] { second } }, false);
            Program.Assert(ReferenceEquals(row, vm.FilteredItems.Single()) && row.IsChecked &&
                row.IsTimeWait && changes == 1 && row.RawLocalPort == 200,
                "纯快照更新未复用显示行、保留选择或同步原生参数及属性通知。");
            Program.Assert(first.RawState == MibTcpState.Established && !ReferenceEquals(second, row),
                "显示行更新污染了采集快照。");
        }
        finally { vm.PrepareShutdown(); }
    }

    private static string NetworkScannerServiceState(MibTcpState state)
        => state == MibTcpState.TimeWait ? "TIME_WAIT" : "ESTABLISHED";
}
