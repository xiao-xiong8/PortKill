using PortKiller.Desktop.Application.Ports;
using PortKiller.Models;
using PortKiller.Native;
using PortKiller.Services;

namespace PortKiller.Regression;

internal static class DeveloperToolsChecks
{
    private static readonly long Started = DateTime.UtcNow.ToFileTimeUtc();

    internal static void Watch()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize("""{"Theme":"浅色"}""", SettingsJsonContext.Default.AppSettings)!;
        Program.Assert(old.FavoritePorts.Length == 0 && !old.WatchNotificationsPaused, "旧设置默认值发生变化。");

        var favorite = PortFavorite.Create(8080, "tcp", "127.0.0.0/24", "本机应用")!;
        var settings = new AppSettings { FavoritePorts = [favorite], WatchNotificationsPaused = true };
        var restored = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings),
            SettingsJsonContext.Default.AppSettings)!;
        var copy = settings.Copy();
        copy.FavoritePorts[0] = PortFavorite.Create(20, "TCP", null, null)!;
        Program.Assert(restored.WatchNotificationsPaused && restored.FavoritePorts.Single() == favorite
            && settings.FavoritePorts.Single() == favorite, "收藏序列化或设置快照隔离失败。");

        var watch = new PortWatch();
        watch.SetFavorites([favorite]);
        var row = Row(7);
        var udp = Row(8);
        udp.Protocol = "UDP";
        var ipv6 = Row(9);
        ipv6.LocalAddress = "::1";
        var matches = watch.CreateFilter();
        Program.Assert(matches(row) && !matches(udp) && !matches(ipv6), "收藏协议或 CIDR 边界错误。");

        var start = DateTimeOffset.Now;
        Program.Assert(watch.Observe(new() { CapturedAt = start, Items = [row, udp, ipv6] }) == 0,
            "初始采样不应产生变化。");
        Program.Assert(watch.Observe(new() { CapturedAt = start.AddSeconds(1), HasChanged = false }) == 0,
            "未变化快照产生历史。");
        watch.MarkGap();
        var replaced = Row(7);
        replaced.ProcessCreationTime += TimeSpan.TicksPerSecond;
        Program.Assert(watch.Observe(new() { CapturedAt = start.AddSeconds(5), Items = [replaced], HasChanged = false }) == 1
            && watch.History.Single().PreviousAt == start.AddSeconds(1), "PID 复用或采样时间窗不正确。");
        for (int i = 0; i < 230; i++)
            watch.Observe(new() { CapturedAt = start.AddSeconds(6 + i), Items = i % 2 == 0 ? [] : [row] });
        Program.Assert(watch.History.Count() == PortWatch.HistoryLimit, "历史容量超限。");
        watch.Clear();
        watch.SetFavorites([]);
        Program.Assert(!watch.History.Any() && matches(row) && !watch.CreateFilter()(row),
            "清空历史或后台筛选快照隔离失败。");
    }

    internal static async Task Export()
    {
        string root = Path.Combine(Path.GetTempPath(), $"PortKiller-Export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var row = new PortReportRow("TCP", "IPv6", "::1", 8080, 42, " \t=测试, \"甲\"", "LISTENING");
            var report = new PortReport(DateTimeOffset.Now, DateTimeOffset.Now, "端口", "已观察",
                Enumerable.Repeat(row, 2500).ToArray(), "证据一\n证据二");
            foreach (string extension in new[] { "csv", "json", "txt" })
            {
                string path = Path.Combine(root, "report." + extension);
                await PortReportExport.WriteAsync(path, report, default);
                string result = await File.ReadAllTextAsync(path);
                Program.Assert(result.Contains("::1") && result.Length > 100_000, "大报表行丢失。");
                if (extension == "csv")
                    Program.Assert(result.Contains("\"' \t=测试, \"\"甲\"\"\"") && result.Contains("证据一\n证据二"), "CSV 内容转义失败。");
                if (extension == "json")
                    Program.Assert(System.Text.Json.JsonSerializer.Deserialize(result, PortReportJsonContext.Default.PortReport)!.Rows.Length == 2500,
                        "JSON 导出记录丢失。");
            }
            string blocked = Path.Combine(root, "blocked.txt");
            Directory.CreateDirectory(blocked);
            try { await PortReportExport.WriteAsync(blocked, report, default); throw new Exception("错误写入应失败。"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { await PortReportExport.WriteAsync(Path.Combine(root, "cancelled.csv"), report, canceled.Token); throw new Exception("取消导出应结束。"); }
            catch (OperationCanceledException) { }
            Program.Assert(!Directory.EnumerateFiles(root, "*.tmp").Any() && !File.Exists(Path.Combine(root, "cancelled.csv")),
                "失败或取消后残留临时文件。");
        }
        finally
        {
            foreach (string path in Directory.EnumerateFiles(root)) File.Delete(path);
            string blocked = Path.Combine(root, "blocked.txt");
            if (Directory.Exists(blocked)) Directory.Delete(blocked);
            Directory.Delete(root);
        }
    }

    internal static void ResourcesAndKubernetes()
    {
        double cpu = WindowsProcessResources.CpuPercent(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), 4);
        var resources = WindowsProcessResources.BuildResult(cpu, 1048576, 2097152,
            new(true, """{"User":"测试","Domain":"LOCAL","Services":["AppSvc"]}"""));
        Program.Assert(cpu == 12.5 && resources.Summary.Contains("MiB")
            && resources.Account == "LOCAL\\测试" && resources.Services == "AppSvc",
            "资源单位、账号或服务映射错误。");
        Program.Assert(WindowsProcessResources.BuildResult(cpu, 0, 0, new(false, "denied")).Account == "未知",
            "权限错误未保留未知状态。");

        Program.Assert(KubernetesPortForwardDiagnostics.Describe(["kubectl.exe", "exec", "pod", "--", "port-forward"]) == null,
            "把其他子命令的参数识别为转发命令。");
        var row = Row(7);
        var second = Row(8);
        string query = $$"""
            {"Tool":true,"Processes":[{"Id":7,"Start":"{{Started}}","Args":"kubectl.exe -n tools port-forward svc/db 8080:80 --token secret"},
                {"Id":8,"Start":"{{Started}}","Args":"kubectl.exe port-forward --namespace=dev deployment/api :8080"},
                {"Id":9,"Start":"{{Started}}","Args":"kubectl.exe get pods"}]}
            """;
        var evidence = KubernetesPortForwardDiagnostics.BuildEvidence(8080, new(true, query), [row, second]);
        Program.Assert(evidence.State == PortDiagnosticState.Candidate && evidence.Details.Count == 2
            && evidence.Details[0].Contains("svc/db") && evidence.Details[1].Contains("dev") && !evidence.ToString().Contains("secret"),
            "本地转发识别或参数过滤失败。");
        row.ProcessCreationTime += TimeSpan.TicksPerSecond;
        Program.Assert(KubernetesPortForwardDiagnostics.BuildEvidence(8080, new(true, query), [row]).State == PortDiagnosticState.NoneObserved,
            "将已结束会话或复用 PID 识别为当前转发。");
        Program.Assert(KubernetesPortForwardDiagnostics.BuildEvidence(8080, new(true, """{"Tool":false,"Processes":[]}"""), []).State
            == PortDiagnosticState.Unavailable, "kubectl 缺失未呈现未知状态。");

        // 真实原生 Win32 读取本进程令牌账号、命令行与服务列表（零 PowerShell 子进程）
        int selfPid = Environment.ProcessId;
        Program.Assert(WindowsNativeInspection.TryReadProcessOwner(selfPid, out _, out string? selfUser) && !string.IsNullOrWhiteSpace(selfUser),
            "原生 Win32 读取当前进程所属账号失败。");
        Program.Assert(WindowsNativeInspection.TryReadProcessCommandLine(selfPid, out string? selfCmd) && !string.IsNullOrWhiteSpace(selfCmd),
            "原生 Win32 读取当前进程命令行失败。");
        var (svcOk, _, svcErr) = WindowsNativeInspection.ReadServicesByPids(new HashSet<int> { selfPid }, includeDependencies: false);
        Program.Assert(svcOk, $"原生 Win32 服务枚举失败：{svcErr}");
    }

    private static PortConnection Row(int pid) => new()
    {
        Pid = pid, ProcessCreationTime = Started, ProcessName = "测试",
        LocalPort = 8080, Protocol = "TCP", LocalAddress = "127.0.0.1", IpVersion = "IPv4",
        RawState = MibTcpState.Listen, State = "LISTENING"
    };
}
