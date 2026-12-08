using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PortKiller.Models;

namespace PortKiller.Desktop.Application.Ports;

internal interface IPortWorkspaceSnapshotSource
{
    IReadOnlyList<PortConnection> Snapshot { get; }
    IReadOnlyList<PortConnection> CopyKernelListeners();
    (int Total, int Listening, IReadOnlyList<PortConnection> Rows) CopyHudListeners();
    event Action? Changed;
}

/// <summary>工作区持有独立快照，跨消费者只复制所需记录。</summary>
internal sealed class PortWorkspaceSnapshotSource : IPortWorkspaceSnapshotSource
{
    private IReadOnlyList<PortConnection> _snapshot = Array.Empty<PortConnection>();
    public IReadOnlyList<PortConnection> Snapshot
        => Array.AsReadOnly(Volatile.Read(ref _snapshot).Select(PortSnapshots.Copy).ToArray());
    public IReadOnlyList<PortConnection> CopyKernelListeners()
        => Volatile.Read(ref _snapshot).Where(x => x.IsKernelHeld && (x.IsListening || x.IsHttpSys))
            .OrderBy(x => x.LocalPort).Select(PortSnapshots.Copy).ToArray();

    public (int Total, int Listening, IReadOnlyList<PortConnection> Rows) CopyHudListeners()
    {
        var snapshot = Volatile.Read(ref _snapshot);
        int listening = 0;
        // HUD 最多保留 4 条，避免为托盘悬浮窗排序或复制整个连接表。
        var rows = new List<PortConnection>(4);
        foreach (var item in snapshot)
        {
            if (!item.IsListening) continue;
            listening++;
            if (rows.Count == 4 && item.LocalPort >= rows[^1].LocalPort) continue;
            int position = 0;
            bool duplicate = false;
            while (position < rows.Count && rows[position].LocalPort <= item.LocalPort)
            {
                if (rows[position].LocalPort == item.LocalPort && rows[position].Pid == item.Pid)
                {
                    duplicate = true;
                    break;
                }
                position++;
            }
            if (duplicate) continue;
            if (rows.Count == 4) rows.RemoveAt(3);
            rows.Insert(position, item);
        }
        for (int i = 0; i < rows.Count; i++) rows[i] = PortSnapshots.Copy(rows[i]);
        return (snapshot.Count, listening, rows);
    }

    public event Action? Changed;
    internal void Publish(IReadOnlyList<PortConnection> items) =>
        PublishOwned(Array.AsReadOnly(items.Select(PortSnapshots.Copy).ToArray()));

    /// <summary>接收工作区独占的记录集合，发布后生产者和消费者均不修改原始行。</summary>
    internal void PublishOwned(IReadOnlyList<PortConnection> items)
    {
        Volatile.Write(ref _snapshot, items);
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
