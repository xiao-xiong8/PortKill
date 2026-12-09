using PortKiller.Models;
using PortKiller.Services;

namespace PortKiller.Modules.Ports.Abstractions;

public interface IPortScanner
{
    ScanResult ScanAllPorts(ulong previousFingerprint = 0);
    Dictionary<int, ProcessSnapshotItem> GetProcessSnapshotMap();
}

public interface ITcpConnectionResetter
{
    OperationResult ResetTcpConnection(PortConnection connection);
}
