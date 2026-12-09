using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using PortKiller.Models;
using PortKiller.Modules.Ports.Abstractions;
using PortKiller.Native;

namespace PortKiller.Services;

public class NetworkScannerService : IPortScanner
{
    private const int TableReadAttempts = 3;
    private delegate uint TableReader(IntPtr buffer, ref int size);
    private unsafe delegate PortConnection RowConverter<T>(T* row) where T : unmanaged;

    private IProcessMetadataSession? _metadataSession;
    internal void SetMetadataSession(IProcessMetadataSession session) => _metadataSession = session;

    public virtual ScanResult ScanAllPorts(ulong previousFingerprint = 0)
    {
        var sw = Stopwatch.StartNew();
        long capturedBefore = DateTime.UtcNow.ToFileTimeUtc();
        Dictionary<int, ProcessSnapshotItem> processMap = null!;
        List<PortConnection> tcp4 = null!, tcp6 = null!, udp4 = null!, udp6 = null!;
        Parallel.Invoke(
            () => processMap = GetProcessSnapshotMap(),
            () => tcp4 = FetchTcp4(), () => tcp6 = FetchTcp6(),
            () => udp4 = FetchUdp4(), () => udp6 = FetchUdp6());
        return AssembleSnapshot([tcp4, tcp6, udp4, udp6], processMap, previousFingerprint, sw, capturedBefore);
    }

    private ScanResult AssembleSnapshot(List<PortConnection>[] sources, Dictionary<int, ProcessSnapshotItem> processMap,
        ulong previousFingerprint, Stopwatch clock, long capturedBefore)
    {
        int capacity = 0;
        foreach (var s in sources) capacity += s.Count;
        var allItems = new List<PortConnection>(capacity);
        IReadOnlyDictionary<int, ProcessObservation>? observations = null;
        if (_metadataSession != null)
        {
            var refs = new Dictionary<int, ProcessReference>();
            foreach (var source in sources)
                foreach (var item in source)
                    if (item.Pid > 4 && !item.IsTimeWait && processMap.TryGetValue(item.Pid, out var proc))
                        refs.TryAdd(item.Pid, new ProcessReference(item.Pid, proc.ProcessName));
            if (refs.Count > 0)
            {
                var arr = new ProcessReference[refs.Count];
                int idx = 0;
                foreach (var r in refs.Values) arr[idx++] = r;
                observations = _metadataSession.Observe(arr);
            }
        }

        int listeningCount = 0;
        ulong fingerprint = 14695981039346656037UL;
        foreach (var source in sources)
        {
            foreach (var item in source)
            {
                if (processMap.TryGetValue(item.Pid, out var process))
                { item.ProcessName = process.ProcessName; item.ParentPid = process.ParentPid; }
                else item.ProcessName = item.Pid == 0 ? "System Idle Process" : item.Pid == 4 ? "System" : "Unknown";
                item.IsSystemProtected = ProcessManagerService.IsAbsolutelyProtected(item.Pid, item.ProcessName);

                if (!item.IsTimeWait && observations != null && observations.TryGetValue(item.Pid, out var obs)
                    && obs.Identity.CreationTime <= capturedBefore)
                { item.ProcessCreationTime = obs.Identity.CreationTime; item.ProcessPath = obs.ProcessPath; }
                if (item.IsListening) listeningCount++;
                fingerprint += CalculateRowHash(item);
                allItems.Add(item);
            }
        }
        clock.Stop();
        return new ScanResult
        {
            Items = allItems, ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds,
            ListeningCount = listeningCount, TcpCount = sources[0].Count + sources[1].Count,
            UdpCount = sources[2].Count + sources[3].Count, Fingerprint = fingerprint,
            HasChanged = previousFingerprint == 0 || previousFingerprint != fingerprint
        };
    }

    private static ulong CalculateRowHash(PortConnection item)
    {
        const ulong prime = 1099511628211UL;
        ulong h = 14695981039346656037UL;
        h = (h ^ (item.Protocol == "TCP" ? 6u : 17u)) * prime;
        h = (h ^ (item.IpVersion == "IPv4" ? 4u : 6u)) * prime;
        h = (h ^ (uint)item.LocalPort) * prime;
        h = (h ^ (uint)item.RemotePort) * prime;
        h = (h ^ (uint)item.Pid) * prime;
        h = (h ^ (ulong)item.ProcessCreationTime) * prime;
        h = (h ^ (uint)item.RawState) * prime;
        h = (h ^ (uint)item.ParentPid) * prime;
        h = (h ^ item.RawLocalAddr) * prime;
        h = (h ^ item.RawLocalPort) * prime;
        h = (h ^ item.RawRemoteAddr) * prime;
        h = (h ^ item.RawRemotePort) * prime;
        h = (h ^ (item.IsSystemProtected ? 1u : 0u)) * prime;
        h = (h ^ (item.IsHttpSys ? 1u : 0u)) * prime;
        FoldChars(ref h, item.LocalAddress, prime);
        FoldChars(ref h, item.RemoteAddress, prime);
        FoldChars(ref h, item.ProcessName, prime);
        FoldChars(ref h, item.ProcessPath ?? string.Empty, prime);
        return h;
    }

