using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Models;
using PortKiller.Native;
using PortKiller.Services;
using PortKiller.Views;

namespace PortKiller.Regression;

internal static class DesktopSoakChecks
{
    internal static async Task RunAsync(int seconds, string output, bool commonScenario, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var log = new StreamWriter(output, append: false) { AutoFlush = true };
        var startup = Stopwatch.StartNew();
        using var runtime = DesktopTestRuntime.Create();
        var vm = runtime.ViewModel;
        if (!commonScenario)
            vm.RestoreWatch(new AppSettings { FavoritePorts = [PortFavorite.Create(8000, "TCP", null, "Mock")!], WatchNotificationsPaused = true });
        var rows = Enumerable.Range(0, 1000).Select(index => new PortConnection
        {
            LocalPort = 8000 + index, LocalAddress = "127.0.0.1", IpVersion = "IPv4", Protocol = "TCP",
            ProcessName = "mock.exe", Pid = 0, RawState = MibTcpState.Listen, State = "LISTENING"
        }).ToArray();
        var window = new MainWindow { DataContext = runtime.Shell, ShowActivated = false, Width = 1360, Height = 840 };
        var size = new Size(1360, 840);
        var root = (Control)window.Content!;
        root.Width = size.Width;
        root.Height = size.Height;
        void Render()
        {
            Program.Assert(!window.IsVisible, "长跑窗口意外可见。");
            root.Measure(size);
            root.Arrange(new Rect(default, size));
            using var bitmap = new RenderTargetBitmap(new PixelSize(1360, 840), new Vector(96, 96));
            bitmap.Render(root);
        }

        try
        {
            runtime.Workspace.AcceptScan(new() { Items = rows, Fingerprint = 1 }, true);
            Render();
            log.WriteLine(FormattableString.Invariant($"firstFrameMs={startup.Elapsed.TotalMilliseconds:F2}; rows={rows.Length}; seconds={seconds}"));
            var clock = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var cpuStart = process.TotalProcessorTime;
            var refresh = new List<double>();
            var filter = new List<double>();
            var sort = new List<double>();
            var navigation = new List<double>();
            var dispatch = new List<double>();
            for (int i = 0; clock.Elapsed.TotalSeconds < seconds; i++)
            {
                token.ThrowIfCancellationRequested();
                long start = Stopwatch.GetTimestamp();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, token);
                dispatch.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);

                var snapshot = new ScanResult { Fingerprint = (ulong)i + 2, Items = i % 2 == 0 ? rows : rows[1..] };
                start = Stopwatch.GetTimestamp();
                runtime.Workspace.AcceptScan(snapshot, false);
                refresh.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                start = Stopwatch.GetTimestamp();
                if (commonScenario)
                {
                    vm.SelectedState = "ESTABLISHED";
                    vm.SelectedState = "全部状态";
                }
                else
                {
                    vm.FavoritesOnly = true;
                    vm.FavoritesOnly = false;
                }
                filter.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                start = Stopwatch.GetTimestamp();
                vm.ToggleSort(0);
                sort.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (i % 5 == 0)
                {
                    vm.ClearFocus();
                    if (vm.FilteredItems.Count > 0) vm.FocusRow(vm.FilteredItems[0]);
                    vm.ClearFocus();
                    runtime.Desktop.ToggleWatchFromTrayCommand.Execute(null);
                    runtime.Desktop.ToggleWatchFromTrayCommand.Execute(null);
                    start = Stopwatch.GetTimestamp();
                    runtime.Shell.Select("settings");
                    Render();
                    runtime.Shell.Select("ports");
                    Render();
                    navigation.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds / 2);
                }
                if (i % 15 == 0)
                {
                    process.Refresh();
                    log.WriteLine(FormattableString.Invariant($"seconds={clock.Elapsed.TotalSeconds:F1}; samples={i + 1}; privateB={process.PrivateMemorySize64}; workingB={process.WorkingSet64}; gcB={GC.GetTotalMemory(false)}; gen2={GC.CollectionCount(2)}; handles={process.HandleCount}; threads={process.Threads.Count}; cpuMs={(process.TotalProcessorTime - cpuStart).TotalMilliseconds:F1}"));
                }
                var sleep = TimeSpan.FromSeconds(i + 1) - clock.Elapsed;
                if (sleep > TimeSpan.Zero) await Task.Delay(sleep, token);
            }
            log.WriteLine(FormattableString.Invariant($"complete={clock.Elapsed.TotalSeconds:F1}; samples={refresh.Count}; refreshP95Ms={P95(refresh):F3}; filterP95Ms={P95(filter):F3}; sortP95Ms={P95(sort):F3}; switchAndRenderP95Ms={P95(navigation):F3}; dispatcherP95Ms={P95(dispatch):F3}"));
        }
        finally
        {
            window.Close();
            await runtime.StopAsync();
        }
    }

    private static double P95(List<double> values)
        => ApplicationNameProbe.Percentile(values.Skip(values.Count > 20 ? 5 : 0).ToList(), .95);
}
