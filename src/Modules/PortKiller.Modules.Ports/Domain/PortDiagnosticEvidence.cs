namespace PortKiller.Services;

internal enum PortDiagnosticState { Observed, Candidate, NoneObserved, Unavailable }

internal sealed record PortDiagnosticEvidence(string Source, int Port, DateTimeOffset ObservedAt,
    PortDiagnosticState State, IReadOnlyList<string> Details)
{
    public override string ToString()
    {
        string state = State switch
        {
            PortDiagnosticState.Observed => "已观测",
            PortDiagnosticState.Candidate => "候选，需要核对归属",
            PortDiagnosticState.NoneObserved => "本次未发现对应记录",
            _ => "无法验证"
        };
        return $"[{Source} · {state} · {ObservedAt:HH:mm:ss}]" +
            (Details.Count == 0 ? "" : $"\n{string.Join("\n", Details.Take(32))}");
    }
}
