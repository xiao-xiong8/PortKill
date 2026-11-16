using System.Threading;
using System.Threading.Tasks;

namespace PortKiller.Desktop.Application.Capabilities;

internal interface IDesktopLifetime
{
    CancellationToken Lifetime { get; }
    bool HasStarted { get; }
    bool IsStopping { get; }
    Task StartAsync();
    Task StopAsync();
}
