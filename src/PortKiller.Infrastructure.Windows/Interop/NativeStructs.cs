using System.Runtime.InteropServices;

namespace PortKiller.Native;

public enum TcpTableClass
{
    BasicListener, BasicConnections, BasicAll,
    OwnerPidListener, OwnerPidConnections, OwnerPidAll,
    OwnerModuleListener, OwnerModuleConnections, OwnerModuleAll
}

public enum UdpTableClass { Basic, OwnerPid, OwnerModule }

[Flags]
public enum SnapshotFlags : uint
{
    HeapList = 0x1, Process = 0x2, Thread = 0x4, Module = 0x8, Module32 = 0x10,
    All = HeapList | Process | Thread | Module, Inherit = 0x80000000, NoHeaps = 0x40000000
}

[StructLayout(LayoutKind.Sequential)]
public struct MIB_TCPROW { public uint dwState, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort; }

[StructLayout(LayoutKind.Sequential)]
public struct LUID { public uint LowPart; public int HighPart; }

[StructLayout(LayoutKind.Sequential)]
public struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

[StructLayout(LayoutKind.Sequential)]
public struct FILETIME { public uint DateTimeLow, DateTimeHigh; }

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
public struct PROCESSENTRY32
{
    public uint dwSize, cntUsage, th32ProcessID;
    public IntPtr th32DefaultHeapID;
    public uint th32ModuleID, cntThreads, th32ParentProcessID;
    public int pcPriClassBase;
    public uint dwFlags;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
    public string szExeFile;
}
