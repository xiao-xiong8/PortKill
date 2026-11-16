using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using PortKiller.Views;
using PortKiller.Shell;
using PortKiller.Features.Ports;
namespace PortKiller.Hosting;
/// <summary>统一拥有托盘、HUD 和更新窗口，负责隐藏、复用、位置保存及宿主订阅。</summary>
internal sealed class DesktopWindowHost : IDisposable
{
    private readonly MainWindow _window;
    private readonly ShellViewModel _shell;
    private readonly Action _fit;
    private PortsViewModel Vm => _shell.Ports;
    private DesktopCoordinator Desktop => _shell.Desktop;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _updateMenuItem;
    private HudWindow? _hud;
    private PortKiller.Features.Updates.UpdateWindow? _updateWindow;
    private bool _maximizedBeforeHide, _disposed;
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
    internal bool CanHideToTray => _trayIcon is { IsVisible: true, Icon: not null };
    internal void HideToTray()
    {
        if (_disposed) return;
        _maximizedBeforeHide = _window.WindowState == WindowState.Maximized;
        _window.Hide(); UpdateTrayTooltip();
    }
    internal void SaveHudPosition() { if (_hud != null) _shell.Hud.SavePosition(_hud.Position.X, _hud.Position.Y); }
    private void OnHudChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    { if (args.PropertyName == nameof(HudViewModel.IsHudVisible)) { if (_shell.Hud.IsHudVisible) ShowHud(); else CloseHud(); } }
    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    { if (args.PropertyName == nameof(_shell.Settings.IsAutoRefresh)) UpdateTrayTooltip(); }
    private void OnPortsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    { if (args.PropertyName == nameof(PortsViewModel.TotalCount)) UpdateTrayTooltip(); }
    private void OnDesktopChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    { if (args.PropertyName is nameof(DesktopCoordinator.IsUpdateBadgeVisible) or nameof(DesktopCoordinator.UpdateBadgeText) or nameof(DesktopCoordinator.UpdateBadgeMenuText)) UpdateTrayTooltip(); }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        Desktop.RequestShowMainWindow -= ShowFromTray; Desktop.RequestShowUpdates -= ShowUpdateWindow;
        Vm.PropertyChanged -= OnPortsChanged; Desktop.PropertyChanged -= OnDesktopChanged; _shell.Hud.PropertyChanged -= OnHudChanged; _shell.Settings.PropertyChanged -= OnSettingsChanged;
        if (_trayIcon is { } tray)
        {
            _trayIcon = null; _updateMenuItem = null;
            Cleanup("TrayHide", () => tray.IsVisible = false);
            Cleanup("TrayDispose", tray.Dispose);
            Cleanup("TrayDetach", () => { if (Application.Current is { } app) TrayIcon.GetIcons(app)?.Remove(tray); });
        }
        if (_hud is { } hud)
        { _hud = null; Cleanup("HudClose", () => { hud.DataContext = null; hud.Close(); }); }
        var updateWindow = _updateWindow; _updateWindow = null;
        if (updateWindow != null) Cleanup("UpdateWindowClose", updateWindow.CloseForShutdown);
    }
    private static void Cleanup(string source, Action action)
    { try { action(); } catch (Exception error) { App.WriteLog(source, error); } }
    internal void ShowFromTray()
    {
        if (_disposed) return;
        _window.Show();
        // 隐藏进托盘前若是最大化则原样恢复（Hide 前已记录）；仅任务栏最小化态需要打回 Normal，
        // 否则唤出会丢失最大化态，窗口退回最大化前尺寸，视觉上像「最大化但有缝」
        _window.WindowState = _maximizedBeforeHide ? WindowState.Maximized : WindowState.Normal;
        _maximizedBeforeHide = false;
        _fit();
        _window.Activate();
    }
    internal void ShowUpdateWindow()
    {
        if (Vm == null || _disposed) return;
        _updateWindow ??= new PortKiller.Features.Updates.UpdateWindow(_shell.Updates);
        _updateWindow.ShowFor(_window);
    }
    internal void InitTrayIcon()
    {
        if (_trayIcon != null || Application.Current is null) return;

        WindowIcon? icon = null;
        try
        {
            // avares 资源路径区分大小写：必须与 csproj 的 Include（Assets 大写 A）一致，
            // 写成 assets 会抛 FileNotFoundException → Icon 为 null → 托盘图标完全不显示
            using var stream = AssetLoader.Open(new Uri("avares://PortKiller/Assets/avalonia-logo.ico"));
            icon = new WindowIcon(stream);
        }
        catch (Exception ex)
        {
            // 不再静默：图标加载失败写入 error.log（Icon=null 时托盘不可见，必须可追溯）
            App.WriteLog("TrayIcon", ex);
        }

        var menu = new NativeMenu();
        var show = new NativeMenuItem("显示主窗口");
        show.Click += (_, _) => Desktop?.ShowMainFromTrayCommand.Execute(null);
        var release = new NativeMenuItem("快速释放全部 TIME_WAIT");
        release.Click += (_, _) => _ = Desktop?.ReleaseAllFromTrayAsync();
        var pause = new NativeMenuItem("暂停后台实时监听");
        pause.Click += (_, _) => { Desktop?.ToggleWatchFromTrayCommand.Execute(null); UpdateTrayTooltip(); };
        var settingsItem = new NativeMenuItem("打开系统设置");
        settingsItem.Click += (_, _) => Desktop?.OpenSettingsFromTrayCommand.Execute(null);
        _updateMenuItem = new NativeMenuItem(Desktop?.UpdateBadgeMenuText ?? "打开软件更新");
        _updateMenuItem.Click += (_, _) =>
        {
            ShowFromTray();
            Desktop?.OpenUpdateEntryCommand.Execute(null);
        };
        var exit = new NativeMenuItem("退出 PortKiller");
        exit.Click += (_, _) =>
        {
            ShowFromTray();
            if (Vm != null) Vm.IsExitConfirmVisible = true;
        };
        menu.Items.Add(show);
        menu.Items.Add(release);
        menu.Items.Add(pause);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add(_updateMenuItem);
        menu.Items.Add(exit);

        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "PortKiller · 端口监控",
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => ShowFromTray();
        var icons = new TrayIcons { _trayIcon };
        TrayIcon.SetIcons(Application.Current, icons);
    }
    internal void UpdateTrayTooltip()
    {
        if (_trayIcon == null || Vm == null) return;
        if (_updateMenuItem != null) _updateMenuItem.Header = Desktop.UpdateBadgeMenuText;
        string update = Desktop.IsUpdateBadgeVisible ? $" · {Desktop.UpdateBadgeText}" : string.Empty;
        _trayIcon.ToolTipText = _shell.Settings.IsAutoRefresh
            ? $"PortKiller · 共 {Vm.TotalCount} 个端口 · 监听中{update}"
            : $"PortKiller · 共 {Vm.TotalCount} 个端口 · 监听已暂停{update}";
    }
    internal void ShowHud()
    {
        if (_disposed || Vm == null) return;
        if (_hud is { } hud && hud.IsVisible) return;

        _hud ??= new HudWindow { DataContext = _shell.Hud };
        _hud.PositionHud(_shell.Hud.HudX, _shell.Hud.HudY);
        _hud.Show();
        _hud.PositionHud(_shell.Hud.HudX, _shell.Hud.HudY);
    }
    internal void CloseHud()
    {
        _hud?.Hide();
    }
}
