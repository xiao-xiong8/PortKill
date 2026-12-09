using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;

namespace PortKiller.Services;

/// <summary>按需启用的临时内存采样：后台写 CSV，不强制 GC，不持有历史对象引用。</summary>
internal sealed class MemoryDiagnosticSession
{
    internal const string Argument = "--memory-log";
    internal static bool IsRequested => Environment.GetCommandLineArgs().Contains(Argument, StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private int _manualStop;
    internal string LogPath { get; }
    internal Task Completion { get; }

    private MemoryDiagnosticSession(Func<MemoryDiagnosticState> capture, string path, TimeSpan duration, TimeSpan interval)
    {
        LogPath = path;
        _stop.CancelAfter(duration);
        Completion = Task.Run(() => RunAsync(capture, duration, interval));
    }

    internal static MemoryDiagnosticSession Start(Func<MemoryDiagnosticState> capture, string? path = null, TimeSpan? duration = null, TimeSpan? interval = null)
    {
        var d = duration ?? TimeSpan.FromHours(2);
        var iv = interval ?? TimeSpan.FromSeconds(5);
        if (d <= TimeSpan.Zero || d > TimeSpan.FromHours(2) || iv <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        path ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PortKiller", "Diagnostics", $"memory-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Environment.ProcessId}.csv");
        return new(capture, Path.GetFullPath(path), d, iv);
    }

    internal void Stop() { Interlocked.Exchange(ref _manualStop, 1); try { _stop.Cancel(); } catch (ObjectDisposedException) { } }

    private async Task RunAsync(Func<MemoryDiagnosticState> capture, TimeSpan duration, TimeSpan interval)
    {
        string reason = "duration-limit";
        int samples = 0;
        bool ownsLog = false;
        var clock = Stopwatch.StartNew();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            using var writer = new StreamWriter(new FileStream(LogPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            ownsLog = true;
            await File.WriteAllTextAsync(LogPath + ".metadata.txt",
                $"Started={DateTimeOffset.Now:o}\nPid={Environment.ProcessId}\nExecutable={Environment.ProcessPath}\nApplicationDirectory={AppContext.BaseDirectory}\n"
                + $"Runtime={RuntimeInformation.FrameworkDescription}\nDynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}\nServerGC={GCSettings.IsServerGC}\n"
                + $"AssemblyVersion={typeof(MemoryDiagnosticSession).Assembly.GetName().Version}\nAssemblyBuildId={typeof(MemoryDiagnosticSession).Module.ModuleVersionId}\n"
                + $"IntervalSeconds={interval.TotalSeconds.ToString(CultureInfo.InvariantCulture)}\n"
                + "No forced GC; ManagedBytes is an estimate. Heap/commit/fragmentation describe the last GC.\n"
                + "WorkingSetBytes includes shared pages; use external PrivateWorkingSetBytes for the Task Manager comparison.\n"
                + "Allocation totals include the small overhead of this logger. Stops at 2h / 1441 samples / 4MiB.\n", Encoding.UTF8);
            await writer.WriteLineAsync("Timestamp,ElapsedSeconds,Pid,WorkingSetBytes,PrivateBytes,ManagedBytes,LastGcHeapBytes,GcCommittedBytes,LastGcFragmentedBytes,TotalAllocatedBytes,AllocatedDeltaBytes,Gen0,Gen1,Gen2,Handles,Threads,GdiObjects,UserObjects,CpuSeconds,UiCaptureDelayMs,SnapshotRows,FilteredRows,DetailNodes,DetailPorts,HudRows,KernelRows,AutoRefresh,Scanning,ScanError,ListHolds,MergePending,CurrentView,HudVisible,WindowVisible,Minimized,RetainedContainers,CompletedScans,LastScanMs,PublishedScans,ChangedPublishes,Merges,InspectorQueries,InspectorPending");
            long prevAlloc = GC.GetTotalAllocatedBytes(false);
            using var process = Process.GetCurrentProcess();
            while (clock.Elapsed <= duration && samples < 1441)
            {
                _stop.Token.ThrowIfCancellationRequested();
                long requested = Stopwatch.GetTimestamp();
                var s = await Dispatcher.UIThread.InvokeAsync(capture, DispatcherPriority.Background, _stop.Token);
                double uiDelay = Stopwatch.GetElapsedTime(requested).TotalMilliseconds;
                process.Refresh();
                var gc = GC.GetGCMemoryInfo();
                long alloc = GC.GetTotalAllocatedBytes(false);
                object[] values =
                [
                    DateTimeOffset.Now.ToString("o"), clock.Elapsed.TotalSeconds, Environment.ProcessId, process.WorkingSet64,
                    process.PrivateMemorySize64, GC.GetTotalMemory(false), gc.HeapSizeBytes, gc.TotalCommittedBytes, gc.FragmentedBytes,
                    alloc, alloc - prevAlloc, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), process.HandleCount,
                    process.Threads.Count, GetGuiResources(process.Handle, 0), GetGuiResources(process.Handle, 1), process.TotalProcessorTime.TotalSeconds,
                    uiDelay, s.SnapshotRows, s.FilteredRows, s.DetailNodes, s.DetailPorts, s.HudRows, s.KernelRows, s.AutoRefresh, s.Scanning,
                    s.ScanError, s.ListHolds, s.MergePending, s.CurrentView, s.HudVisible, s.WindowVisible, s.Minimized, s.RetainedContainers,
                    s.CompletedScans, s.LastScanMs, s.PublishedScans, s.ChangedPublishes, s.Merges, s.InspectorQueries, s.InspectorPending
                ];
                await writer.WriteLineAsync(string.Join(",", values.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture))));
                prevAlloc = alloc;
                if (++samples >= 1441) break;
                if (writer.BaseStream.Position >= 4 * 1024 * 1024) { reason = "size-limit"; break; }
                await Task.Delay(interval, _stop.Token);
            }
            if (samples >= 1441) reason = "sample-limit";
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { reason = Volatile.Read(ref _manualStop) != 0 ? "stopped" : "duration-limit"; }
        catch (Exception ex) { reason = "error:" + ex.GetType().Name; App.WriteLog("MemoryDiagnostics", ex); }
        finally
        {
            try { if (ownsLog) await File.AppendAllTextAsync(LogPath + ".metadata.txt", $"Ended={DateTimeOffset.Now:o}\nSamples={samples}\nReason={reason}\n"); } catch { }
            _stop.Dispose();
        }
    }

    [DllImport("user32.dll")] private static extern int GetGuiResources(IntPtr process, int flags);
}

internal readonly record struct MemoryDiagnosticState(
    int SnapshotRows, int FilteredRows, int DetailNodes, int DetailPorts, int HudRows, int KernelRows,
    bool AutoRefresh, bool Scanning, bool ScanError, int ListHolds, bool MergePending, int CurrentView,
    bool HudVisible, bool WindowVisible, bool Minimized, int RetainedContainers, long CompletedScans,
    double LastScanMs, long PublishedScans, long ChangedPublishes, long Merges, long InspectorQueries, long InspectorPending);
