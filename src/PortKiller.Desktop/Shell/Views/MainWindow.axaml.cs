using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PortKiller.Features.Ports;
using PortKiller.Features.Settings;
using PortKiller.Hosting;
using PortKiller.Services;
using PortKiller.Shell;

namespace PortKiller.Views;

public partial class MainWindow : Window
{
    private static readonly TimeSpan ThemeTransitionDuration = TimeSpan.FromMilliseconds(190);
    private static readonly Geometry RestoreIconGeometry = StreamGeometry.Parse("M7 4h13v13h-3 M4 7h13v13H4z");
    private static readonly Geometry MaximizeIconGeometry = StreamGeometry.Parse("M4 4h16v16H4z");

    private DispatcherTimer? _themeTransitionTimer;
    private RenderTargetBitmap? _themeTransitionFrame;
    private int _themeTransitionGeneration;
    private DesktopWindowHost? _host;
    private ShellViewModel? _hookedShell;
    private MemoryDiagnosticSession? _memoryDiagnostics;
    private double _lastNormalWidth = 1360, _lastNormalHeight = 840;
    private bool _exitConfirmed, _vmHooked, _shutdownRequested, _geometryPreapplied;

    private ShellViewModel? Shell => DataContext as ShellViewModel;
    private PortsViewModel? Vm => Shell?.Ports;

    public MainWindow()
    {
        InitializeComponent();
        InitializeScreenFit();
        InitializeUpdateSignals();
        InitializeConfirmationDialogs();
        Closing += OnWindowClosing;
        PositionChanged += (_, _) => PortsPage.PokeListInteraction();
        Resized += (_, _) => PortsPage.PokeListInteraction();
        UpdateMaxButtonVisual();
    }

