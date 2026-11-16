using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Models;
using PortKiller.Services;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Desktop.Application.Coordination;

namespace PortKiller.Features.Ports;

/// <summary>共享工作区的轻量呈现；不创建采集器，也不受列表筛选影响。</summary>
public partial class HudViewModel : PortKiller.ViewModels.ViewModelBase, IDisposable
{
    private readonly IPortWorkspaceSnapshotSource _source;
    private readonly SettingsCoordinator _settings;
    private readonly DesktopNotifications _notices;
    private bool _restoring;
    internal HudViewModel(IPortWorkspaceSnapshotSource source, SettingsCoordinator settings, DesktopNotifications notices)
    { _source = source; _settings = settings; _notices = notices; source.Changed += Update; }
    [ObservableProperty] private bool _isHudVisible;
    [ObservableProperty] private string _hudTotalText = "共 0 个端口";
    public ObservableCollection<HudRow> HudRows { get; } = new();
    public double HudX { get; private set; } = double.NaN;
    public double HudY { get; private set; } = double.NaN;
    internal void Restore(AppSettings settings)
    {
        _restoring = true;
        try { HudX = settings.HudX ?? double.NaN; HudY = settings.HudY ?? double.NaN; IsHudVisible = settings.IsHudVisible; }
        finally { _restoring = false; }
    }
    partial void OnIsHudVisibleChanged(bool value)
    {
        if (!_restoring && _settings.IsLoaded && !_settings.Update(s => s.IsHudVisible = value))
            _notices.Show("设置保存失败", "悬浮窗偏好尚未保存。", true);
        if (value) Update();
    }
    public void SavePosition(double x, double y)
    {
        HudX = x; HudY = y;
        if (_settings.IsLoaded && !_settings.Update(s => { s.HudX = double.IsFinite(x) ? x : null; s.HudY = double.IsFinite(y) ? y : null; }))
            _notices.Show("设置保存失败", "悬浮窗位置尚未保存。", true);
    }
    private void Update()
    {
        if (!IsHudVisible) return;
        var items = _source.Snapshot;
        var rows = items.Where(x => x.IsListening).DistinctBy(x => (x.LocalPort, x.Pid)).OrderBy(x => x.LocalPort).Take(4).ToArray();
        for (int i = 0; i < rows.Length; i++)
        {
            var item = rows[i];
            string process = item.DockerOwnership?.Container is { } container ? $"Docker · {container.Name}"
                : item.IsKernelHeld ? $"{item.ProcessName} · 受保护" : item.ProcessName;
            var row = new HudRow(item.LocalPort.ToString(), process, item.ServiceCategory);
            if (i >= HudRows.Count) HudRows.Add(row);
            else if (HudRows[i].Port != row.Port || HudRows[i].Process != row.Process || HudRows[i].Category != row.Category) HudRows[i] = row;
        }
        while (HudRows.Count > rows.Length) HudRows.RemoveAt(HudRows.Count - 1);
        HudTotalText = $"共 {items.Count} 个端口 · {items.Count(x => x.IsListening)} 个监听";
    }
    [RelayCommand] public void ShowMain() => _notices.RequestHost(DesktopHostAction.ShowMain);
    [RelayCommand] public void Close() => IsHudVisible = false;
    public void Dispose() => _source.Changed -= Update;
}
