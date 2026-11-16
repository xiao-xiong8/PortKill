using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using PortKiller.Desktop.Application.Capabilities;

namespace PortKiller.Presentation;

internal sealed class DesktopUi : IDesktopUi
{
    private static DispatcherPriority Priority(UiPriority priority)
        => priority == UiPriority.Background ? DispatcherPriority.Background : DispatcherPriority.Normal;
    public void Post(Action action, UiPriority priority = UiPriority.Normal)
        => Dispatcher.UIThread.Post(action, Priority(priority));
    public async Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        => await Dispatcher.UIThread.InvokeAsync(action, Priority(priority));
}
