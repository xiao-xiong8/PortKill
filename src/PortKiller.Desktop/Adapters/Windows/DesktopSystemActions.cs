using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Native;
using PortKiller.Services;

namespace PortKiller.Adapters.Windows;

internal sealed class DesktopSystemActions(ProcessManagerService processes) : IDesktopSystemActions, IDesktopClipboard
{
    public bool IsAdministrator() => SecurityHelper.IsRunningAsAdministrator();
    public bool RestartAsAdministrator() => SecurityHelper.RestartAsAdministrator();
    public void OpenServicesManager() => HttpSysDiagnosticService.OpenServicesManager();
    public bool OpenProcessLocation(int pid) => processes.OpenProcessLocation(pid);
    public async Task SetTextAsync(string text)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }
}
