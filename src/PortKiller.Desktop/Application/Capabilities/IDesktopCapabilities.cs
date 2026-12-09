namespace PortKiller.Desktop.Application.Capabilities;

internal enum UiPriority { Normal, Background }

internal interface IDesktopUi
{
    void Post(Action action, UiPriority priority = UiPriority.Normal);
    Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal);
}

internal interface IDesktopClipboard { Task SetTextAsync(string text); }

internal interface IDesktopSystemActions
{
    bool IsAdministrator();
    bool RestartAsAdministrator();
    void OpenServicesManager();
    bool OpenProcessLocation(int pid);
}

internal interface IDesktopLifetime
{
    CancellationToken Lifetime { get; }
    bool HasStarted { get; }
    bool IsStopping { get; }
    Task StartAsync();
    Task StopAsync();
}
