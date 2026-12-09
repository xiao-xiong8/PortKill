using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PortKiller.Docker;
using PortKiller.Native;

namespace PortKiller.Models;

/// <summary>网络连接显示行：基于纯快照扩展选中态、属性通知与展示派生字段。</summary>
[ObservableObject]
public partial class PortConnectionItem : PortConnection
{
    private static readonly PropertyChangedEventArgs ApplicationNameChanged = new(nameof(ApplicationName));
    private static readonly PropertyChangedEventArgs ApplicationDisplayChanged = new(nameof(ApplicationNameDisplay));
    private static readonly PropertyChangedEventArgs ApplicationTipChanged = new(nameof(ApplicationNameTip));
    private static readonly PropertyChangedEventArgs StateChangedArgs = new(nameof(State));
    private static readonly PropertyChangedEventArgs RawStateChangedArgs = new(nameof(RawState));
    private static readonly PropertyChangedEventArgs ProtectedChangedArgs = new(nameof(IsSystemProtected));
    private static readonly PropertyChangedEventArgs HttpChangedArgs = new(nameof(IsHttpSys));
    private static readonly PropertyChangedEventArgs ParentPidChangedArgs = new(nameof(ParentPid));
    private static readonly PropertyChangedEventArgs ProcessPathChangedArgs = new(nameof(ProcessPath));

    private static readonly PropertyChangedEventArgs[] SnapshotPropertyArgs =
    [
        new(nameof(RowKey)), new(nameof(IsTimeWait)), new(nameof(IsListening)), new(nameof(IsEstablished)), new(nameof(IsKernelHeld)),
        ApplicationNameChanged, ApplicationDisplayChanged, ApplicationTipChanged,
        new(nameof(PidDisplay)), new(nameof(ProtocolAndIp)), new(nameof(ContextCopyEndpointLabel)), new(nameof(ContextKillLabel)), new(nameof(ContextKillTreeLabel)),
        new(nameof(ServiceCategory)), new(nameof(IsCatWeb)), new(nameof(IsCatDb)), new(nameof(IsCatDev)), new(nameof(IsCatNet)),
        new(nameof(IsCatSys)), new(nameof(IsCatApp)), new(nameof(IsPillListen)), new(nameof(IsPillEstablished)), new(nameof(IsPillTimeWait)),
        new(nameof(IsPillKernel)), new(nameof(IsPillIdle)), new(nameof(StatusBadge)), new(nameof(ProcessDisplay)),
        new(nameof(ShowKillAction)), new(nameof(ShowReleaseAction)), new(nameof(ShowDiagnoseAction)),
        new(nameof(ActionLabel)), new(nameof(RowActionLabel)), new(nameof(HasRowAction)), new(nameof(PillTone)), new(nameof(RequiresDockerResolution)),
        new(nameof(ServiceColor)), new(nameof(ServiceBadgeBg)), new(nameof(StatusBadgeColor)), new(nameof(StatusBadgeBg))
    ];

    private string? _rowKeyCache, _pidDisplayCache;
    private int _pidDisplayCachedPid = int.MinValue;
    private ProcessMetadata? _metadata;

    [ObservableProperty] private bool _isChecked;
    [ObservableProperty] private bool _isFocused;

    public static PortConnectionItem FromSnapshot(PortConnection s) => s is PortConnectionItem row ? row : new()
    {
        Protocol = s.Protocol, IpVersion = s.IpVersion, LocalAddress = s.LocalAddress, LocalPort = s.LocalPort,
        RemoteAddress = s.RemoteAddress, RemotePort = s.RemotePort, State = s.State, RawState = s.RawState,
        RawLocalAddr = s.RawLocalAddr, RawLocalPort = s.RawLocalPort, RawRemoteAddr = s.RawRemoteAddr, RawRemotePort = s.RawRemotePort,
        Pid = s.Pid, ProcessCreationTime = s.ProcessCreationTime, ProcessName = s.ProcessName, ParentPid = s.ParentPid,
        ProcessPath = s.ProcessPath, IsSystemProtected = s.IsSystemProtected, IsHttpSys = s.IsHttpSys,
        IsDockerPublication = s.IsDockerPublication, DockerOwnership = s.DockerOwnership,
    };

