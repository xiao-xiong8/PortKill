namespace PortKiller.Models;

public class DependentServiceItem
{
    public string ServiceName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsRunning { get; set; }
    public bool IsInstalled { get; set; } = true;
    public string StateText => !IsInstalled ? "未安装" : IsRunning ? "运行中" : "已停止";
    public bool IsStopped => IsInstalled && !IsRunning;
}

public class PortChipItem
{
    public string Port { get; set; } = string.Empty;
    public string StateText { get; set; } = string.Empty;
    public bool IsListening { get; set; }
}

public class ProcessTreeNode
{
    public string Name { get; set; } = string.Empty;
    public int Pid { get; set; }
    public int Depth { get; set; }
    public bool IsRoot { get; set; }
    public string Display => $"{Name,-16} PID {Pid}";
}

public sealed class ReleaseReport
{
    public int Released { get; set; }
    public int AlreadyGone { get; set; }
    public int Unsupported { get; set; }
    public int VerificationUnknown { get; internal set; }
    public int NotExecuted { get; internal set; }
    public List<string> Failures { get; } = new();
    public string Summary => $"已确认连接消失 {Released} 条 · 操作前已消失 {AlreadyGone} 条 · 不支持 {Unsupported} 条 · 未执行 {NotExecuted} 条 · 未确认 {VerificationUnknown} 条 · 异常 {Failures.Count} 项";
    public string Detail => Summary + (Failures.Count == 0 ? "\n本报告记录连接状态。重新绑定端口需另行探测。" : "\n" + string.Join("\n", Failures));
}

public class ScanResult
{
    public IReadOnlyList<PortConnection> Items { get; set; } = new List<PortConnection>();
    public long Version { get; internal set; }
    public DateTimeOffset CapturedAt { get; internal set; }
    public double ElapsedMilliseconds { get; set; }
    public int TotalCount => Items.Count;
    public int ListeningCount { get; set; }
    public int TcpCount { get; set; }
    public int UdpCount { get; set; }
    public ulong Fingerprint { get; set; }
    public bool HasChanged { get; set; } = true;
}
