using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PortKiller.Updates;

public sealed record UpdateCompletionNotice(string Message, bool IsError, string OperationId, string? Outcome = null);

/// <summary>安装进程放开锁后读取回执；已读标记落在用户缓存目录，兼容只读安装目录。</summary>
public static class UpdateMaintenance
{
    public static async Task<UpdateCompletionNotice?> RunAsync(string install, string cache, string currentVersion,
        CancellationToken token, bool waitForInstaller = false)
    {
        string root = Path.Combine(Path.GetFullPath(install), ".portkiller-update");
        if (!Directory.Exists(root)) return null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        int cleanupRetries = 0;
        do
        {
            token.ThrowIfCancellationRequested();
            var attempt = await Task.Run(() => TryRead(root, cache, currentVersion), token).ConfigureAwait(false);
            if (!attempt.Busy)
            {
                if (!attempt.PendingCleanup || cleanupRetries == 3) return attempt.Notice;
                await Task.Delay(100 << cleanupRetries++, token).ConfigureAwait(false);
                continue;
            }
            if (!waitForInstaller) return null;
            await Task.Delay(100, token).ConfigureAwait(false);
        } while (DateTimeOffset.UtcNow < deadline);
        return null;
    }

    public static bool MarkConsumed(string install, string cache, UpdateCompletionNotice notice, string currentVersion)
    {
        string root = Path.Combine(Path.GetFullPath(install), ".portkiller-update");
        if (string.IsNullOrWhiteSpace(notice.OperationId) || notice.OperationId.Length > 256) return false;
        try
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
            if (!TryAcquireReadLease(root, out var lease)) return false;
            using (lease)
            {
                if (File.Exists(Path.Combine(root, "transaction.json"))) return false;
                string? currentOp = UpdateResult.Read(root, currentVersion)?.OperationId ?? LegacyUpdateResult.Read(root, currentVersion)?.OperationId;
                if (!string.Equals(currentOp, notice.OperationId, StringComparison.Ordinal)) return false;

                Directory.CreateDirectory(cache);
                string consumed = ConsumedPath(root, cache);
                string temp = consumed + ".tmp-" + Guid.NewGuid().ToString("N");
                using (var s = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var w = new StreamWriter(s, Encoding.UTF8)) w.Write(notice.OperationId);
                File.Move(temp, consumed, true);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException)
        { UpdateLog.Write("UpdateMaintenanceAcknowledge", ex); return false; }
    }

    private static (bool Busy, bool PendingCleanup, UpdateCompletionNotice? Notice) TryRead(string root, string cache, string currentVersion)
    {
        try
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return (false, false, null);
            if (!TryAcquireReadLease(root, out var lease)) return (true, false, null);
            using (lease)
            {
                if (File.Exists(Path.Combine(root, "transaction.json"))) return (true, false, null);
                var result = UpdateResult.Read(root, currentVersion);
                var legacy = result == null ? LegacyUpdateResult.Read(root, currentVersion) : null;
                bool pending = false;
                UpdateCleanup.BestEffort(() => pending = UpdateCleanup.Installation(Path.GetDirectoryName(root)!, cache, result, currentVersion, legacy));
                string? message = legacy != null ? legacy.Message : result?.Message;
                string? op = legacy != null ? legacy.OperationId : result?.OperationId;
                bool error = legacy != null ? legacy.IsError : result != null && result.Outcome != "installed";
                if (string.IsNullOrWhiteSpace(message) || op == null) return (false, pending, null);
                Directory.CreateDirectory(cache);
                string consumed = ConsumedPath(root, cache);
                if (File.Exists(consumed) && File.ReadAllText(consumed) == op) return (false, pending, null);
                string outcome = result?.Outcome == "installed" || legacy is { IsError: false } ? "installed"
                    : result?.Outcome == "rolled_back" || legacy is { Completed: true, IsError: true } ? "rolled_back" : "failed";
                return (false, pending, new(message, error, op, outcome));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException)
        { UpdateLog.Write("UpdateMaintenance", ex); return (false, false, null); }
    }

    private static bool TryAcquireReadLease(string root, out FileStream? lease)
    {
        lease = null;
        string lockPath = Path.Combine(root, "lock");
        if (!File.Exists(lockPath)) return true;
        try { lease = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None); return true; }
        catch (IOException) { return false; }
    }

    private static string ConsumedPath(string root, string cache)
        => Path.Combine(cache, "result-read-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root))) + ".txt");
}