    public string ApplicationName => !IsTimeWait ? DockerOwnership?.Container?.Name ?? _metadata?.ApplicationName ?? "" : "";
    public string ApplicationNameDisplay => ApplicationName.Length > 0 ? ApplicationName : "—";
    public string ApplicationNameTip => ApplicationName.Length > 0 ? ApplicationName
        : !IsTimeWait && _metadata?.State == ProcessMetadataState.Pending ? "应用名称读取中" : "应用名称不可用";
    public string RowKey => _rowKeyCache ??= $"{Protocol}|{IpVersion}|{LocalAddress}|{LocalPort}|{RemoteAddress}|{RemotePort}|{State}|{Pid}|{ProcessName}";

    internal void ApplyMetadata(ProcessMetadata? metadata)
    {
        if (_metadata == metadata) return;
        _metadata = metadata;
        OnPropertyChanged(ApplicationNameChanged);
        OnPropertyChanged(ApplicationDisplayChanged);
        OnPropertyChanged(ApplicationTipChanged);
    }

    internal bool ApplySnapshot(PortConnection next)
    {
        var prevC = DockerOwnership?.Container;
        var nextC = next.DockerOwnership?.Container;
        bool containerChanged = !ReferenceEquals(prevC, nextC);
        bool ownerChanged = DockerOwnership?.Kind != next.DockerOwnership?.Kind
            || DockerOwnership?.Evidence != next.DockerOwnership?.Evidence
            || (containerChanged && (prevC?.Description != nextC?.Description || prevC?.Identity != nextC?.Identity));
        if (containerChanged && (prevC?.Identity != nextC?.Identity || prevC?.StartedAt != nextC?.StartedAt
            || prevC?.RestartCount != nextC?.RestartCount || prevC?.BindingSignature != nextC?.BindingSignature))
            IsChecked = false;

        DockerOwnership = next.DockerOwnership;
        IsDockerPublication = next.IsDockerPublication;
        bool stateChanged = State != next.State, rawStateChanged = RawState != next.RawState;
        bool protectedChanged = IsSystemProtected != next.IsSystemProtected, httpChanged = IsHttpSys != next.IsHttpSys;
        bool displayChanged = stateChanged || rawStateChanged || protectedChanged || httpChanged || ownerChanged;

        State = next.State; RawState = next.RawState;
        IsSystemProtected = next.IsSystemProtected; IsHttpSys = next.IsHttpSys;
        RawLocalAddr = next.RawLocalAddr; RawLocalPort = next.RawLocalPort;
        RawRemoteAddr = next.RawRemoteAddr; RawRemotePort = next.RawRemotePort;
        if (ParentPid != next.ParentPid) { ParentPid = next.ParentPid; OnPropertyChanged(ParentPidChangedArgs); }
        if (ProcessPath != next.ProcessPath) { ProcessPath = next.ProcessPath; OnPropertyChanged(ProcessPathChangedArgs); }
        if (!displayChanged) return false;

        _rowKeyCache = null;
        InvalidateCategoryCache();
        if (stateChanged) OnPropertyChanged(StateChangedArgs);
        if (rawStateChanged) OnPropertyChanged(RawStateChangedArgs);
        if (protectedChanged) OnPropertyChanged(ProtectedChangedArgs);
        if (httpChanged) OnPropertyChanged(HttpChangedArgs);
        foreach (var args in SnapshotPropertyArgs) OnPropertyChanged(args);
        return true;
    }

    public bool IsCatWeb => ServiceCategory == "Web / API";
    public bool IsCatDb => ServiceCategory == "数据库";
    public bool IsCatDev => ServiceCategory == "开发工具";
    public bool IsCatNet => ServiceCategory == "代理工具";
    public bool IsCatSys => ServiceCategory == "内核服务";
    public bool IsCatApp => ServiceCategory == "应用";

    public bool IsPillListen => !IsKernelHeld && IsListening;
    public bool IsPillEstablished => !IsKernelHeld && !IsListening && IsEstablished;
    public bool IsPillTimeWait => !IsKernelHeld && IsTimeWait;
    public bool IsPillKernel => IsKernelHeld;
    public bool IsPillIdle => !IsKernelHeld && !IsListening && !IsEstablished && !IsTimeWait;

