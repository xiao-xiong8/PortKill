using System;
using System.Collections.Generic;
using System.Linq;
using PortKiller.Models;

namespace PortKiller.Desktop.Application.Ports;

internal interface IPortWorkspaceSnapshotSource
{
    IReadOnlyList<PortConnection> Snapshot { get; }
    event Action? Changed;
}

/// <summary>发布时及跨消费者读取时复制，显示行不能反向改写已发布输入。</summary>
internal sealed class PortWorkspaceSnapshotSource : IPortWorkspaceSnapshotSource
{
    private readonly object _sync = new();
    private PortConnection[] _snapshot = [];
    public IReadOnlyList<PortConnection> Snapshot
    { get { lock (_sync) return Array.AsReadOnly(_snapshot.Select(PortSnapshots.Copy).ToArray()); } }
    public event Action? Changed;
    internal void Publish(IReadOnlyList<PortConnection> items)
    {
        var snapshot = items.Select(PortSnapshots.Copy).ToArray();
        lock (_sync) _snapshot = snapshot;
        Changed?.Invoke();
    }
}

internal static class PortSnapshots
{
    internal static PortConnection Copy(PortConnection row) => new()
    {
        Protocol = row.Protocol, IpVersion = row.IpVersion,
        LocalAddress = row.LocalAddress, LocalPort = row.LocalPort,
        RemoteAddress = row.RemoteAddress, RemotePort = row.RemotePort,
        State = row.State, RawState = row.RawState,
        RawLocalAddr = row.RawLocalAddr, RawLocalPort = row.RawLocalPort,
        RawRemoteAddr = row.RawRemoteAddr, RawRemotePort = row.RawRemotePort,
        Pid = row.Pid, ProcessCreationTime = row.ProcessCreationTime,
        ProcessName = row.ProcessName, ParentPid = row.ParentPid, ProcessPath = row.ProcessPath,
        IsSystemProtected = row.IsSystemProtected, IsHttpSys = row.IsHttpSys,
        IsDockerPublication = row.IsDockerPublication, DockerOwnership = row.DockerOwnership
    };
}
