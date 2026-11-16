using Avalonia.Controls;
using Avalonia.Input;
using PortKiller.Models;
namespace PortKiller.Features.Ports;
public partial class ProcessInspectorView : UserControl
{
    public ProcessInspectorView() => InitializeComponent();
    private void OnPortChipPressed(object? sender, PointerPressedEventArgs e)
    { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && sender is Control { DataContext: PortChipItem chip })
        (DataContext as ProcessInspectorViewModel)?.FilterPortCommand.Execute(chip); }
    private void OnExePathPressed(object? sender, PointerPressedEventArgs e)
    { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) (DataContext as ProcessInspectorViewModel)?.CopyExePathCommand.Execute(null); }
}
