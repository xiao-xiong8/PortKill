using System;

namespace PortKiller.Desktop.Application.Coordination;

internal enum DesktopHostAction { ShowMain, ShowUpdates, Shutdown }
internal sealed record DesktopNotice(string Title, string Description, bool IsError, bool IsUpdate);

internal sealed class DesktopNotifications(Action<string, Exception?> log, PortKiller.Desktop.Application.Capabilities.IDesktopUi ui)
{
    internal event Action<DesktopNotice>? Published;
    internal event Action<DesktopHostAction>? HostRequested;
    internal void Show(string title, string description, bool isError = false, bool isUpdate = false)
        => ui.Post(() => Published?.Invoke(new(title, description, isError, isUpdate)));
    internal void Failure(string action, Exception error)
    { log(action, error); Show(action, error.GetBaseException().Message, true); }
    internal void RequestHost(DesktopHostAction action) => ui.Post(() => HostRequested?.Invoke(action));
    internal void Log(string source, Exception error) => log(source, error);
    internal void TryCleanup(string source, Action cleanup)
    { try { cleanup(); } catch (Exception error) { log(source, error); } }
}
