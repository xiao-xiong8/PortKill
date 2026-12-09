using System.Buffers;
using PortKiller.Native;

namespace PortKiller.Models;

/// <summary>无界面依赖的网络表快照记录。原始 TCP 参数仅供原生适配器使用。</summary>
public class PortConnection
{
    public bool IsDockerPublication { get; set; }
    public PortKiller.Docker.EndpointOwnership? DockerOwnership { get; set; }
    public bool RequiresDockerResolution => IsDockerPublication || DockerOwnership?.Container != null
        || DockerOwnership?.Kind == PortKiller.Docker.OwnershipKind.Ambiguous || SystemProtection.IsContainerPlatform(ProcessName);
    public string Protocol { get; set; } = "TCP";
    public string IpVersion { get; set; } = "IPv4";
    public string LocalAddress { get; set; } = string.Empty;
    public int LocalPort { get; set; }
    public string RemoteAddress { get; set; } = string.Empty;
    public int RemotePort { get; set; }
    public string State { get; set; } = string.Empty;
    public MibTcpState RawState { get; set; }

    public uint RawLocalAddr { get; set; }
    public uint RawLocalPort { get; set; }
    public uint RawRemoteAddr { get; set; }
    public uint RawRemotePort { get; set; }

    public int Pid { get; set; }
    public long ProcessCreationTime { get; set; }
    public ProcessIdentity ProcessIdentity => new(Pid, ProcessCreationTime);
    public string ProcessName { get; set; } = string.Empty;
    public int ParentPid { get; set; }
    public string? ProcessPath { get; set; }

    public bool IsSystemProtected { get; set; }
    public bool IsHttpSys { get; set; }

