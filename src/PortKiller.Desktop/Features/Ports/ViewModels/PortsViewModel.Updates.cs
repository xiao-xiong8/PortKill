using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Services;
using PortKiller.Updates;
using PortKiller.Features.Updates;

namespace PortKiller.Features.Ports;

public partial class PortsViewModel
{
    private PortKiller.Desktop.Application.Updates.DesktopUpdateWorkflow Updates => _dependencies.Updates;
    public UpdateViewModel UpdateUi { get; private set; } = null!;
    public event Action? RequestShowUpdates;
    public bool AutoCheckForUpdates { get => UpdateUi.AutomaticCheck; set => UpdateUi.SetAutomaticCheck(value); }
    public string UpdateStatus => UpdateUi.Snapshot.Message;
    public bool IsUpdateReady => UpdateUi.IsReady;
    public bool IsUpdateConfirmVisible => UpdateUi.IsConfirming || Updates.IsConfirming;
    public bool IsInstallingUpdate => UpdateUi.IsInstalling || Updates.IsInstalling;
    [ObservableProperty] private bool _isUpdateToast;
    public string UpdateToastActionText => UpdateUi?.Snapshot.Stage switch
    {
        UpdateStage.Available => "立即更新",
        UpdateStage.Paused => "继续下载",
        UpdateStage.Ready => "重启更新",
        UpdateStage.Downloading or UpdateStage.Verifying => "查看进度",
        UpdateStage.Failed => "重试更新",
        _ => "查看更新"
    };
    public string ApplicationVersion => "当前版本 " + UpdateService.CurrentVersion;
    public string VersionLabel => Updates.VersionLabel ?? "v" + UpdateService.CurrentVersion;
    public string VersionLabelAot => Updates.VersionLabelAot ?? VersionLabel + " · Native AOT";

    public bool IsUpdateBadgeVisible => UpdateUi?.Snapshot.Stage is UpdateStage.Available
        or UpdateStage.Downloading or UpdateStage.Paused or UpdateStage.Verifying
        or UpdateStage.Ready or UpdateStage.Failed;
    public bool IsUpdateBadgeAvailable => UpdateUi?.Snapshot.Stage == UpdateStage.Available;
    public bool IsUpdateBadgeDownloading => UpdateUi?.Snapshot.Stage is UpdateStage.Downloading or UpdateStage.Verifying;
    public bool IsUpdateBadgePaused => UpdateUi?.Snapshot.Stage == UpdateStage.Paused;
    public bool IsUpdateBadgeReady => UpdateUi?.Snapshot.Stage == UpdateStage.Ready;
    public bool IsUpdateBadgeFailed => UpdateUi?.Snapshot.Stage == UpdateStage.Failed;
    public string UpdateBadgeText
    {
        get
        {
            var snapshot = UpdateUi?.Snapshot;
            return snapshot?.Stage switch
            {
                UpdateStage.Available => "新版本",
                UpdateStage.Downloading => snapshot.Percent > 0 ? $"{Math.Round(snapshot.Percent):0}%" : "下载中",
                UpdateStage.Paused => "继续下载",
                UpdateStage.Verifying => "校验中",
                UpdateStage.Ready => "重启更新",
                UpdateStage.Failed => "更新重试",
                _ => string.Empty
            };
        }
    }
    public string UpdateBadgeTooltip
    {
        get
        {
            var snapshot = UpdateUi?.Snapshot;
            string? target = snapshot?.Manifest?.Version;
            return snapshot?.Stage switch
            {
                UpdateStage.Available => target is null ? "发现新版本，点击开始下载" : $"发现新版本 v{target}，点击开始下载",
                UpdateStage.Downloading => target is null ? "正在下载更新，点击查看进度" : $"正在下载 v{target}，点击查看进度",
                UpdateStage.Paused => "更新下载已暂停，点击继续",
                UpdateStage.Verifying => "正在校验更新包，点击查看进度",
                UpdateStage.Ready => target is null ? "更新已准备好，点击重启安装" : $"v{target} 已准备好，点击重启安装",
                UpdateStage.Failed => "更新遇到问题，点击查看详情并重试",
                _ => "打开软件更新"
            };
        }
    }
    public string UpdateBadgeMenuText
    {
        get
        {
            var snapshot = UpdateUi?.Snapshot;
            return snapshot?.Stage switch
            {
                UpdateStage.Available => snapshot.Manifest?.Version is { } version ? $"发现新版本 v{version}" : "发现新版本",
                UpdateStage.Downloading or UpdateStage.Verifying => "查看更新进度",
                UpdateStage.Paused => "继续下载更新",
                UpdateStage.Ready => snapshot.Manifest?.Version is { } version ? $"重启并更新到 v{version}" : "重启并更新",
                UpdateStage.Failed => "重试更新",
                _ => "打开软件更新"
            };
        }
    }

