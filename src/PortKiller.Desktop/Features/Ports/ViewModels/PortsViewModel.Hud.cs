using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;

namespace PortKiller.Features.Ports;

/// <summary>PortsViewModel 分部类：桌面悬浮窗 HUD 与托盘。</summary>
public partial class PortsViewModel
{
    // ══════════════════════════════════════════════════════════════════
    //  桌面悬浮窗 HUD（设计稿「托盘态与多窗口」：置顶不抢焦点、可选开关）
    // ══════════════════════════════════════════════════════════════════

    public HudViewModel Hud => _dependencies.Hud;
    [RelayCommand] public void ToggleHud() => Hud.IsHudVisible = !Hud.IsHudVisible;

    /// <summary>托盘菜单：暂停后台实时监听（与设置页的自动刷新同一开关）。</summary>
    [RelayCommand]
    public void ToggleWatchFromTray()
    {
        Settings.IsAutoRefresh = !Settings.IsAutoRefresh;
        ShowToast(Settings.IsAutoRefresh ? "已恢复后台实时监听" : "已暂停后台实时监听",
            Settings.IsAutoRefresh ? $"FNV-1a 拓扑指纹监听已恢复 · 间隔 {Settings.SelectedInterval}" : "拓扑指纹监听已暂停，可随时从托盘恢复");
    }

    public bool IsTrayPauseChecked => !Settings.IsAutoRefresh;

    [RelayCommand]
    public void ShowMainFromTray()
    {
        RequestShowMainWindow?.Invoke();
    }

    [RelayCommand]
    public void OpenSettingsFromTray()
    {
        Shell.Select("settings");
        RequestShowMainWindow?.Invoke();
    }

    [RelayCommand]
    public async Task ReleaseAllFromTrayAsync()
    {
        RequestShowMainWindow?.Invoke();
        await ReleaseAllTimeWaitAsync();
    }

    /// <summary>视图层订阅：从托盘把主窗口拉回前台。</summary>
    public event Action? RequestShowMainWindow;
}
