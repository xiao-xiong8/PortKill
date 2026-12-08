using PortKiller.Desktop.Application.Ports;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Docker;
using PortKiller.Models;

namespace PortKiller.Features.Ports;

public sealed record DockerPolicyChoice(RestartPolicyChange Change)
{
    public string Label => $"{Change.ContainerName} · {Change.ContainerId[..Math.Min(12, Change.ContainerId.Length)]} · {Change.OriginalName}";
}

public partial class PortsViewModel
{
    private bool _dockerEnrichmentPending => _dependencies.Workspace.EnrichmentPending;
    private int _dockerPostPending;
    [ObservableProperty] private string _dockerStatusText = "Docker：尚未查询";
    [ObservableProperty] private bool _isAdvancedFilterOpen;
    [ObservableProperty] private string _exactLocalPort = "";
    [ObservableProperty] private string _exactLocalAddress = "";
    [ObservableProperty] private string _exactProtocol = "全部协议";
    [ObservableProperty] private string _exactFamily = "全部地址族";
    [ObservableProperty] private string _exactOwner = "全部占用者";
    public string[] ExactProtocolOptions { get; } = { "全部协议", "TCP", "UDP" };
    public string[] ExactFamilyOptions { get; } = { "全部地址族", "IPv4", "IPv6" };
    public string[] ExactOwnerOptions { get; } = { "全部占用者", "Docker 容器", "Windows 进程", "待确认" };
    public bool HasActiveExactFilters => !string.IsNullOrWhiteSpace(ExactLocalPort)
        || !string.IsNullOrWhiteSpace(ExactLocalAddress)
        || ExactProtocol != "全部协议"
        || ExactFamily != "全部地址族"
        || ExactOwner != "全部占用者";
    public string ExactFilterError => ExactLocalPort.Trim().Length > 0 && (!int.TryParse(ExactLocalPort, out int port) || port is < 1 or > 65535)
        ? "本地端口请输入 1—65535。" : ExactLocalAddress.Trim().Length > 0 && !IPAddress.TryParse(ExactLocalAddress.Trim(), out _)
        ? "宿主地址必须是完整 IP 地址；IPv6 链路本地地址需保留作用域。" : "";
    partial void OnExactLocalPortChanged(string value) => OnExactFilterChanged();
    partial void OnExactLocalAddressChanged(string value) => OnExactFilterChanged();
    partial void OnExactProtocolChanged(string value) => OnExactFilterChanged();
    partial void OnExactFamilyChanged(string value) => OnExactFilterChanged();
    partial void OnExactOwnerChanged(string value) => OnExactFilterChanged();
    private void OnExactFilterChanged()
    {
        OnPropertyChanged(nameof(ExactFilterError));
        OnPropertyChanged(nameof(HasActiveExactFilters));
        _connectionQueries.Invalidate();
        ApplyFilter();
    }
    [RelayCommand] private void ToggleAdvancedFilter() => IsAdvancedFilterOpen = !IsAdvancedFilterOpen;
    [RelayCommand] private void ClearExactFilters()
    { ExactLocalPort = ExactLocalAddress = ""; ExactProtocol = "全部协议"; ExactFamily = "全部地址族"; ExactOwner = "全部占用者"; }

    private void InitializeDocker()
    {
        _dependencies.Workspace.DockerChanged += OnDockerInventoryChanged;
        _dependencies.Workspace.Enriched += ApplyDockerEnrichment;
        _dependencies.Workspace.EnrichmentFailed += OnEnrichmentFailed;
    }
    private void OnDockerInventoryChanged()
    {
        if (Interlocked.Exchange(ref _dockerPostPending, 1) != 0) return;
        _ui.Post(() =>
        {
            Interlocked.Exchange(ref _dockerPostPending, 0);
            if (_shuttingDown) return;
            var inventory = _dependencies.Workspace.Inventory;
            DockerStatusText = inventory.Error == null
                ? $"Docker：{inventory.Containers.Count} 个容器 · {inventory.Containers.Sum(c => c.Bindings.Count)} 项发布 · {inventory.ObservedAt.ToLocalTime():HH:mm:ss}"
                : "Docker：" + inventory.Error;
            _refreshInspectorPending = true;
            _connectionQueries.Invalidate();
        }, PortKiller.Desktop.Application.Capabilities.UiPriority.Background);
    }

    private void OnEnrichmentFailed(string error) => DockerStatusText = error;

    private void ApplyDockerEnrichment(IReadOnlyList<PortConnection> items)
    {
        _connectionRowCache.UpdateSnapshot(items);
        _connectionQueries.Invalidate();
        RequestConnectionFilter(respectHold: true);
    }