    private void OnThemeChangeRequested(string previous, string next)
    {
        if (Shell?.Settings is not { ReduceMotion: false } ||
            !SettingsViewModel.ShouldAnimateThemeTransition(previous, next, reduceMotion: false))
        { CancelThemeTransition(); return; }

        StopThemeTransitionTimer();
        ThemeTransitionOverlay.Transitions = null;
        ThemeTransitionOverlay.Opacity = 1;
        ThemeTransitionOverlay.IsVisible = false;
        RenderTargetBitmap? frame = null;
        try
        {
            double scale = Math.Max(1, RenderScaling);
            var size = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(WindowFrameBorder.Bounds.Width * scale)),
                Math.Max(1, (int)Math.Ceiling(WindowFrameBorder.Bounds.Height * scale)));
            frame = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
            frame.Render(WindowFrameBorder);
        }
        catch { frame?.Dispose(); CancelThemeTransition(); return; }

        int generation = ++_themeTransitionGeneration;
        ReleaseThemeTransitionFrame();
        _themeTransitionFrame = frame;
        ThemeTransitionOverlay.Source = frame;
        ThemeTransitionOverlay.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = ThemeTransitionDuration, Easing = new CubicEaseOut() }
        };
        ThemeTransitionOverlay.Opacity = 1;
        ThemeTransitionOverlay.IsVisible = true;

        Dispatcher.UIThread.Post(() => Dispatcher.UIThread.Post(() =>
        {
            if (generation != _themeTransitionGeneration || !ThemeTransitionOverlay.IsVisible) return;
            ThemeTransitionOverlay.Opacity = 0;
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

    private void StopThemeTransitionTimer() { _themeTransitionTimer?.Stop(); _themeTransitionTimer = null; }

    private void ReleaseThemeTransitionFrame()
    {
        var frame = _themeTransitionFrame;
        _themeTransitionFrame = null;
        ThemeTransitionOverlay.Source = null;
        frame?.Dispose();
    }

    private void CancelThemeTransition()
    {
        _themeTransitionGeneration++;
        StopThemeTransitionTimer();
        ThemeTransitionOverlay.Transitions = null;
        ThemeTransitionOverlay.Opacity = 0;
        ThemeTransitionOverlay.IsVisible = false;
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
            if (_hookedShell != null) _hookedShell.PropertyChanged -= OnShellPropertyChanged;
            _hookedShell = Shell;
            if (_hookedShell != null) _hookedShell.PropertyChanged += OnShellPropertyChanged;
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
        string label = maximized ? "还原" : "最大化";
        MaxButtonIcon.Data = maximized ? RestoreIconGeometry : MaximizeIconGeometry;
        ToolTip.SetTip(MaxButton, label);
        AutomationProperties.SetName(MaxButton, label);
    }

    private void SyncInspectorColumnLayout()
    {
        if (Shell == null || WorkspaceShellGrid.ColumnDefinitions.Count < 4) return;
        var col = WorkspaceShellGrid.ColumnDefinitions[3];
        if (Shell.ShowInspector)
        {
            col.MinWidth = 280;
            col.MaxWidth = 480;
            col.Width = new GridLength(Math.Clamp(Shell.Settings.InspectorWidth, 280, 480), GridUnitType.Pixel);
        }
        else
        {
            col.MinWidth = 0;
            col.Width = new GridLength(0, GridUnitType.Pixel);
        }
    }

    private void OnInspectorSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (Shell == null || WorkspaceShellGrid.ColumnDefinitions.Count < 4) return;
        double actual = WorkspaceShellGrid.ColumnDefinitions[3].ActualWidth;
        if (actual is >= 280 and <= 480) Shell.Settings.SaveInspectorWidth(actual);
    }

    private void SaveWindowGeometry()
    {
        if (Shell == null || !IsVisible) return;
        bool maximized = WindowState == WindowState.Maximized;
        double w = maximized ? _lastNormalWidth : Width, h = maximized ? _lastNormalHeight : Height;
        if (double.IsFinite(w) && double.IsFinite(h) && w >= 600 && h >= 400)
            Shell.Settings.SaveWindowLayout(w, h, maximized);
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual v && (v is Button || v.FindAncestorOfType<Button>() != null)) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) ToggleMaximize();
        else BeginMoveDrag(e);
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnToggleMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnExitDialogHideToTray(object? sender, RoutedEventArgs e)
    {
        if (Shell is { } shell) shell.Ports.CancelExitCommand.Execute(shell.Ports.ExitConfirmationId);
        if (_host?.CanHideToTray == true) _host.HideToTray();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void DisableSystemWindowRounding()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
            { int preference = 1; _ = DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int)); }
        }
        catch { }
    }

    private void OnResizeGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState != WindowState.Normal || sender is not Control { Tag: string tag } || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        WindowEdge? edge = tag switch
        {
            "N" => WindowEdge.North, "S" => WindowEdge.South, "W" => WindowEdge.West, "E" => WindowEdge.East,
            "NW" => WindowEdge.NorthWest, "NE" => WindowEdge.NorthEast, "SW" => WindowEdge.SouthWest, "SE" => WindowEdge.SouthEast,
            _ => null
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
            Dispatcher.UIThread.Post(PortsPage.FocusSearch, DispatcherPriority.Input);
            e.Handled = true;
        }
        else if (e.Key == Key.F5) { Vm?.RefreshCommand.Execute(null); e.Handled = true; }
        else if (Shell?.IsPortsViewVisible == true) PortsPage.HandleWorkspaceKey(e);
    }

    internal MemoryDiagnosticSession StartMemoryDiagnostics(string? path = null, TimeSpan? duration = null)
        => _memoryDiagnostics ??= MemoryDiagnosticSession.Start(() => (Shell?.Desktop.CaptureMemoryDiagnosticState() ?? default) with
        {
            WindowVisible = IsVisible,
            Minimized = WindowState == WindowState.Minimized,
            RetainedContainers = PortsPage.CaptureRetainedContainerCount()
        }, path, duration);

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        DisableSystemWindowRounding();
        if (MemoryDiagnosticSession.IsRequested) StartMemoryDiagnostics();
        if (Vm == null || _vmHooked) return;
        _vmHooked = true;
        Shell!.Desktop.RequestShutdown += OnRequestShutdown;
        Shell.Settings.PropertyChanged += OnSettingsChanged;
        Shell.Settings.ThemeChangeRequested += OnThemeChangeRequested;
        SyncInspectorColumnLayout();
        _host = new(this, Shell, EnsureScreenFit);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Vm.StartAsync();
        ApplyRestoredWindowGeometry(preapply: false);
    }

    internal void PreapplyRestoredWindowGeometry() => ApplyRestoredWindowGeometry(preapply: true);

    private void ApplyRestoredWindowGeometry(bool preapply)
    {
        if (Shell?.Settings is not { } settings) return;
        if (preapply) _geometryPreapplied = true;
        if (!preapply && _geometryPreapplied)
        {
            if (WindowState == WindowState.Normal) EnsureScreenFit();
            SyncInspectorColumnLayout();
            return;
        }
        if (settings.RestoredWindowWidth is double rw && settings.RestoredWindowHeight is double rh)
        {
            Width = rw;
            Height = rh;
            if (!preapply) EnsureScreenFit();
        }
        if (settings.RestoredWindowMaximized) WindowState = WindowState.Maximized;
        SyncInspectorColumnLayout();
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ShellViewModel.ShowInspector))
            SyncInspectorColumnLayout();
        if (e.PropertyName == nameof(ShellViewModel.VisitedSettings)) MaterializePageHost(SettingsPageHost);
        else if (e.PropertyName == nameof(ShellViewModel.VisitedKernel)) MaterializePageHost(KernelPageHost);
    }

    private static void MaterializePageHost(ContentControl? host)
    {
        if (host == null) return;
        host.ApplyTemplate();
        host.Presenter?.UpdateChild();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(SettingsViewModel.ReduceMotion) && Shell?.Settings.ReduceMotion == true) CancelThemeTransition(); }

    private async void OnRequestShutdown()
    {
        if (_shutdownRequested) return;
        _shutdownRequested = true;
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
        if (_exitConfirmed) return;
        _exitConfirmed = true;
        SaveWindowGeometry();
        Vm?.SealOperationEntries();
        StopScreenFit();
        CancelThemeTransition();
        _memoryDiagnostics?.Stop();
        PortsPage.StopInteractions();
        if (!_shutdownRequested) _host?.SaveHudPosition();
        Vm?.PrepareShutdown();
        if (Vm != null) Shell!.Desktop.RequestShutdown -= OnRequestShutdown;
        if (_hookedShell != null) { _hookedShell.PropertyChanged -= OnShellPropertyChanged; _hookedShell = null; }
        if (Shell != null)
        {
            Shell.Settings.PropertyChanged -= OnSettingsChanged;
            Shell.Settings.ThemeChangeRequested -= OnThemeChangeRequested;
        }
        _host?.Dispose();
        _host = null;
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
        => PortsView.ComputeColumnWidth(startWidth, startX, currentX, minimum, maximum);
}
