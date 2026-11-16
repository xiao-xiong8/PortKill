using System;

namespace PortKiller.Desktop.Application.Coordination;

internal enum DesktopOperationKind { Ports, DockerPolicy, Update }

/// <summary>只协调写操作。锁不跨越 await 或用户确认；读取和复检不申请租约。</summary>
internal sealed class DesktopOperationGate
{
    private readonly object _sync = new();
    private Lease? _active;
    private bool _stopped;
    internal bool HasRequest { get { lock (_sync) return _active != null; } }
    internal bool IsExecuting { get { lock (_sync) return _active?.Executing == true; } }

    internal Lease? TryBegin(DesktopOperationKind kind)
    {
        lock (_sync)
        {
            if (_stopped || _active != null) return null;
            return _active = new Lease(this, kind);
        }
    }

    internal bool TryResume(Lease? request, Guid? expectedId = null)
    {
        lock (_sync)
        {
            if (_stopped || request == null || !ReferenceEquals(_active, request)
                || request.Executing || (expectedId.HasValue && expectedId != request.Id)) return false;
            request.Executing = true;
            return true;
        }
    }

    internal void Pause(Lease request)
    {
        lock (_sync)
            if (ReferenceEquals(_active, request)) request.Executing = false;
    }

    private void Complete(Lease request)
    {
        lock (_sync)
            if (ReferenceEquals(_active, request)) _active = null;
    }

    internal void Stop()
    {
        lock (_sync) { _stopped = true; _active = null; }
    }

    internal sealed class Lease : IDisposable
    {
        private readonly DesktopOperationGate _owner;
        internal Lease(DesktopOperationGate owner, DesktopOperationKind kind)
        { _owner = owner; Kind = kind; }
        internal Guid Id { get; } = Guid.NewGuid();
        internal DesktopOperationKind Kind { get; }
        internal bool Executing { get; set; } = true;
        public void Dispose() => _owner.Complete(this);
    }
}