    private void RefreshUpdateBadgeProperties()
    {
        OnPropertyChanged(nameof(IsUpdateBadgeVisible));
        OnPropertyChanged(nameof(IsUpdateBadgeAvailable));
        OnPropertyChanged(nameof(IsUpdateBadgeDownloading));
        OnPropertyChanged(nameof(IsUpdateBadgePaused));
        OnPropertyChanged(nameof(IsUpdateBadgeReady));
        OnPropertyChanged(nameof(IsUpdateBadgeFailed));
        OnPropertyChanged(nameof(UpdateBadgeText));
        OnPropertyChanged(nameof(UpdateBadgeTooltip));
        OnPropertyChanged(nameof(UpdateBadgeMenuText));
        OnPropertyChanged(nameof(UpdateToastActionText));
    }

    private void InitializeUpdateUi()
    {
        UpdateUi = _dependencies.UpdateUi;
        UpdateUi.PropertyChanged += OnUpdateUiChanged;
        Updates.InstallationChanged += OnInstallationChanged;
    }
    private void OnInstallationChanged()
    { OnPropertyChanged(nameof(IsUpdateConfirmVisible)); OnPropertyChanged(nameof(IsInstallingUpdate)); }
    private void OnUpdateUiChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(UpdateUi.Snapshot))
        {
            OnPropertyChanged(nameof(UpdateStatus)); OnPropertyChanged(nameof(IsUpdateReady));
            RefreshUpdateBadgeProperties();
        }
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName is nameof(UpdateUi.IsConfirming) or nameof(UpdateUi.IsInstalling))
            OnInstallationChanged();
    }
    internal void NotifyUpdateEnvironmentChanged() => Updates.NotifyEnvironmentChanged();
    private void StopUpdates()
    {
        UpdateUi.PropertyChanged -= OnUpdateUiChanged;
        Updates.InstallationChanged -= OnInstallationChanged;
    }
    [RelayCommand] private void OpenUpdates() => RequestShowUpdates?.Invoke();
    [RelayCommand] private Task OpenUpdateEntryAsync()
    {
        if (_shuttingDown || IsExitConfirmVisible || IsInstallingUpdate) return Task.CompletedTask;
        RequestShowUpdates?.Invoke();
        _ = _dependencies.Tasks.Run(UpdateUi.OpenOrRunUpdateAsync);
        return Task.CompletedTask;
    }
    [RelayCommand] private async Task CheckForUpdatesAsync()
    { RequestShowUpdates?.Invoke(); if (!IsUpdateConfirmVisible && !IsInstallingUpdate) await UpdateUi.CheckAsync(); }
    [RelayCommand] private void RequestInstallUpdate()
    {
        if (IsOperationBlocked || IsExitConfirmVisible || IsInstallingUpdate)
        { ShowToast("请先完成当前操作", "关闭待确认操作或等待端口释放结束后，再安装更新。", true); return; }
        if (IsUpdateReady) { RequestShowUpdates?.Invoke(); UpdateUi.RequestRestartConfirmation(); }
    }
    [RelayCommand] private void CancelInstallUpdate(Guid? requestId = null) => UpdateUi.CancelConfirmationCommand.Execute(requestId);
}
