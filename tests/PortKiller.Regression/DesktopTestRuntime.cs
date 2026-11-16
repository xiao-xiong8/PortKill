using PortKiller.Bootstrap;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Desktop.Application.Updates;
using PortKiller.Modules.Ports;
using PortKiller.Presentation;
using PortKiller.Services;
using PortKiller.Updates;

namespace PortKiller.Regression;

/// <summary>使用正式装配和系统查询，隔离配置、自启动、更新目录及远程更新。</summary>
internal static class DesktopTestRuntime
{
    private static readonly List<DesktopRuntime> Runtimes = [];
    private static string? _directory;

    internal static DesktopRuntime Create(PortToolServices? services = null,
        SettingsCoordinator? settings = null, IDesktopAppearance? appearance = null)
    {
        bool autoStart = true;
        settings ??= new SettingsCoordinator(new MemoryStore(), new AutoStartPreference(() => autoStart, value => { autoStart = value; return true; }));
        var runtime = ApplicationComposition.CreateDesktopRuntime(services, settings, appearance, Paths());
        Runtimes.Add(runtime);
        return runtime;
    }

    internal static DesktopRuntime Create(HttpSysDiagnosticService diagnostics, NetworkScannerService? scanner = null)
        => Create(ApplicationComposition.CreatePortServices(diagnostics, scanner));

    internal static DesktopRuntime For(PortKiller.Features.Ports.PortsViewModel page)
        => Runtimes.Single(runtime => ReferenceEquals(runtime.ViewModel, page));

    private static DesktopUpdatePaths Paths()
    {
        if (_directory == null)
        {
            _directory = Path.Combine(Path.GetTempPath(), "PortKiller.Regression-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            var options = UpdateOptions.Load(AppContext.BaseDirectory);
            options.Enabled = false;
            options.RealtimeEnabled = false;
            options.ClientReportUrl = "";
            File.WriteAllBytes(Path.Combine(_directory, "update-settings.json"),
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(options, UpdateJsonContext.Default.UpdateOptions));
        }
        return new(_directory, Path.Combine(_directory, "cache"));
    }

    internal static async Task StopAllAsync()
    {
        foreach (var runtime in Runtimes) await runtime.StopAsync();
        Runtimes.Clear();
    }

    internal static void Cleanup()
    {
        if (_directory == null) return;
        string full = Path.GetFullPath(_directory);
        string root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Program.Assert(full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(full).StartsWith("PortKiller.Regression-", StringComparison.Ordinal), "测试清理路径越界。");
        if (Directory.Exists(full)) Directory.Delete(full, true);
        _directory = null;
    }

    private sealed class MemoryStore : IDesktopSettingsStore
    {
        private AppSettings _settings = new() { AutoCheckForUpdates = false };
        public AppSettings Load() => _settings.Copy();
        public bool Save(AppSettings settings) { _settings = settings.Copy(); return true; }
    }
}
