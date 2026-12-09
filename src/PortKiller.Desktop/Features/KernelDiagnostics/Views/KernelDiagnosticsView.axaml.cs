using Avalonia.Controls;
using Avalonia.Interactivity;
using PortKiller.Features.Ports;
namespace PortKiller.Features.KernelDiagnostics;
public partial class KernelDiagnosticsView : UserControl
{
    public KernelDiagnosticsView() => InitializeComponent();

    private async void OnExportReport(object? sender, RoutedEventArgs e)
    {
        if (DataContext is KernelDiagnosticsViewModel { CanExportReport: true } model)
            await PortReportPicker.SaveAsync(this, model.CaptureDiagnosticReport(), model.ExportToken, model.NotifyExport);
    }
}
