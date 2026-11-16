using PortKiller.Desktop.Application.Coordination;

namespace PortKiller.Regression;

internal static class DesktopOperationGateChecks
{
    internal static void RequestOwnership()
    {
        var gate = new DesktopOperationGate();
        var winners = new System.Collections.Concurrent.ConcurrentBag<DesktopOperationGate.Lease>();
        Parallel.For(0, 32, _ => { if (gate.TryBegin(DesktopOperationKind.Ports) is { } lease) winners.Add(lease); });
        Program.Assert(winners.Count == 1 && gate.HasRequest && gate.IsExecuting, "竞争准备接受了多个请求。");
        var first = winners.Single();
        gate.Pause(first);
        Program.Assert(!gate.IsExecuting && gate.TryBegin(DesktopOperationKind.Update) == null,
            "等待确认时释放了请求所有权。");
        Program.Assert(!gate.TryResume(first, Guid.NewGuid()) && gate.TryResume(first, first.Id)
            && !gate.TryResume(first, first.Id), "过期或重复确认取得了执行权。");
        first.Dispose();
        var second = gate.TryBegin(DesktopOperationKind.Update)!;
        first.Dispose();
        Program.Assert(gate.HasRequest && !gate.TryResume(first), "旧请求终结释放了新请求。");
        gate.Pause(second);
        gate.Stop();
        Program.Assert(!gate.TryResume(second) && gate.TryBegin(DesktopOperationKind.Ports) == null,
            "停止后仍可恢复或创建操作。");
    }
}
