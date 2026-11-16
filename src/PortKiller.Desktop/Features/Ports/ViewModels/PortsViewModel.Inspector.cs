using PortKiller.Models;
namespace PortKiller.Features.Ports;
public partial class PortsViewModel
{
    private void OnInspectorFilter(PortChipItem chip) => FilterByPortChipCommand.Execute(chip);
    private void OnInspectorKill() => KillFocusedTreeCommand.Execute(null);
    private void OnInspectorDiagnosis() => DiagnoseFocusedCommand.Execute(null);
    public PortKiller.Features.Ports.ProcessInspectorViewModel Inspector { get; }
    private void OnInspectorChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    { if (args.PropertyName == nameof(Inspector.InspectorVisible)) OnPropertyChanged(nameof(ShowInspector)); }
}
