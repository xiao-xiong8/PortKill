using System;
using CommunityToolkit.Mvvm.ComponentModel;
using PortKiller.Services;

namespace PortKiller.Features.Ports;
public partial class PortsViewModel
{
    public PortKiller.Features.Settings.SettingsViewModel Settings { get; }
    private readonly PortKiller.Desktop.Application.Settings.SettingsCoordinator _settings;
    private bool CanStageSettings => _dependencies.Lifecycle.HasStarted && _settings.IsLoaded && !_shuttingDown;

    private bool UpdateSettings(Action<AppSettings> change, bool rollbackOnFailure = false)
    {
        if (!CanStageSettings) return true;
        if (_suppressSettingsSave)
        {
            // 恢复/批量编辑期间只合并、不写盘，保留这段时间到达的最新界面值。
            _settings.Stage(change);
            return true;
        }
        return ReportSettingsSave(_settings.Update(change, rollbackOnFailure));
    }

    private void StageSettings(Action<AppSettings> change)
    {
        if (CanStageSettings) _settings.Stage(change);
    }

    private bool ReportSettingsSave(bool saved)
    {
        if (!saved) ShowToast("设置保存失败", "配置文件无法写入，本次设置未持久保存。请检查目录权限并查看 error.log。", true);
        return saved;
    }

    [ObservableProperty] private string _lastScanAtText = "尚未扫描";
    public string LastScanSummary => $"{LastScanAtText} · {TotalCount} 端口 · {ScanDurationText}";
}
