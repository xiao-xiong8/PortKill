using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using PortKiller.Features.Ports;
using PortKiller.Features.Updates;
using PortKiller.Shell;
using PortKiller.Views;

namespace PortKiller.Hosting;

/// <summary>统一拥有托盘、HUD 与更新窗口的宿主协调器。</summary>
internal sealed class DesktopWindowHost : IDisposable
{
    private readonly MainWindow _window;
    private readonly ShellViewModel _shell;
    private readonly Action _fit;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _updateMenuItem;
    private HudWindow? _hud;
    private UpdateWindow? _updateWindow;
    private bool _maximizedBeforeHide, _disposed;

    private PortsViewModel Vm => _shell.Ports;
    private DesktopCoordinator Desktop => _shell.Desktop;
    internal bool CanHideToTray => _trayIcon is { IsVisible: true, Icon: not null };

    internal DesktopWindowHost(MainWindow window, ShellViewModel shell, Action fit)
    {
        _window = window; _shell = shell; _fit = fit;
        Desktop.RequestShowMainWindow += ShowFromTray;
        Desktop.RequestShowUpdates += ShowUpdateWindow;
        Vm.PropertyChanged += OnPortsChanged;
        Desktop.PropertyChanged += OnDesktopChanged;
        _shell.Hud.PropertyChanged += OnHudChanged;
        _shell.Settings.PropertyChanged += OnSettingsChanged;
        try { InitTrayIcon(); if (_shell.Hud.IsHudVisible) ShowHud(); }
        catch { Dispose(); throw; }
    }

    internal void HideToTray()
    {
        if (_disposed) return;
        _maximizedBeforeHide = _window.WindowState == WindowState.Maximized;
        _window.Hide();
        UpdateTrayTooltip();
    }

    internal void SaveHudPosition() { if (_hud != null) _shell.Hud.SavePosition(_hud.Position.X, _hud.Position.Y); }

    private void OnHudChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(HudViewModel.IsHudVisible)) { if (_shell.Hud.IsHudVisible) ShowHud(); else CloseHud(); } }
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(_shell.Settings.IsAutoRefresh)) UpdateTrayTooltip(); }
    private void OnPortsChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(PortsViewModel.TotalCount)) UpdateTrayTooltip(); }
    private void OnDesktopChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName is nameof(DesktopCoordinator.IsUpdateBadgeVisible) or nameof(DesktopCoordinator.UpdateBadgeText) or nameof(DesktopCoordinator.UpdateBadgeMenuText)) UpdateTrayTooltip(); }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Desktop.RequestShowMainWindow -= ShowFromTray;
        Desktop.RequestShowUpdates -= ShowUpdateWindow;
        Vm.PropertyChanged -= OnPortsChanged;
        Desktop.PropertyChanged -= OnDesktopChanged;
        _shell.Hud.PropertyChanged -= OnHudChanged;
        _shell.Settings.PropertyChanged -= OnSettingsChanged;
        if (_trayIcon is { } tray)
        {
            _trayIcon = null; _updateMenuItem = null;
            Cleanup("TrayHide", () => tray.IsVisible = false);
            Cleanup("TrayDispose", tray.Dispose);
            Cleanup("TrayDetach", () => { if (Application.Current is { } app) TrayIcon.GetIcons(app)?.Remove(tray); });
        }
        if (_hud is { } hud) { _hud = null; Cleanup("HudClose", () => { hud.DataContext = null; hud.Close(); }); }
        if (_updateWindow is { } uw) { _updateWindow = null; Cleanup("UpdateWindowClose", uw.CloseForShutdown); }
    }

    private static void Cleanup(string source, Action action) { try { action(); } catch (Exception e) { App.WriteLog(source, e); } }

    internal void ShowFromTray()
    {
        if (_disposed) return;
        _window.Show();
        _window.WindowState = _maximizedBeforeHide ? WindowState.Maximized : WindowState.Normal;
        _maximizedBeforeHide = false;
        _fit();
        _window.Activate();
    }

    internal void ShowUpdateWindow()
    {
        if (Vm == null || _disposed) return;
        (_updateWindow ??= new UpdateWindow(_shell.Updates)).ShowFor(_window);
    }

    internal void InitTrayIcon()
    {
        if (_trayIcon != null || Application.Current is null) return;
        WindowIcon? icon = null;
        try { using var stream = AssetLoader.Open(new Uri("avares://PortKiller/Assets/avalonia-logo.ico")); icon = new WindowIcon(stream); }
        catch (Exception ex) { App.WriteLog("TrayIcon", ex); }

        var menu = new NativeMenu();
        NativeMenuItem Add(string header, Action click) { var item = new NativeMenuItem(header); item.Click += (_, _) => click(); menu.Items.Add(item); return item; }
        Add("显示主窗口", () => Desktop?.ShowMainFromTrayCommand.Execute(null));
        Add("打开端口关注", () => { if (Vm == null) return; _shell.Select("ports"); Vm.IsWatchPanelOpen = true; ShowFromTray(); });
        Add("快速释放全部 TIME_WAIT", () => _ = Desktop?.ReleaseAllFromTrayAsync());
        Add("暂停后台实时监听", () => { Desktop?.ToggleWatchFromTrayCommand.Execute(null); UpdateTrayTooltip(); });
        menu.Items.Add(new NativeMenuItemSeparator());
        Add("打开系统设置", () => Desktop?.OpenSettingsFromTrayCommand.Execute(null));
        _updateMenuItem = Add(Desktop?.UpdateBadgeMenuText ?? "打开软件更新", () => { ShowFromTray(); Desktop?.OpenUpdateEntryCommand.Execute(null); });
        Add("退出 PortKiller", () => { ShowFromTray(); if (Vm != null) Vm.IsExitConfirmVisible = true; });

        _trayIcon = new TrayIcon { Icon = icon, ToolTipText = "PortKiller · 端口监控", Menu = menu, IsVisible = true };
        _trayIcon.Clicked += (_, _) => ShowFromTray();
        TrayIcon.SetIcons(Application.Current, [_trayIcon]);
    }

    internal void UpdateTrayTooltip()
    {
        if (_trayIcon == null || Vm == null) return;
        if (_updateMenuItem != null) _updateMenuItem.Header = Desktop.UpdateBadgeMenuText;
        string update = Desktop.IsUpdateBadgeVisible ? $" · {Desktop.UpdateBadgeText}" : string.Empty;
        _trayIcon.ToolTipText = $"PortKiller · 共 {Vm.TotalCount} 个端口 · {(_shell.Settings.IsAutoRefresh ? "监听中" : "监听已暂停")}{update}";
    }

    internal void ShowHud()
    {
        if (_disposed || Vm == null || _hud is { IsVisible: true }) return;
        _hud ??= new HudWindow { DataContext = _shell.Hud };
        _hud.PositionHud(_shell.Hud.HudX, _shell.Hud.HudY);
        _hud.Show();
        _hud.PositionHud(_shell.Hud.HudX, _shell.Hud.HudY);
    }

    internal void CloseHud() => _hud?.Hide();
}
