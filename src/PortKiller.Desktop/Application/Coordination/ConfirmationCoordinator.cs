using System;

namespace PortKiller.Desktop.Application.Coordination;

internal sealed record ExitConfirmationRequest;
internal sealed record UpdateRestartConfirmationRequest(string Version);

/// <summary>每次呈现生成独立身份；旧页面事件不能确认或取消后续步骤。</summary>
internal sealed class ConfirmationCoordinator
{
    private object? _payload;
    internal Guid? Id { get; private set; }
    internal event Action? Changed;
    internal void Publish<T>(T payload) where T : class
    { _payload = payload; Id = Guid.NewGuid(); Changed?.Invoke(); }
    internal T? Peek<T>(Guid? id) where T : class
        => id.HasValue && id == Id ? _payload as T : null;
    internal T? Take<T>(Guid? id) where T : class
    {
        var value = Peek<T>(id);
        if (value != null) Clear();
        return value;
    }
    internal bool Cancel(Guid? id)
    {
        if (!id.HasValue || id != Id) return false;
        Clear(); return true;
    }
    internal void Clear() { _payload = null; Id = null; Changed?.Invoke(); }
}
