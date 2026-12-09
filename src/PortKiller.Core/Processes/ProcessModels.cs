namespace PortKiller.Models;

public interface IProcessMetadataProvider : IDisposable
{
    event Action? Changed;
    IReadOnlyDictionary<ProcessIdentity, ProcessMetadata> Snapshot { get; }
    IProcessMetadataSession CreateSession();
}

public interface IProcessMetadataSession : IDisposable
{
    IReadOnlyDictionary<int, ProcessObservation> Observe(IReadOnlyList<ProcessReference> processes);
}

public readonly record struct ProcessIdentity(int Pid, long CreationTime) { public bool IsVerified => Pid > 4 && CreationTime > 0; }
public readonly record struct ProcessReference(int Pid, string ProcessName);
public readonly record struct ProcessTerminationTarget(ProcessIdentity Identity, string Name) { public int Pid => Identity.Pid; }
public sealed record ProcessObservation(ProcessIdentity Identity, string ProcessName, string? ProcessPath);

public enum ProcessMetadataState { Pending, Available, Unavailable }

public sealed record ProcessMetadata(string ApplicationName, string FileDescription, string ProductName, ProcessMetadataState State)
{
    public static ProcessMetadata Pending { get; } = new("", "", "", ProcessMetadataState.Pending);
    public static ProcessMetadata Unavailable { get; } = new("", "", "", ProcessMetadataState.Unavailable);
}

public class ProcessSnapshotItem
{
    public int Pid { get; set; }
    public int ParentPid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
}
