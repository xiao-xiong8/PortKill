using PortKiller.Models;
using PortKiller.Native;

namespace PortKiller.Services;

/// <summary>详情面板数据装配服务：进程启动时间、父进程、子进程树与监听端口（复用外部 Toolhelp32 快照）。</summary>
public class ProcessDetailService
{
    public DateTime? GetStartTime(int pid)
    {
        if (pid <= 4) return null;
        IntPtr hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero) return null;
        try
        {
            if (NativeMethods.GetProcessTimes(hProcess, out FILETIME creation, out _, out _, out _))
            {
                long ft = ((long)creation.DateTimeHigh << 32) | creation.DateTimeLow;
                if (ft > 0) return DateTime.FromFileTimeUtc(ft);
            }
            return null;
        }
        catch { return null; }
        finally { NativeMethods.CloseHandle(hProcess); }
    }

    public (int Pid, string Name) GetParent(int pid, Dictionary<int, ProcessSnapshotItem> snapshot)
    {
        if (!snapshot.TryGetValue(pid, out var self)) return (0, "—");
        return snapshot.TryGetValue(self.ParentPid, out var parent)
            ? (self.ParentPid, parent.ProcessName)
            : (self.ParentPid, self.ParentPid == 0 ? "System Idle Process" : "System");
    }

    public List<ProcessTreeNode> BuildProcessTree(int rootPid, string rootName, Dictionary<int, ProcessSnapshotItem> snapshot)
    {
        var result = new List<ProcessTreeNode> { new() { Name = rootName, Pid = rootPid, Depth = 0, IsRoot = true } };
        try
        {
            var map = new Dictionary<int, List<(int Pid, string Name)>>();
            foreach (var (childPid, item) in snapshot)
            {
                if (!map.TryGetValue(item.ParentPid, out var list)) map[item.ParentPid] = list = [];
                list.Add((childPid, item.ProcessName));
            }
            void Walk(int pid, int depth)
            {
                if (depth >= 3 || !map.TryGetValue(pid, out var children)) return;
                foreach (var (childPid, name) in children)
                {
                    if (childPid == pid) continue;
                    result.Add(new() { Name = name, Pid = childPid, Depth = depth + 1 });
                    Walk(childPid, depth + 1);
                    if (result.Count > 24) return;
                }
            }
            Walk(rootPid, 0);
        }
        catch { }
        return result;
    }

    public List<PortChipItem> GetListeningPorts(int pid, IReadOnlyList<PortConnection> allItems)
    {
        Span<(int Port, bool Listening)> ports = stackalloc (int, bool)[8];
        int count = 0;
        for (int i = 0; i < allItems.Count; i++)
        {
            var item = allItems[i];
            if (item.Pid != pid) continue;
            bool listening = item.IsListening;
            if (!listening && !item.IsEstablished) continue;
            if (count == ports.Length && item.LocalPort > ports[count - 1].Port) continue;

            int pos = 0;
            while (pos < count && ports[pos].Port < item.LocalPort) pos++;
            if (pos < count && ports[pos].Port == item.LocalPort) { if (listening) ports[pos].Listening = true; continue; }

            if (count < ports.Length) count++;
            ports[pos..(count - 1)].CopyTo(ports[(pos + 1)..count]);
            ports[pos] = (item.LocalPort, listening);
        }
        var result = new List<PortChipItem>(count);
        foreach (var (port, listening) in ports[..count])
            result.Add(new() { Port = port.ToString(), StateText = listening ? "监听中" : "已连接", IsListening = listening });
        return result;
    }

    public static string FormatStartTime(DateTime? start)
    {
        if (start is null) return "不可用（内核进程或权限不足）";
        var local = start.Value.ToLocalTime();
        var today = DateTime.Today;
        string day = local.Date == today ? "今天" : local.Date == today.AddDays(-1) ? "昨天" : local.ToString("yyyy-MM-dd");
        var span = DateTime.Now - local;
        string run = span.TotalDays >= 1 ? $"{(int)span.TotalDays} 天 {span.Hours} 小时"
            : span.TotalHours >= 1 ? $"{(int)span.TotalHours} 小时 {span.Minutes:D2} 分" : $"{(int)span.TotalMinutes} 分钟";
        return $"{day} {local:HH:mm} · 已运行 {run}";
    }
}