    [ObservableProperty] private bool _isDockerConfirmVisible;
    [ObservableProperty] private string _dockerDialogTitle = "停止 Docker 容器";
    [ObservableProperty] private string _dockerConfirmDetails = "";
    [ObservableProperty] private bool _dockerDisableRestart;
    [ObservableProperty] private bool _dockerCanForce;
    [ObservableProperty] private bool _dockerCanContinue;
    [ObservableProperty] private bool _hasPendingDockerStop;
    [ObservableProperty] private DockerPolicyChoice? _selectedDockerPolicy;
    private DockerOperationWorkflow Docker => _dockerWorkflow;
    private readonly DockerOperationWorkflow _dockerWorkflow;
    public ObservableCollection<DockerPolicyChoice> DockerPolicyChoices { get; } = new();
    public bool IsDockerPolicyReview => Docker.IsDockerPolicyReview;
    public bool DockerDialogEnabled => !_operationBusy;
    public bool DockerCanSelectPolicy => !Docker.HasSession && !Docker.IsDockerPolicyReview;
    public bool DockerCanConfirm => Docker.IsDockerPolicyReview || !Docker.HasSession || DockerCanForce;
    public string DockerConfirmActionText => Docker.IsDockerPolicyReview ? "确认恢复策略" : !Docker.HasSession ? "确认停止容器" : "确认强制终止";
    partial void OnSelectedDockerPolicyChanged(DockerPolicyChoice? value) => Docker.SelectPolicy(value?.Change);
    private string _lastSynchronizedDockerReport = "";
    private void SynchronizeDocker()
    {
        IsDockerConfirmVisible = Docker.IsDockerConfirmVisible; DockerDialogTitle = Docker.DockerDialogTitle;
        DockerConfirmDetails = Docker.DockerConfirmDetails; DockerCanForce = Docker.DockerCanForce;
        DockerCanContinue = Docker.DockerCanContinue; HasPendingDockerStop = Docker.HasPendingDockerStop;
        if (Docker.Report != _lastSynchronizedDockerReport)
        {
            _lastSynchronizedDockerReport = Docker.Report;
            if (Docker.Report.Length > 0) _lastOperationReport = Docker.Report;
        }
        OnPropertyChanged(nameof(DockerDialogEnabled)); OnPropertyChanged(nameof(DockerCanSelectPolicy));
        OnPropertyChanged(nameof(DockerCanConfirm)); OnPropertyChanged(nameof(DockerConfirmActionText)); OnPropertyChanged(nameof(IsDockerPolicyReview));
    }
    private async Task<bool> TryHandleDockerRowsAsync(IReadOnlyList<PortConnection> rows)
    { var handled = await Docker.PrepareAsync(rows); SynchronizeDocker(); return handled; }
    [RelayCommand] private Task ConfirmDockerStopAsync(Guid? requestId = null)
     => _dependencies.Tasks.Run(() => ConfirmDockerStopAsyncCore(requestId));
    private async Task ConfirmDockerStopAsyncCore(Guid? requestId = null)
    {
        if (!IsDockerConfirmVisible || !DockerCanConfirm
            || _confirmations.Peek<DockerOperationRequest>(requestId) is not { } pending || !Docker.CanConfirm(pending)) return;
        var request = ContinueConfirmation<DockerOperationRequest>(requestId); if (request == null) return;
        try { Docker.DockerDisableRestart = DockerDisableRestart; await Docker.ConfirmAsync(request); }
        finally { SynchronizeDocker(); FinishOperationStep(); SynchronizeDocker(); }
    }
    [RelayCommand] private Task ContinueDockerStopAsync(Guid? requestId = null)
     => _dependencies.Tasks.Run(() => ContinueDockerStopAsyncCore(requestId));
    private async Task ContinueDockerStopAsyncCore(Guid? requestId = null)
    {
        if (!Docker.HasSession || _confirmations.Peek<DockerOperationRequest>(requestId)?.Step != DockerConfirmationStep.ForceOrObserve) return;
        var request = ContinueConfirmation<DockerOperationRequest>(requestId); if (request == null) return;
        try { await Docker.ContinueAsync(); }
        finally { SynchronizeDocker(); FinishOperationStep(); SynchronizeDocker(); }
    }
    [RelayCommand] private void CloseDockerDialog(Guid? requestId = null)
    {
        if (_operationBusy || !requestId.HasValue || requestId != ConfirmationId) return;
        Docker.CloseDialog(); SynchronizeDocker();
        if (!Docker.HasSession) CancelConfirmation(requestId);
    }
    [RelayCommand] private Task ReviewDockerPolicyAsync()
     => _dependencies.Tasks.Run(() => ReviewDockerPolicyAsyncCore());
    private async Task ReviewDockerPolicyAsyncCore()
    {
        if (!TryBeginOperation(PortKiller.Desktop.Application.Coordination.DesktopOperationKind.DockerPolicy)) return;
        try
        {
            await Docker.ReviewPolicyAsync();
            DockerPolicyChoices.Clear();
            foreach (var record in Docker.DockerPolicyChoices) DockerPolicyChoices.Add(new(record));
            SelectedDockerPolicy = DockerPolicyChoices.FirstOrDefault();
        }
        finally { SynchronizeDocker(); FinishOperationStep(); SynchronizeDocker(); }
    }
    private void OpenDockerNativeConfirmation(FamilyOperationRequest request)
        => OpenFamilyConfirm(request.Targets.ToList(), -1,
            "Docker 部分已逐项报告；请单独确认本次 Windows 原生进程/连接范围。", request.TimeWaits.ToList(), request.Skipped, request.Origins.ToList(), request.PreviousReport);
}