    public bool IsTimeWait => RawState == MibTcpState.TimeWait;
    public bool IsListening => RawState != 0 ? RawState == MibTcpState.Listen : State.Equals("LISTENING", StringComparison.OrdinalIgnoreCase);
    public bool IsEstablished => RawState != 0 ? RawState == MibTcpState.Established : State.Equals("ESTABLISHED", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为 Windows 核心特权服务进程（名单唯一真相源：Native/SystemProtection.cs）。</summary>
    public bool IsSystemService => SystemProtection.IsPrivilegedService(ProcessName);

    /// <summary>
    /// 内核级占用：PID 4 / HTTP.SYS / 系统保护进程 / Windows 核心特权服务。
    /// 此类端口无法通过终止进程释放，操作列统一降级为中性「诊断」。
    /// </summary>
    public bool IsKernelHeld => !IsTimeWait && (IsHttpSys || IsSystemProtected || Pid == 4 || IsSystemService);

    public string LocalEndpoint => FormatEndpoint(LocalAddress, LocalPort);
    public string RemoteEndpoint => RemotePort > 0 ? FormatEndpoint(RemoteAddress, RemotePort) : "*:*";

    private string FormatEndpoint(string address, int port)
        => IpVersion == "IPv6" ? $"[{address}]:{port}" : $"{address}:{port}";

    // 不含状态的连接身份用于跨快照复用；进程创建时间可用时区分同名 PID 复用；未验证实例仍保留原有名称匹配。
    internal readonly record struct ConnectionIdentity
    {
        private readonly string _protocol, _ipVersion, _localAddress, _remoteAddress, _processName;
        private readonly int _localPort, _remotePort, _pid, _hash;
        private readonly long _creationTime;
        internal ConnectionIdentity(PortConnection row)
        {
            _protocol = row.Protocol; _ipVersion = row.IpVersion;
            _localAddress = row.LocalAddress; _localPort = row.LocalPort;
            _remoteAddress = row.RemoteAddress; _remotePort = row.RemotePort;
            _pid = row.Pid; _processName = row.ProcessName; _creationTime = row.ProcessCreationTime;
            _hash = HashCode.Combine(HashCode.Combine(_protocol, _ipVersion, _localAddress, _localPort,
                _remoteAddress, _remotePort, _pid, _processName), _creationTime);
        }
        internal bool Matches(PortConnection row) => _pid == row.Pid && _creationTime == row.ProcessCreationTime
            && _localPort == row.LocalPort && _remotePort == row.RemotePort
            && (ReferenceEquals(_protocol, row.Protocol) || _protocol == row.Protocol)
            && (ReferenceEquals(_ipVersion, row.IpVersion) || _ipVersion == row.IpVersion)
            && (ReferenceEquals(_localAddress, row.LocalAddress) || _localAddress == row.LocalAddress)
            && (ReferenceEquals(_remoteAddress, row.RemoteAddress) || _remoteAddress == row.RemoteAddress)
            && (ReferenceEquals(_processName, row.ProcessName) || _processName == row.ProcessName);
        public bool Equals(ConnectionIdentity other) => _hash == other._hash
            && _pid == other._pid && _creationTime == other._creationTime
            && _localPort == other._localPort && _remotePort == other._remotePort
            && (ReferenceEquals(_protocol, other._protocol) || _protocol == other._protocol)
            && (ReferenceEquals(_ipVersion, other._ipVersion) || _ipVersion == other._ipVersion)
            && (ReferenceEquals(_localAddress, other._localAddress) || _localAddress == other._localAddress)
            && (ReferenceEquals(_remoteAddress, other._remoteAddress) || _remoteAddress == other._remoteAddress)
            && (ReferenceEquals(_processName, other._processName) || _processName == other._processName);
        public override int GetHashCode() => _hash;
    }

    private ConnectionIdentity _identityCache;
    internal ConnectionIdentity Identity
    {
        get
        {
            // 筛选往返反复查询同一行时复用字符串哈希；兼容旧调用方直接修改身份字段。
            if (!_identityCache.Matches(this)) _identityCache = new ConnectionIdentity(this);
            return _identityCache;
        }
    }

    private string? _serviceCategoryCache;

    public string ServiceCategory => _serviceCategoryCache ??= ComputeServiceCategory();

    /// <summary>ProcessName 或保护标志在首次读取分类后被改写时，调用此方法失效缓存。</summary>
    public void InvalidateCategoryCache() => _serviceCategoryCache = null;

    private static readonly SearchValues<string> DbKeywords = SearchValues.Create(["mysql", "redis", "postgres", "mongod", "sqlservr"], StringComparison.OrdinalIgnoreCase);
    private static readonly SearchValues<string> WebKeywords = SearchValues.Create(["node", "python", "uvicorn", "vite", "nginx", "caddy", "httpd", "apache", "dotnet", "tomcat", "java"], StringComparison.OrdinalIgnoreCase);
    private static readonly SearchValues<string> ProxyKeywords = SearchValues.Create(["clash", "v2ray", "xray", "sing-box", "tailscale", "wireguard", "ssh", "frp"], StringComparison.OrdinalIgnoreCase);
    private static readonly SearchValues<string> DevKeywords = SearchValues.Create(["docker", "containerd", "wsl", "git", "idea", "code", "adb", "cargo"], StringComparison.OrdinalIgnoreCase);

    private string ComputeServiceCategory()
    {
        if (IsKernelHeld) return "内核服务";
        ReadOnlySpan<char> name = ProcessName;
        if (LocalPort is 3306 or 33060 or 5432 or 6379 or 27017 or 27018 or 1433 or 1521 or 9200 or 9300 or 11211 || name.ContainsAny(DbKeywords))
            return "数据库";
        if (LocalPort is 80 or 443 or 5173 or 5174 or 8888 or (>= 3000 and <= 3010) or (>= 5000 and <= 5010) or (>= 8000 and <= 8090) or (>= 9000 and <= 9010) || name.ContainsAny(WebKeywords))
            return "Web / API";
        if (LocalPort is 1080 or 1081 or 7890 or 7891 or 10808 or 10809 or 53 or 22 || name.ContainsAny(ProxyKeywords))
            return "代理工具";
        if (LocalPort is 2375 or 2376 or 5037 or 9222 or 9229 || name.ContainsAny(DevKeywords))
            return "开发工具";
        return "应用";
    }

}
