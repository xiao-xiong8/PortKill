using System.Security.Cryptography;
using System.Text.Json;

namespace PortKiller.Updates;

internal static class UpdateCleanup
{
    internal static bool IsOrdinaryDirectory(string path) => Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    internal static bool IsDigest(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static bool IsWorker(string name) =>
        (name.StartsWith("worker-", StringComparison.Ordinal) && Guid.TryParseExact(name[7..], "N", out _))
        || (name.StartsWith("recovery-", StringComparison.Ordinal) && Guid.TryParseExact(name[9..], "N", out _));

    internal static bool Installation(string install, string cache, UpdateResult? result, string? currentVersion = null, LegacyUpdateResult? legacy = null)
    {
        string root = Path.Combine(Path.GetFullPath(install), ".portkiller-update");
        if (!IsOrdinaryDirectory(root) || File.Exists(Path.Combine(root, "transaction.json"))) return false;
        bool pending = false;
        foreach (string path in Directory.EnumerateDirectories(root))
        {
            string name = Path.GetFileName(path);
            if (!IsWorker(name) || !IsOrdinaryDirectory(path)) continue;
            var manifest = currentVersion == null ? null : WorkerManifest(install, path);
            var installed = manifest != null && UpdateManifest.ParseVersion(manifest.Version) <= UpdateManifest.ParseVersion(currentVersion!) ? manifest : null;
            if (installed != null && !DeletePackage(cache, installed.Sha256)) { pending = true; continue; }
            if (name == result?.WorkerName || name == result?.RecoveryWorkerName || installed != null
                || (legacy is { Completed: true } && Directory.GetCreationTimeUtc(path) <= legacy.CompletedUtc && (manifest == null || installed != null || legacy.IsError))
                || (manifest == null && Directory.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-7)))
            {
                BestEffort(() => DeleteWorker(path));
                pending |= Directory.Exists(path);
            }
        }
        if (result != null || legacy is { Completed: true })
        {
            string backup = Path.Combine(root, "backup");
            BestEffort(() => DeleteTree(backup));
            pending |= Directory.Exists(backup);
            foreach (string file in UpdateInstaller.Files)
                foreach (string suffix in new[] { ".update-new", ".update-restore" })
                {
                    string target = Path.Combine(install, file + suffix);
                    DeleteFile(target);
                    pending |= File.Exists(target);
                }
            if (result != null) DeleteFile(Path.Combine(root, "healthy-" + result.OperationId));
            if (result?.Outcome == "installed") pending |= !DeletePackage(cache, result.PackageSha256);
        }
        return pending;
    }

    private static UpdateManifest? WorkerManifest(string install, string worker)
    {
        string path = Path.Combine(worker, "manifest.json");
        try
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > 65536) return null;
            return UpdateManifest.Verify(File.ReadAllBytes(path), UpdateOptions.Load(install), ignoreExpiry: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException or CryptographicException)
        { UpdateLog.Write("UpdateCleanupManifest", ex); return null; }
    }

    private static bool DeletePackage(string cache, string digest)
    {
        if (!IsDigest(digest) || !IsOrdinaryDirectory(cache)) return true;
        string pkg = Path.Combine(cache, digest.ToLowerInvariant() + ".zip");
        DeleteFile(pkg); DeleteFile(pkg + ".manifest"); DeleteFile(pkg + ".partial");
        return !File.Exists(pkg) && !File.Exists(pkg + ".manifest") && !File.Exists(pkg + ".partial");
    }

    private static void DeleteWorker(string path)
    {
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.Name == "manifest.json") continue;
            if ((entry.Attributes & FileAttributes.Directory) != 0) DeleteTree(entry.FullName);
            else DeleteFile(entry.FullName);
        }
        if (Directory.EnumerateFileSystemEntries(path).All(e => Path.GetFileName(e) == "manifest.json"))
            DeleteFile(Path.Combine(path, "manifest.json"));
        if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    internal static void Cache(string cache, string? protectedPackage)
    {
        if (!IsOrdinaryDirectory(cache)) return;
        var cutoff = DateTime.UtcNow.AddDays(-7);
        var packages = new DirectoryInfo(cache).EnumerateFiles("*.zip")
            .Where(f => IsDigest(Path.GetFileNameWithoutExtension(f.Name)) && !f.FullName.Equals(protectedPackage, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
        for (int i = 0; i < packages.Length; i++)
            if (i > 0 || packages[i].LastWriteTimeUtc < cutoff)
            {
                DeleteFile(packages[i].FullName);
                if (!File.Exists(packages[i].FullName)) DeleteFile(packages[i].FullName + ".manifest");
            }
        foreach (var f in new DirectoryInfo(cache).EnumerateFiles("*.zip.partial"))
            if (IsDigest(Path.GetFileNameWithoutExtension(f.FullName[..^8])) && f.LastWriteTimeUtc < cutoff && !f.FullName[..^8].Equals(protectedPackage, StringComparison.OrdinalIgnoreCase))
                DeleteFile(f.FullName);
        foreach (var f in new DirectoryInfo(cache).EnumerateFiles("*.zip.manifest"))
            if (IsDigest(Path.GetFileNameWithoutExtension(f.Name[..^9])) && f.LastWriteTimeUtc < cutoff && !File.Exists(f.FullName[..^9]) && !f.FullName[..^9].Equals(protectedPackage, StringComparison.OrdinalIgnoreCase))
                DeleteFile(f.FullName);
    }

    internal static void DeleteTree(string path)
    {
        if (!IsOrdinaryDirectory(path)) return;
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if ((entry.Attributes & FileAttributes.Directory) != 0) DeleteTree(entry.FullName);
            else DeleteFile(entry.FullName);
        }
        if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    internal static void DeleteFile(string path) => BestEffort(() =>
    { if (File.Exists(path) && (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0) File.Delete(path); });

    internal static void BestEffort(Action action)
    { try { action(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { UpdateLog.Write("UpdateCleanup", ex); } }
}
