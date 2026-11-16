using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;

namespace PortKiller.Features.Ports;

public partial class PortsViewModel
{
    internal event Func<int, Task>? DiagnosisRequested;
    internal event Action? AdministratorRestartRequested;
    internal event Action<bool>? AdministratorStatusChanged;
    internal event Action? ToastActionRequested;
    private string _toastActionText = string.Empty;
    public string ToastActionText { get => _toastActionText; internal set => SetProperty(ref _toastActionText, value); }

    [RelayCommand] public void RestartAsAdmin() { if (!_shuttingDown) AdministratorRestartRequested?.Invoke(); }
    [RelayCommand] private void OpenToastAction()
    { if (!_shuttingDown && IsUpdateToast) ToastActionRequested?.Invoke(); }
}
