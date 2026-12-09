using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PortKiller.Features.Ports;

namespace PortKiller.Views;

/// <summary>桌面悬浮窗 HUD：置顶不抢焦点，支持拖动、边界夹紧与唤起主窗。</summary>
public partial class HudWindow : Window
{
    private HudViewModel? Vm => DataContext as HudViewModel;

    public HudWindow() => InitializeComponent();

    public void PositionHud(double x, double y)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (!double.IsNaN(x) && !double.IsNaN(y))
        {
            int tx = (int)x, ty = (int)y;
            if ((Screens.ScreenFromPoint(new PixelPoint(tx, ty)) ?? screen) is { } hit)
            {
                var wa = hit.WorkingArea;
                int w = Math.Max(180, (int)(344 * hit.Scaling));
                int h = Math.Max(120, (int)((double.IsNaN(Height) || Height <= 0 ? 220 : Height) * hit.Scaling));
                tx = Math.Clamp(tx, wa.X, Math.Max(wa.X, wa.X + wa.Width - w));
                ty = Math.Clamp(ty, wa.Y, Math.Max(wa.Y, wa.Y + wa.Height - h));
            }
            Position = new PixelPoint(tx, ty);
            return;
        }
        if (screen is null) return;
        var area = screen.WorkingArea;
        int wp = (int)(344 * screen.Scaling);
        int hp = (int)((double.IsNaN(Height) || Height <= 0 ? 260 : Height) * screen.Scaling);
        Position = new PixelPoint(area.X + area.Width - wp - 24, area.Y + area.Height - hp - 24);
    }

    private void OnTitlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        BeginMoveDrag(e);
        SavePosition();
    }

    private void OnCloseHud(object? sender, RoutedEventArgs e) { SavePosition(); if (Vm != null) Vm.IsHudVisible = false; }
    private void OnRowPressed(object? sender, PointerPressedEventArgs e) => Vm?.ShowMainCommand.Execute(null);
    private void OnExpandMain(object? sender, RoutedEventArgs e) => Vm?.ShowMainCommand.Execute(null);
    private void SavePosition() => Vm?.SavePosition(Position.X, Position.Y);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SavePosition();
        if (Vm is { IsHudVisible: true }) { e.Cancel = true; Hide(); return; }
        base.OnClosing(e);
    }
}
