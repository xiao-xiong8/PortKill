using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace PortKiller.Desktop.Application.Coordination;

/// <summary>先登记再进入异步代码，停止后封闭入口。完成的失败由观察者记录，调用方仍可等待原异常。</summary>
internal sealed class DesktopTaskScope
{
    private readonly object _sync = new();
    private readonly HashSet<Task> _pending = new();
    private readonly Action<Exception> _failure;
    private bool _closed;
    internal DesktopTaskScope(Action<Exception> failure) => _failure = failure;
    internal Task Run(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (_closed) return Task.CompletedTask;
            _pending.Add(completion.Task);
        }
        _ = ExecuteAsync(action, completion);
        return completion.Task;
    }
    private async Task ExecuteAsync(Func<Task> action, TaskCompletionSource completion)
    {
        try { await action(); completion.TrySetResult(); }
        catch (OperationCanceledException) { completion.TrySetCanceled(); }
        catch (Exception error)
        {
            try { _failure(error); } catch { /* Logging cannot strand the completion. */ }
            completion.TrySetException(error);
            _ = completion.Task.Exception;
        }
        finally { lock (_sync) _pending.Remove(completion.Task); }
    }
    internal Task CloseAndDrainAsync()
    {
        lock (_sync) { _closed = true; return ObserveAllAsync(_pending.ToArray()); }
    }
    private static async Task ObserveAllAsync(Task[] tasks)
    { try { await Task.WhenAll(tasks); } catch { /* ExecuteAsync has already recorded failures. */ } }
}
