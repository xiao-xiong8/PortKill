using System.Runtime.Versioning;
using Microsoft.Win32;
using PortKiller.Diagnostics;

namespace PortKiller.Services;

public static class AutoStartHelper
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "PortKiller";

    public static bool IsAutoStartEnabled() => OperatingSystem.IsWindows() && IsAutoStartEnabled(Registry.CurrentUser, RunRegistryKey, Environment.ProcessPath);
    public static bool SetAutoStart(bool enable) => OperatingSystem.IsWindows() && SetAutoStart(enable, Registry.CurrentUser, RunRegistryKey, Environment.ProcessPath);

    [SupportedOSPlatform("windows")]
    internal static bool IsAutoStartEnabled(RegistryKey root, string registryPath, string? executable)
    {
        try
        {
            if (BuildCommand(executable) is not { } command) return false;
            using var key = root.OpenSubKey(registryPath, false);
            return key?.GetValue(AppName) is string value && string.Equals(value, command, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) { DiagnosticLog.Write("AutoStartRead", ex); return false; }
    }

    [SupportedOSPlatform("windows")]
    internal static bool SetAutoStart(bool enable, RegistryKey root, string registryPath, string? executable)
    {
        try
        {
            if (BuildCommand(executable) is not { } command) return false;
            if (enable)
            {
                using var key = root.CreateSubKey(registryPath, true);
                if (key == null) return false;
                key.SetValue(AppName, command, RegistryValueKind.String);
                return IsAutoStartEnabled(root, registryPath, executable);
            }
            using var open = root.OpenSubKey(registryPath, true);
            open?.DeleteValue(AppName, false);
            return open?.GetValue(AppName) == null;
        }
        catch (Exception ex) { DiagnosticLog.Write("AutoStartWrite", ex); return false; }
    }

    private static string? BuildCommand(string? executable)
        => !string.IsNullOrWhiteSpace(executable) && File.Exists(executable)
            && string.Equals(Path.GetFileName(executable), "PortKiller.exe", StringComparison.OrdinalIgnoreCase) ? $"\"{executable}\"" : null;
}
