using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace PortKiller.Views;

public partial class MainWindow
{
    private DispatcherTimer? _screenFitTimer;
    private PixelRect _lastWorkingArea;
    private double _lastScreenScale;
    private bool _screenFitAttached, _applyingScreenFit;

    private void InitializeScreenFit()
    {
        if (Screens.Primary is { } screen) FitToScreen(screen, startup: true);
        Opened += (_, _) =>
        {
            if (!_screenFitAttached)
            {
                Screens.Changed += OnScreensChanged;
                ScalingChanged += OnWindowScalingChanged;
                PositionChanged += OnScreenPositionChanged;
                _screenFitAttached = true;
            }
            EnsureScreenFit();
        };
        Closed += (_, _) => StopScreenFit();
    }

    private void OnScreensChanged(object? sender, EventArgs e) => QueueScreenFit();
    private void OnWindowScalingChanged(object? sender, EventArgs e) => QueueScreenFit();

    private void OnScreenPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (_applyingScreenFit || !IsVisible) return;
        if (Screens.ScreenFromWindow(this) is { } screen && (screen.WorkingArea != _lastWorkingArea || screen.Scaling != _lastScreenScale))
            QueueScreenFit();
    }

    private void QueueScreenFit()
    {
        if (!_screenFitAttached || _exitConfirmed || _applyingScreenFit) return;
        if (_screenFitTimer == null)
        {
            _screenFitTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
            _screenFitTimer.Tick += (_, _) => { _screenFitTimer.Stop(); if (IsVisible && !_exitConfirmed) EnsureScreenFit(); };
        }
        _screenFitTimer.Stop();
        _screenFitTimer.Start();
    }

    internal void EnsureScreenFit()
    {
        if (_applyingScreenFit) return;
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
            FitToScreen(screen, startup: false);
    }

    private void FitToScreen(Screen screen, bool startup)
    {
        if (screen.WorkingArea.Width <= 0 || screen.WorkingArea.Height <= 0) return;
        var placement = CalculateScreenFit(screen.WorkingArea, screen.Scaling, new Size(Width, Height), Position, startup);
        _applyingScreenFit = true;
        try
        {
            MinWidth = placement.Minimum.Width;
            MinHeight = placement.Minimum.Height;
            if (WindowState == WindowState.Normal)
            {
                Width = placement.Size.Width;
                Height = placement.Size.Height;
                if (!startup) Position = placement.Position;
            }
            _lastWorkingArea = screen.WorkingArea;
            _lastScreenScale = screen.Scaling;
        }
        finally { _applyingScreenFit = false; }
    }

    internal readonly record struct ScreenPlacement(Size Size, Size Minimum, PixelPoint Position);

    internal static ScreenPlacement CalculateScreenFit(PixelRect workArea, double scale, Size requested, PixelPoint position, bool startup)
    {
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        double workWidth = workArea.Width / scale, workHeight = workArea.Height / scale;
        double margin = Math.Min(16, Math.Min(workWidth, workHeight) / 20);
        double availableWidth = Math.Max(1, Math.Floor(workWidth - 2 * margin));
        double availableHeight = Math.Max(1, Math.Floor(workHeight - 2 * margin));
        var minimum = new Size(Math.Min(960, availableWidth), Math.Min(540, availableHeight));
        double widthLimit = startup ? Math.Min(availableWidth, Math.Floor(workWidth * .92)) : availableWidth;
        double heightLimit = startup ? Math.Min(availableHeight, Math.Floor(workHeight * .92)) : availableHeight;
        var size = new Size(
            Math.Clamp(double.IsFinite(requested.Width) ? requested.Width : 1360, minimum.Width, Math.Max(minimum.Width, widthLimit)),
            Math.Clamp(double.IsFinite(requested.Height) ? requested.Height : 840, minimum.Height, Math.Max(minimum.Height, heightLimit)));
        int widthPx = (int)Math.Ceiling(size.Width * scale), heightPx = (int)Math.Ceiling(size.Height * scale);
        int marginPx = (int)Math.Floor(margin * scale);
        int left = workArea.X + marginPx, top = workArea.Y + marginPx;
        int right = Math.Max(left, workArea.Right - marginPx - widthPx), bottom = Math.Max(top, workArea.Bottom - marginPx - heightPx);
        var point = startup
            ? new PixelPoint(workArea.X + (workArea.Width - widthPx) / 2, workArea.Y + (workArea.Height - heightPx) / 2)
            : new PixelPoint(Math.Clamp(position.X, left, right), Math.Clamp(position.Y, top, bottom));
        return new ScreenPlacement(size, minimum, point);
    }

    private void StopScreenFit()
    {
        _screenFitTimer?.Stop();
        if (!_screenFitAttached) return;
        Screens.Changed -= OnScreensChanged;
        ScalingChanged -= OnWindowScalingChanged;
        PositionChanged -= OnScreenPositionChanged;
        _screenFitAttached = false;
    }
}
