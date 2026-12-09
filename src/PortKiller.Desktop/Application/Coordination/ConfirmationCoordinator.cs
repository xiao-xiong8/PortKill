namespace PortKiller.Desktop.Application.Coordination;

internal sealed record ExitConfirmationRequest;
internal sealed record UpdateRestartConfirmationRequest(string Version);

/// <summary>每次呈现生成独立身份；旧页面事件不能确认或取消后续步骤。</summary>
internal sealed class ConfirmationCoordinator(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private object? _payload;
    private TimeSpan? _lifetime;
    private long _publishedAt;
    internal Guid? Id { get; private set; }
    internal event Action? Changed;
    internal void Publish<T>(T payload, TimeSpan? lifetime = null) where T : class
    {
        _payload = payload;
        _lifetime = lifetime;
        if (lifetime.HasValue) _publishedAt = _clock.GetTimestamp();
        Id = Guid.NewGuid();
        Changed?.Invoke();
    }

    internal bool IsExpired(Guid? id)
        => id.HasValue && id == Id && _lifetime is { } lifetime && _clock.GetElapsedTime(_publishedAt) >= lifetime;
    internal T? Peek<T>(Guid? id) where T : class
        => id.HasValue && id == Id ? _payload as T : null;
    internal T? Take<T>(Guid? id) where T : class
    {
        var value = Peek<T>(id);
        if (value == null) return null;
        bool expired = IsExpired(id);
        Clear();
        return expired ? null : value;
    }
    internal bool Cancel(Guid? id)
    {
        if (!id.HasValue || id != Id) return false;
        Clear(); return true;
    }
    internal void Clear() { _payload = null; _lifetime = null; Id = null; Changed?.Invoke(); }
}
