using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PortKiller.Models;

namespace PortKiller.Services;

internal sealed record ProcessResources(double? CpuPercent, long? WorkingSet, long? PrivateBytes, string Account, string Services, string Status)
{
    internal string Summary => $"CPU {(CpuPercent is { } cpu ? $"{cpu:F1}%" : "未知")} · 工作集 {Memory(WorkingSet)} · 私有内存 {Memory(PrivateBytes)}";
    private static string Memory(long? bytes) => bytes is { } value ? $"{value / 1048576.0:F1} MiB" : "未知";
    internal static ProcessResources Unavailable(string status) => new(null, null, null, "未知", "未知", status);
}

internal static class WindowsProcessResources
{
    internal static async Task<ProcessResources> ReadAsync(ProcessIdentity identity, ProcessDetailService details, CancellationToken token)
    {
        if (!identity.IsVerified || details.GetStartTime(identity.Pid)?.ToFileTimeUtc() != identity.CreationTime)
            return ProcessResources.Unavailable("无法核验进程实例");

        // CPU 采样与原生 Win32 账号/服务查询并行执行（零 PowerShell 子进程）。
        var cpuTask = SampleAsync(identity.Pid, token);
        var nativeTask = Task.Run(() => ReadNativeAssociation(identity.Pid), token);
        await Task.WhenAll(cpuTask, nativeTask).ConfigureAwait(false);
        var cpu = await cpuTask;
        var (ownerOk, domain, user, svcOk, services) = await nativeTask;

        token.ThrowIfCancellationRequested();
        if (details.GetStartTime(identity.Pid)?.ToFileTimeUtc() != identity.CreationTime)
            return ProcessResources.Unavailable("进程已退出或实例已变化");

        string account = ownerOk && !string.IsNullOrEmpty(user)
            ? (string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}")
            : "未知";
        string serviceText = !svcOk ? "未知"
            : services.Count == 0 ? "未发现关联服务" : string.Join("、", services);
        string status = !ownerOk && !svcOk ? "用户或服务读取失败（权限不足）"
            : cpu.Percent == null || !ownerOk ? "部分数据无权限或不可用"
            : "CPU 按本机逻辑处理器数归一化";
        return new(cpu.Percent, cpu.WorkingSet, cpu.PrivateBytes, account, serviceText, status);
    }

    private static (bool OwnerOk, string? Domain, string? User, bool SvcOk, List<string> Services) ReadNativeAssociation(int pid)
    {
        bool ownerOk = WindowsNativeInspection.TryReadProcessOwner(pid, out string? domain, out string? user);
        var (svcOk, records, _) = WindowsNativeInspection.ReadServicesByPids(new HashSet<int> { pid }, includeDependencies: false);
        var names = new List<string>(records.Count);
        foreach (var svc in records)
            if (!string.IsNullOrWhiteSpace(svc.Name)) names.Add(svc.Name);
        return (ownerOk, domain, user, svcOk, names);
    }

    private static async Task<(double? Percent, long? WorkingSet, long? PrivateBytes)> SampleAsync(int pid, CancellationToken token)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var start = Stopwatch.GetTimestamp();
            var initial = process.TotalProcessorTime;
            await Task.Delay(120, token).ConfigureAwait(false);
            process.Refresh();
            double percent = CpuPercent(process.TotalProcessorTime - initial, Stopwatch.GetElapsedTime(start), Environment.ProcessorCount);
            return (percent, process.WorkingSet64, process.PrivateMemorySize64);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException)
        { return (null, null, null); }
    }

    internal static double CpuPercent(TimeSpan used, TimeSpan elapsed, int logicalProcessors)
        => Math.Clamp(used.TotalSeconds / (elapsed.TotalSeconds * logicalProcessors) * 100, 0, 100);

    internal static ProcessResources BuildResult(double? cpu, long? working, long? privateBytes, DiagnosticCommandResult association)
    {
        if (!association.Success)
            return new(cpu, working, privateBytes, "未知", "未知", "用户或服务读取失败");
        try
        {
            using var document = JsonDocument.Parse(association.Output);
            var root = document.RootElement;
            string? user = root.GetProperty("User").GetString();
            string? domain = root.GetProperty("Domain").GetString();
            var services = root.GetProperty("Services").EnumerateArray()
                .Select(value => value.GetString()).Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
            return new(cpu, working, privateBytes, user == null ? "未知" : string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}",
                services.Length == 0 ? "未发现关联服务" : string.Join("、", services),
                cpu == null || user == null ? "部分数据无权限或不可用" : "CPU 按本机逻辑处理器数归一化");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        { return new(cpu, working, privateBytes, "未知", "未知", "用户或服务响应格式无效"); }
    }
}