    public string StatusBadge => IsTimeWait ? "TIME_WAIT" : IsHttpSys ? "HTTP.SYS" : IsSystemProtected ? "SYSTEM"
        : IsListening ? "LISTENING" : string.IsNullOrWhiteSpace(State) ? "UNKNOWN" : State;
    public string ProcessDisplay => IsTimeWait ? "连接已关闭 · TIME_WAIT"
        : IsDockerPublication ? DockerOwnership?.Display ?? "Docker 发布记录" : ProcessName;
    public string PidDisplay => IsDockerPublication ? "—"
        : (_pidDisplayCachedPid == Pid ? _pidDisplayCache! : (_pidDisplayCache = (_pidDisplayCachedPid = Pid).ToString()));
    public string ProtocolAndIp => (Protocol, IpVersion) switch
    {
        ("TCP", "IPv4") => "TCP · IPv4", ("TCP", "IPv6") => "TCP · IPv6",
        ("UDP", "IPv4") => "UDP · IPv4", ("UDP", "IPv6") => "UDP · IPv6",
        _ => $"{Protocol} · {IpVersion}"
    };

    public string ContextCopyEndpointLabel => IsDockerPublication ? "复制端点与容器 ID" : "仅复制端口与 PID";
    public string ContextKillLabel => RequiresDockerResolution ? "核验并停止整个容器" : "终止该进程";
    public string ContextKillTreeLabel => RequiresDockerResolution ? "核验容器范围（所有服务）" : "终止进程树（含全部子进程）";
    public string EndpointOwnerSummary => IsDockerPublication
        ? $"{Protocol}/{IpVersion} {LocalEndpoint}\t容器 ID:{DockerOwnership?.Container?.Identity.Id ?? "未确认"}" : $"{LocalPort}\t{Pid}";
    public string CopySummary => $"{Protocol}\t{LocalEndpoint}\t{RemoteEndpoint}\t{State}\tPID:{PidDisplay}\t{ProcessDisplay}"
        + (DockerOwnership?.Container is { } c ? "\t" + c.Description.Replace('\n', '\t') : "");

    public bool ShowKillAction => !IsTimeWait && (RequiresDockerResolution || !IsKernelHeld);
    public string ActionLabel => RequiresDockerResolution ? (DockerOwnership?.Kind == OwnershipKind.Docker ? "停止容器" : "核验容器") : "终止";
    public bool ShowReleaseAction => IsTimeWait;
    public bool ShowDiagnoseAction => IsKernelHeld && !RequiresDockerResolution;
    public string RowActionLabel => ShowKillAction ? ActionLabel : ShowReleaseAction ? "释放" : "诊断";
    public bool HasRowAction => ShowKillAction || ShowReleaseAction || ShowDiagnoseAction;
    public string PillTone => IsPillKernel ? "kernel" : IsPillListen ? "listen" : IsPillEstablished ? "est" : IsPillTimeWait ? "wait" : "idle";

    public string ServiceColor => ServiceCategory switch
    { "Web / API" => "#38BDF8", "数据库" => "#FBBF24", "开发工具" => "#A78BFA", "代理工具" => "#34D399", "内核服务" => "#FB7185", _ => "#A1A1AA" };
    public string ServiceBadgeBg => ServiceCategory switch
    { "Web / API" => "#1F0EA5E9", "数据库" => "#1FF59E0B", "开发工具" => "#1F8B5CF6", "代理工具" => "#1F10B981", "内核服务" => "#1FF43F5E", _ => "#1FA1A1AA" };
    public string StatusBadgeColor => IsKernelHeld ? "#F87171" : IsListening ? "#34D399" : IsTimeWait ? "#FB923C" : IsEstablished ? "#60A5FA" : "#A1A1AA";
    public string StatusBadgeBg => IsKernelHeld ? "#29EF4444" : IsListening ? "#2910B981" : IsTimeWait ? "#29F97316" : IsEstablished ? "#293B82F6" : "#24A1A1AA";
}
