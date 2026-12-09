using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PortKiller.Models;

namespace PortKiller.Services;

public class HttpSysDiagnosticResult
{
    public int Port { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<string> MatchedUrls { get; set; } = new();
    public List<string> SuspiciousServices { get; set; } = new();
    public string RawDiagnosticOutput { get; set; } = string.Empty;
    internal IReadOnlyList<RegisteredHttpQueue> RegisteredQueues { get; init; } = [];
    internal bool? RequestQueueQuerySucceeded { get; init; }
}

internal sealed record RegisteredHttpQueue(string Name, IReadOnlyList<int> ProcessIds, IReadOnlyList<string> MatchedUrls);

public class HttpSysDiagnosticService
{
    private static readonly Dictionary<string, string> CommonHttpServices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["W3SVC"] = "World Wide Web Publishing Service (IIS 网页服务)",
        ["WAS"] = "Windows Process Activation Service (IIS 进程激活服务)",
        ["WinRM"] = "Windows Remote Management (WS-Management)",
        ["ReportServer"] = "SQL Server Reporting Services",
        ["MsDepSvc"] = "Web Deployment Agent Service",
        ["PeerDistSvc"] = "BranchCache 缓存服务",
        ["SSDPSRV"] = "SSDP Discovery (通用即插即用服务)",
        ["iphlpsvc"] = "IP Helper 辅助服务"
    };

    public virtual async Task<HttpSysDiagnosticResult> DiagnosePortAsync(int port, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "端口范围必须是 1 到 65535。");
        var servicesTask = Task.Run(() => GetServiceStates().Where(x => x.IsRunning).Select(x => $"{x.ServiceName} - {x.DisplayName}").ToList(), cancellationToken);
        var aclTask = WindowsDiagnosticCommand.NetshAsync(["http", "show", "urlacl"], cancellationToken);
        var stateTask = WindowsDiagnosticCommand.NetshAsync(["http", "show", "servicestate", "view=requestq", "verbose=yes"], cancellationToken);
        await Task.WhenAll(servicesTask, aclTask, stateTask).ConfigureAwait(false);

        var acl = await aclTask;
        var state = await stateTask;
        var services = await servicesTask;
        var urls = MatchPortLines(acl.Output, port);
        var registered = MatchPortLines(state.Output, port);
        return new HttpSysDiagnosticResult
        {
            Port = port, MatchedUrls = urls, SuspiciousServices = services, RawDiagnosticOutput = state.Output,
            RegisteredQueues = state.Success ? ParseQueues(state.Output, port) : [],
            RequestQueueQuerySucceeded = state.Success,
            Summary = BuildReport(port, acl, state, urls, registered, services)
        };
    }

    public static List<string> MatchPortLines(string output, int port)
    {
        var result = new List<string>();
        foreach (string line in output.Split('\n'))
        {
            foreach (Match match in Regex.Matches(line, @"https?://(?:\[[^\]]+\]|[^/\s:]+)(?::(?<port>\d+))?(?:/|\s|$)", RegexOptions.IgnoreCase))
            {
                int candidate = match.Groups["port"].Success
                    ? (int.TryParse(match.Groups["port"].Value, out int parsed) ? parsed : -1)
                    : (match.Value.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
                if (candidate == port) { result.Add(line.Trim()); break; }
            }
        }
        return result.Distinct().ToList();
    }

    internal static IReadOnlyList<RegisteredHttpQueue> ParseQueues(string output, int port)
    {
        var headers = Regex.Matches(output, @"^[ \t]*(?:Request queue name|请求队列名称)[ \t]*[:：][ \t]*(?<name>[^\r\n]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        var results = new List<RegisteredHttpQueue>();
        for (int i = 0; i < headers.Count; i++)
        {
            int end = i + 1 < headers.Count ? headers[i + 1].Index : output.Length;
            string block = output[headers[i].Index..end];
            var urls = MatchPortLines(block, port);
            if (urls.Count == 0) continue;
            var pids = new HashSet<int>();
            bool inProcesses = false;
            foreach (var raw in block.Split('\n'))
            {
                string line = raw.Trim();
                if (Regex.IsMatch(line, @"^(?:Process IDs?|进程 ID|进程标识符)\s*[:：]", RegexOptions.IgnoreCase))
                { inProcesses = true; line = line[(line.IndexOfAny([':', '：']) + 1)..].Trim(); }
                if (!inProcesses || line.Length == 0) continue;
                var match = Regex.Match(line, @"^(\d+)(?:\s|$)");
                if (match.Success && int.TryParse(match.Groups[1].Value, out int pid) && pid > 0) pids.Add(pid);
                else inProcesses = false;
            }
            results.Add(new(headers[i].Groups["name"].Value.Trim(), pids.Order().ToArray(), urls));
        }
        return results;
    }

    private static string BuildReport(int port, DiagnosticCommandResult acl, DiagnosticCommandResult state,
        List<string> aclMatches, List<string> stateMatches, List<string> services)
    {
        var report = new StringBuilder($"端口 {port} 的内核占用诊断\n\n");
        report.AppendLine(!state.Success ? "根因尚未确定：HTTP 注册状态查询失败。"
            : stateMatches.Count > 0 ? "已发现该端口的 HTTP.sys 实际注册记录。"
            : "尚未发现该端口的 HTTP.sys 注册证据，不能仅凭 PID 4 判定具体组件。");
        report.AppendLine("URLACL 仅表示 URL 使用权限，不证明当前监听。运行中的常见服务也不等于占用者。\n");
        report.AppendLine("匹配的实际注册地址：\n" + string.Join("\n", stateMatches));
        report.AppendLine("匹配的 URL 保留规则：\n" + string.Join("\n", aclMatches));
        report.AppendLine("可能关联的运行服务（尚未与目标端口关联）：\n" + string.Join("\n", services));
        if (!acl.Success) report.AppendLine("URLACL 查询失败：" + acl.Output);
        report.AppendLine("\n下一步：依据请求队列中的进程 ID 确认所属服务，再到服务控制台处理；不要仅凭服务名称停止无关服务。");
        report.AppendLine("\n实际注册状态原始证据（含请求队列与进程 ID）：\n" + state.Output);
        return report.ToString();
    }

    public static void OpenServicesManager()
    { try { Process.Start(new ProcessStartInfo { FileName = "services.msc", UseShellExecute = true }); } catch { } }

    public static List<DependentServiceItem> GetServiceStates() => WindowsNativeInspection.ReadServiceStates(CommonHttpServices);
}