    public virtual Dictionary<int, ProcessSnapshotItem> GetProcessSnapshotMap()
    {
        var map = new Dictionary<int, ProcessSnapshotItem>(512);
        IntPtr hSnapshot = NativeMethods.CreateToolhelp32Snapshot(SnapshotFlags.Process, 0);
        if (hSnapshot == IntPtr.Zero || hSnapshot == new IntPtr(-1))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "读取进程快照失败。");
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            bool found = NativeMethods.Process32First(hSnapshot, ref entry);
            while (found)
            {
                int pid = (int)entry.th32ProcessID;
                map[pid] = new ProcessSnapshotItem { Pid = pid, ParentPid = (int)entry.th32ParentProcessID, ProcessName = entry.szExeFile };
                found = NativeMethods.Process32Next(hSnapshot, ref entry);
            }
            int err = Marshal.GetLastWin32Error();
            if (err != 18) throw new Win32Exception(err, $"枚举进程失败 [Win32 {err}]。");
        }
        finally { NativeMethods.CloseHandle(hSnapshot); }

        map.TryAdd(0, new ProcessSnapshotItem { Pid = 0, ParentPid = 0, ProcessName = "System Idle Process" });
        map.TryAdd(4, new ProcessSnapshotItem { Pid = 4, ParentPid = 0, ProcessName = "System" });
        return map;
    }

    internal static unsafe List<PortConnection> FetchTcp4() => ReadTableNative<RawTcp4Row>(
        static (IntPtr buf, ref int size) => NativeMethods.GetExtendedTcpTable(buf, ref size, false, NativeMethods.AF_INET, TcpTableClass.OwnerPidAll),
        "Tcp4", static (RawTcp4Row* r) =>
        {
            var state = (MibTcpState)r->dwState;
            return new()
            {
                Protocol = "TCP", IpVersion = "IPv4", LocalAddress = FormatIpv4Address(r->dwLocalAddr),
                LocalPort = NativeMethods.ConvertPort(r->dwLocalPort), RemoteAddress = FormatIpv4Address(r->dwRemoteAddr),
                RemotePort = NativeMethods.ConvertPort(r->dwRemotePort), State = FormatTcpState(state), RawState = state,
                RawLocalAddr = r->dwLocalAddr, RawLocalPort = r->dwLocalPort, RawRemoteAddr = r->dwRemoteAddr,
                RawRemotePort = r->dwRemotePort, Pid = (int)r->dwOwningPid
            };
        });

    private static unsafe List<PortConnection> FetchTcp6() => ReadTableNative<RawTcp6Row>(
        static (IntPtr buf, ref int size) => NativeMethods.GetExtendedTcpTable(buf, ref size, false, NativeMethods.AF_INET6, TcpTableClass.OwnerPidAll),
        "Tcp6", static (RawTcp6Row* r) =>
        {
            var state = (MibTcpState)r->dwState;
            return new()
            {
                Protocol = "TCP", IpVersion = "IPv6",
                LocalAddress = FormatIpv6Address(new ReadOnlySpan<byte>(r->ucLocalAddr, 16), r->dwLocalScopeId),
                LocalPort = NativeMethods.ConvertPort(r->dwLocalPort),
                RemoteAddress = FormatIpv6Address(new ReadOnlySpan<byte>(r->ucRemoteAddr, 16), r->dwRemoteScopeId),
                RemotePort = NativeMethods.ConvertPort(r->dwRemotePort), State = FormatTcpState(state), RawState = state,
                RawLocalPort = r->dwLocalPort, RawRemotePort = r->dwRemotePort, Pid = (int)r->dwOwningPid
            };
        });

    private static unsafe List<PortConnection> FetchUdp4() => ReadTableNative<RawUdp4Row>(
        static (IntPtr buf, ref int size) => NativeMethods.GetExtendedUdpTable(buf, ref size, false, NativeMethods.AF_INET, UdpTableClass.OwnerPid),
        "Udp4", static (RawUdp4Row* r) => new()
        {
            Protocol = "UDP", IpVersion = "IPv4", LocalAddress = FormatIpv4Address(r->dwLocalAddr),
            LocalPort = NativeMethods.ConvertPort(r->dwLocalPort), RemoteAddress = "*", State = "UDP (无连接)", Pid = (int)r->dwOwningPid
        });

    private static unsafe List<PortConnection> FetchUdp6() => ReadTableNative<RawUdp6Row>(
        static (IntPtr buf, ref int size) => NativeMethods.GetExtendedUdpTable(buf, ref size, false, NativeMethods.AF_INET6, UdpTableClass.OwnerPid),
        "Udp6", static (RawUdp6Row* r) => new()
        {
            Protocol = "UDP", IpVersion = "IPv6",
            LocalAddress = FormatIpv6Address(new ReadOnlySpan<byte>(r->ucLocalAddr, 16), r->dwLocalScopeId),
            LocalPort = NativeMethods.ConvertPort(r->dwLocalPort), RemoteAddress = "*", State = "UDP (无连接)", Pid = (int)r->dwOwningPid
        });

    internal static string FormatIpv4Address(uint rawAddr)
    {
        if (rawAddr == 0u) return "0.0.0.0";
        if (rawAddr == 0x0100007Fu) return "127.0.0.1";
        Span<char> buf = stackalloc char[15];
        int pos = 0;
        WriteOctet(buf, ref pos, (byte)rawAddr); buf[pos++] = '.';
        WriteOctet(buf, ref pos, (byte)(rawAddr >> 8)); buf[pos++] = '.';
        WriteOctet(buf, ref pos, (byte)(rawAddr >> 16)); buf[pos++] = '.';
        WriteOctet(buf, ref pos, (byte)(rawAddr >> 24));
        return new string(buf[..pos]);
    }

    private static void WriteOctet(Span<char> dst, ref int pos, byte v)
    {
        if (v >= 100) { dst[pos++] = (char)('0' + v / 100); v %= 100; dst[pos++] = (char)('0' + v / 10); dst[pos++] = (char)('0' + v % 10); }
        else if (v >= 10) { dst[pos++] = (char)('0' + v / 10); dst[pos++] = (char)('0' + v % 10); }
        else dst[pos++] = (char)('0' + v);
    }

    internal static string FormatIpv6Address(byte[] address, uint scopeId) => FormatIpv6Address(address.AsSpan(), scopeId);

    internal static string FormatIpv6Address(ReadOnlySpan<byte> address, uint scopeId)
    {
        if (scopeId == 0 && address.Length == 16 && !address[..15].ContainsAnyExcept((byte)0))
        {
            if (address[15] == 0) return "::";
            if (address[15] == 1) return "::1";
        }
        return new IPAddress(address, scopeId).ToString();
    }

    [StructLayout(LayoutKind.Sequential)] private struct RawTcp4Row { public uint dwState, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort, dwOwningPid; }
    [StructLayout(LayoutKind.Sequential)] private unsafe struct RawTcp6Row { public fixed byte ucLocalAddr[16]; public uint dwLocalScopeId, dwLocalPort; public fixed byte ucRemoteAddr[16]; public uint dwRemoteScopeId, dwRemotePort, dwState, dwOwningPid; }
    [StructLayout(LayoutKind.Sequential)] private struct RawUdp4Row { public uint dwLocalAddr, dwLocalPort, dwOwningPid; }
    [StructLayout(LayoutKind.Sequential)] private unsafe struct RawUdp6Row { public fixed byte ucLocalAddr[16]; public uint dwLocalScopeId, dwLocalPort, dwOwningPid; }

    private static unsafe List<PortConnection> ReadTableNative<T>(TableReader read, string source, RowConverter<T> convert) where T : unmanaged
    {
        int size = 0;
        uint result = read(IntPtr.Zero, ref size);
        for (int attempt = 0; attempt < TableReadAttempts; attempt++)
        {
            if (result != NativeMethods.ERROR_INSUFFICIENT_BUFFER && result != NativeMethods.ERROR_SUCCESS)
                throw new Win32Exception((int)result, $"读取 {source} 网络表失败 [Win32 {result}]。");
            if (size < sizeof(int)) throw new InvalidOperationException($"{source} 网络表长度无效。");
            byte[] rented = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                fixed (byte* ptr = rented)
                {
                    int capacity = size;
                    result = read((IntPtr)ptr, ref size);
                    if (result == NativeMethods.ERROR_SUCCESS)
                    {
                        int count = *(int*)ptr;
                        if (count < 0 || count > (capacity - sizeof(int)) / sizeof(T))
                            throw new InvalidOperationException("系统网络表行数与缓冲区长度不一致。");
                        var rows = new List<PortConnection>(count);
                        T* cursor = (T*)(ptr + sizeof(int));
                        for (int i = 0; i < count; i++) rows.Add(convert(cursor + i));
                        return rows;
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }
        throw new Win32Exception((int)result, $"读取 {source} 网络表失败 [Win32 {result}]，请重新扫描。");
    }

    private static void FoldChars(ref ulong fp, string s, ulong prime)
    { for (int i = 0; i < s.Length; i++) { fp ^= s[i]; fp *= prime; } }

    private static string FormatTcpState(MibTcpState state) => state switch
    {
        MibTcpState.Listen => "LISTENING", MibTcpState.Established => "ESTABLISHED", MibTcpState.TimeWait => "TIME_WAIT",
        MibTcpState.CloseWait => "CLOSE_WAIT", MibTcpState.FinWait1 => "FIN_WAIT_1", MibTcpState.FinWait2 => "FIN_WAIT_2",
        MibTcpState.SynSent => "SYN_SENT", MibTcpState.SynReceived => "SYN_RCVD", MibTcpState.Closing => "CLOSING",
        MibTcpState.LastAck => "LAST_ACK", MibTcpState.Closed => "CLOSED", _ => state.ToString().ToUpperInvariant()
    };
}
