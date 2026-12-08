using System;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PortKiller.Services;
namespace PortKiller.Views;
public partial class MainWindow : Window
{
    private static readonly TimeSpan ThemeTransitionDuration = TimeSpan.FromMilliseconds(190);
    private DispatcherTimer? _themeTransitionTimer;
    private RenderTargetBitmap? _themeTransitionFrame;
    private int _themeTransitionGeneration;
    private PortKiller.Hosting.DesktopWindowHost? _host;
    private PortKiller.Shell.ShellViewModel? _hookedShell;
    private bool _exitConfirmed, _vmHooked, _shutdownRequested, _geometryPreapplied;
    private MemoryDiagnosticSession? _memoryDiagnostics;
    private PortKiller.Shell.ShellViewModel? Shell => DataContext as PortKiller.Shell.ShellViewModel;
    private PortKiller.Features.Ports.PortsViewModel? Vm => Shell?.Ports;
    public MainWindow()
    {
        InitializeComponent(); InitializeScreenFit(); InitializeUpdateSignals(); InitializeConfirmationDialogs();
        Closing += OnWindowClosing;
        PositionChanged += (_, _) => PortsPage.PokeListInteraction();
        Resized += (_, _) => PortsPage.PokeListInteraction();
        UpdateMaxButtonVisual();
    }
    private void OnThemeChangeRequested(string previous, string next)
    {
        if (Shell?.Settings is not { ReduceMotion: false } ||
            !PortKiller.Features.Settings.SettingsViewModel.ShouldAnimateThemeTransition(previous, next, reduceMotion: false))
        {
            CancelThemeTransition();
            return;
        }

        var overlay = this.FindControl<Image>("ThemeTransitionOverlay");
        var frameBorder = this.FindControl<Border>("WindowFrameBorder");
        if (overlay is null || frameBorder is null) return;

        // 如果用户在动画中再次切换，抓取当前主题底图而不是前一张覆盖帧。
        StopThemeTransitionTimer();
        overlay.Transitions = null;
        overlay.Opacity = 1;
        overlay.IsVisible = false;
        RenderTargetBitmap? frame = null;
        try
        {
            double scale = Math.Max(1, RenderScaling);
            var size = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(frameBorder.Bounds.Width * scale)),
                Math.Max(1, (int)Math.Ceiling(frameBorder.Bounds.Height * scale)));
            frame = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
            frame.Render(frameBorder);
        }
        catch
        {
            frame?.Dispose();
            CancelThemeTransition();
            return;
        }

        int generation = ++_themeTransitionGeneration;
        ReleaseThemeTransitionFrame();
        _themeTransitionFrame = frame;
        overlay.Source = frame;
        overlay.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = ThemeTransitionDuration,
                Easing = new CubicEaseOut()
            }
        };
        overlay.Opacity = 1;
        overlay.IsVisible = true;

        // 让主题资源先完成一次布局与绘制，旧画面再在其上淡出。
        Dispatcher.UIThread.Post(() => Dispatcher.UIThread.Post(() =>
        {
            if (generation != _themeTransitionGeneration || !overlay.IsVisible) return;
            overlay.Opacity = 0;
            _themeTransitionTimer = new DispatcherTimer(DispatcherPriority.Background)
            { Interval = ThemeTransitionDuration + TimeSpan.FromMilliseconds(35) };
            _themeTransitionTimer.Tick += (_, _) =>
            {
                StopThemeTransitionTimer();
                if (generation == _themeTransitionGeneration) CancelThemeTransition();
            };
            _themeTransitionTimer.Start();
        }, DispatcherPriority.Render), DispatcherPriority.Background);
    }
    private void StopThemeTransitionTimer()
    {
        if (_themeTransitionTimer is null) return;
        _themeTransitionTimer.Stop();
        _themeTransitionTimer = null;
    }
    private void ReleaseThemeTransitionFrame()
    {
        var frame = _themeTransitionFrame;
        _themeTransitionFrame = null;
        if (this.FindControl<Image>("ThemeTransitionOverlay") is { } overlay) overlay.Source = null;
        frame?.Dispose();
    }
    private void CancelThemeTransition()
    {
        _themeTransitionGeneration++;
        StopThemeTransitionTimer();
        var overlay = this.FindControl<Image>("ThemeTransitionOverlay");
        if (overlay is not null)
        {
            overlay.Transitions = null;
            overlay.Opacity = 0;
            overlay.IsVisible = false;
        }
        ReleaseThemeTransitionFrame();
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            UpdateMaxButtonVisual();
            if (WindowState == WindowState.Normal) QueueScreenFit();
        }
        else if (change.Property == DataContextProperty)
        {
            if (_hookedShell != null)
            {
                _hookedShell.PropertyChanged -= OnShellPropertyChanged;
                _hookedShell = null;
            }
            if (Shell != null)
            {
                _hookedShell = Shell;
                _hookedShell.PropertyChanged += OnShellPropertyChanged;
            }
            SyncInspectorColumnLayout();
        }
        else if ((change.Property == WidthProperty || change.Property == HeightProperty) && WindowState == WindowState.Normal)
        {
            if (double.IsFinite(Width) && Width >= 600) _lastNormalWidth = Width;
            if (double.IsFinite(Height) && Height >= 400) _lastNormalHeight = Height;
        }
    }
    private void UpdateMaxButtonVisual()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaxButtonIcon.Data = StreamGeometry.Parse(maximized
            ? "M7 4h13v13h-3 M4 7h13v13H4z"
            : "M4 4h16v16H4z");
        ToolTip.SetTip(MaxButton, maximized ? "还原" : "最大化");
        Avalonia.Automation.AutomationProperties.SetName(MaxButton, maximized ? "还原" : "最大化");
    }

    private void SyncInspectorColumnLayout()
    {
        if (Shell == null || this.FindControl<Grid>("WorkspaceShellGrid") is not { } grid || grid.ColumnDefinitions.Count < 4)
            return;
        var col = grid.ColumnDefinitions[3];
        if (Shell.ShowInspector)
        {
            double width = Math.Clamp(Shell.Settings.InspectorWidth, 280, 480);
            col.MinWidth = 280;
            col.MaxWidth = 480;
            col.Width = new GridLength(width, GridUnitType.Pixel);
        }
        else
        {
            col.MinWidth = 0;
            col.Width = new GridLength(0, GridUnitType.Pixel);
        }
    }

    private void OnInspectorSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (Shell == null || this.FindControl<Grid>("WorkspaceShellGrid") is not { } grid || grid.ColumnDefinitions.Count < 4)
            return;
        double actual = grid.ColumnDefinitions[3].ActualWidth;
        if (actual >= 280 && actual <= 480)
            Shell.Settings.SaveInspectorWidth(actual);
    }

    private void SaveWindowGeometry()
    {
        if (Shell == null || !IsVisible) return;
        bool maximized = WindowState == WindowState.Maximized;
        double w = maximized ? _lastNormalWidth : Width;
        double h = maximized ? _lastNormalHeight : Height;
        if (double.IsFinite(w) && double.IsFinite(h) && w >= 600 && h >= 400)
            Shell.Settings.SaveWindowLayout(w, h, maximized);
    }

    private double _lastNormalWidth = 1360;
    private double _lastNormalHeight = 840;
    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        // 标题栏左侧同时承载版本更新徽章；按钮点击不能冒泡成窗口拖动。
        if (e.Source is Visual visual &&
            (visual is Button || visual.FindAncestorOfType<Button>() != null)) return;

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        BeginMoveDrag(e);
    }
    private void OnMinimize(object? sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;
    private void OnToggleMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();
    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    /// <summary>退出确认里的「最小化到托盘」：先关闭确认层，再隐藏到托盘（不可用时仅关闭确认层）。</summary>
    private void OnExitDialogHideToTray(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PortKiller.Shell.ShellViewModel shell)
            shell.Ports.CancelExitCommand.Execute(shell.Ports.ExitConfirmationId);
        if (_host?.CanHideToTray == true) _host.HideToTray();
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void DisableSystemWindowRounding()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
            {
                int preference = 1; // DWMWCP_DONOTROUND
                _ = DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref preference, sizeof(int));
            }
        }
        catch
        {
        }
    }
    private void OnResizeGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState != WindowState.Normal) return;
        if (sender is not Control c || c.Tag is not string tag) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var edge = tag switch
        {
            "N" => WindowEdge.North,
            "S" => WindowEdge.South,
            "W" => WindowEdge.West,
            "E" => WindowEdge.East,
            "NW" => WindowEdge.NorthWest,
            "NE" => WindowEdge.NorthEast,
            "SW" => WindowEdge.SouthWest,
            "SE" => WindowEdge.SouthEast,
            _ => (WindowEdge?)null
        };

        if (edge is null) return;
        BeginResizeDrag(edge.Value, e);
        e.Handled = true;
    }
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_activeConfirmationCard != null) return;
        if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            Shell?.Select("ports");
            Dispatcher.UIThread.Post(PortsPage.FocusSearch, DispatcherPriority.Input); e.Handled = true;
        }
        else if (e.Key == Key.F5) { Vm?.RefreshCommand.Execute(null); e.Handled = true; }
        else if (Shell?.IsPortsViewVisible == true) PortsPage.HandleWorkspaceKey(e);
    }
    internal MemoryDiagnosticSession StartMemoryDiagnostics(string? path = null, TimeSpan? duration = null)
        => _memoryDiagnostics ??= MemoryDiagnosticSession.Start(() => (Shell?.Desktop.CaptureMemoryDiagnosticState() ?? default) with
        { WindowVisible = IsVisible, Minimized = WindowState == WindowState.Minimized,
          RetainedContainers = PortsPage.CaptureRetainedContainerCount() }, path, duration);
    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        DisableSystemWindowRounding();
        if (MemoryDiagnosticSession.IsRequested) StartMemoryDiagnostics();
        if (Vm == null || _vmHooked) return; _vmHooked = true;
        Shell!.Desktop.RequestShutdown += OnRequestShutdown;
        Shell!.Settings.PropertyChanged += OnSettingsChanged;
        Shell.Settings.ThemeChangeRequested += OnThemeChangeRequested;
        SyncInspectorColumnLayout();
        _host = new(this, Shell, EnsureScreenFit);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Vm.StartAsync();
        ApplyRestoredWindowGeometry();
    }

    /// <summary>在窗口 Show 前预置上次保存的宽高与最大化状态，避免首帧后再改变窗口尺寸引发重绘。</summary>
    internal void PreapplyRestoredWindowGeometry()
    {
        if (Shell?.Settings is not { } settings) return;
        _geometryPreapplied = true;
        if (settings.RestoredWindowWidth is double rw && settings.RestoredWindowHeight is double rh)
        {
            Width = rw;
            Height = rh;
        }
        if (settings.RestoredWindowMaximized)
            WindowState = WindowState.Maximized;
        SyncInspectorColumnLayout();
    }

    private void ApplyRestoredWindowGeometry()
    {
        if (Shell?.Settings is not { } settings) return;
        if (_geometryPreapplied)
        {
            if (WindowState == WindowState.Normal) EnsureScreenFit();
            SyncInspectorColumnLayout();
            return;
        }
        if (settings.RestoredWindowWidth is double rw && settings.RestoredWindowHeight is double rh)
        {
            Width = rw;
            Height = rh;
            EnsureScreenFit();
        }
        if (settings.RestoredWindowMaximized)
            WindowState = WindowState.Maximized;
        SyncInspectorColumnLayout();
    }

    private void OnShellPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(PortKiller.Shell.ShellViewModel.ShowInspector))
            SyncInspectorColumnLayout();
        if (e.PropertyName == nameof(PortKiller.Shell.ShellViewModel.VisitedSettings))
            MaterializePageHost(SettingsPageHost);
        else if (e.PropertyName == nameof(PortKiller.Shell.ShellViewModel.VisitedKernel))
            MaterializePageHost(KernelPageHost);
    }

    private static void MaterializePageHost(ContentControl? host)
    {
        if (host == null) return;
        host.ApplyTemplate();
        host.Presenter?.UpdateChild();
    }
    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(PortKiller.Features.Settings.SettingsViewModel.ReduceMotion) && Shell?.Settings.ReduceMotion == true) CancelThemeTransition(); }
    private async void OnRequestShutdown()
    {
        if (_shutdownRequested) return; _shutdownRequested = true;
        Vm?.SealOperationEntries();
        _host?.SaveHudPosition();
        _memoryDiagnostics?.Stop();
        if (Vm != null) await Vm.StopAsync();
        if (_memoryDiagnostics is { } diagnostics) await diagnostics.Completion;
        PrepareClose();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime) lifetime.Shutdown();
        else Close();
    }
    public void PrepareClose()
    {
        if (_exitConfirmed) return; _exitConfirmed = true;
        SaveWindowGeometry();
        Vm?.SealOperationEntries();
        StopScreenFit(); CancelThemeTransition(); _memoryDiagnostics?.Stop(); PortsPage.StopInteractions();
        if (!_shutdownRequested) _host?.SaveHudPosition();
        Vm?.PrepareShutdown();
        if (Vm != null) Shell!.Desktop.RequestShutdown -= OnRequestShutdown;
        if (_hookedShell != null)
        {
            _hookedShell.PropertyChanged -= OnShellPropertyChanged;
            _hookedShell = null;
        }
        if (Shell != null)
        { Shell.Settings.PropertyChanged -= OnSettingsChanged; Shell.Settings.ThemeChangeRequested -= OnThemeChangeRequested; }
        _host?.Dispose(); _host = null;
    }
    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_exitConfirmed) return;
        e.Cancel = true;
        SaveWindowGeometry();
        if (_host?.CanHideToTray != true) { OnRequestShutdown(); return; }
        _host.HideToTray();
    }
    internal static double ComputeColumnWidth(double startWidth, double startX, double currentX, double minimum, double maximum)
        => PortKiller.Features.Ports.PortsView.ComputeColumnWidth(startWidth, startX, currentX, minimum, maximum);
}
