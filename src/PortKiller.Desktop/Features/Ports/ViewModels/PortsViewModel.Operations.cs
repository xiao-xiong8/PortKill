using System;
using PortKiller.Desktop.Application.Coordination;

namespace PortKiller.Features.Ports;

public partial class PortsViewModel
{
    private DesktopOperationGate Operations => _dependencies.Operations;
    internal void SealOperationEntries() => Operations.Stop();
    private DesktopOperationGate.Lease? _operationRequest;
    private bool _operationBusy => Operations.IsExecuting;
    private readonly ConfirmationCoordinator _confirmations;
    private void OnConfirmationChanged() => OnPropertyChanged(nameof(ConfirmationId));
    public Guid? ConfirmationId => _confirmations.Id;
    private void PresentConfirmation<T>(T request) where T : class
    { _confirmations.Publish(request); OnPropertyChanged(nameof(ConfirmationId)); }
    private T? ContinueConfirmation<T>(Guid? id) where T : class
    {
        if (_confirmations.Peek<T>(id) == null || _shuttingDown || IsExitConfirmVisible
            || !Operations.TryResume(_operationRequest, _operationRequest?.Id)) return null;
        var request = _confirmations.Take<T>(id);
        OnPropertyChanged(nameof(ConfirmationId)); return request;
    }
    private bool CancelConfirmation(Guid? id)
    {
        if (_operationBusy || !_confirmations.Cancel(id)) return false;
        CompleteOperation(_operationRequest?.Id); return true;
    }

    private bool TryBeginOperation(DesktopOperationKind kind = DesktopOperationKind.Ports)
    {
        if (IsOperationBlocked || IsExitConfirmVisible) return false;
        _operationRequest = Operations.TryBegin(kind);
        OnPropertyChanged(nameof(ConfirmationId));
        return _operationRequest != null;
    }

    private void FinishOperationStep()
    {
        var request = _operationRequest;
        if (request == null) return;
        if (!_shuttingDown && (IsFamilyConfirmVisible || IsInterceptVisible || IsDockerConfirmVisible || Docker.HasSession))
            Operations.Pause(request);
        else { _confirmations.Clear(); CompleteOperation(request.Id); }
    }

    private void CompleteOperation(Guid? id)
    {
        if (_operationRequest is not { } request || id != request.Id) return;
        request.Dispose();
        _operationRequest = null;
        OnPropertyChanged(nameof(ConfirmationId));
    }
}
