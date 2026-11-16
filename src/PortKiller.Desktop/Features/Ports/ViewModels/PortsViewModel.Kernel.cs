using System.Threading.Tasks;
namespace PortKiller.Features.Ports;
public partial class PortsViewModel
{
    public PortKiller.Features.KernelDiagnostics.KernelDiagnosticsViewModel Kernel { get; }
    private void MaybeRefreshKernelView() => Kernel.RefreshSnapshot();
    private Task DiagnosePortAsync(int port) => Kernel.DiagnosePortAsync(port);
}
