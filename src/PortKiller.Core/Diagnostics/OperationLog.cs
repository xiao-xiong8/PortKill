using System.Text;

namespace PortKiller.Services;

/// <summary>操作审计日志：终止/释放动作留痕至 %LocalAppData%\PortKiller\operations.log，超过 1MB 自动修剪。</summary>
public static class OperationLog
{
    private const long MaxLogBytes = 1_048_576;
    private const int KeepTailBytes = 262_144;
    private static readonly object Gate = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PortKiller", "operations.log");

    public static string LogPathForDisplay => LogPath;

    public static void Record(string action, string detail)
    {
        try
        {
            lock (Gate)
            {
                if (Path.GetDirectoryName(LogPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
                TrimIfNeeded(LogPath);
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{action}] {detail}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch { }
    }

    public static void TrimIfNeeded(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= MaxLogBytes) return;
            byte[] tail = new byte[KeepTailBytes];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fs.Seek(-KeepTailBytes, SeekOrigin.End);
                int read = fs.Read(tail, 0, tail.Length);
                if (read < tail.Length) Array.Resize(ref tail, read);
            }
            int start = Array.IndexOf(tail, (byte)'\n');
            if (start >= 0 && start < tail.Length - 1) File.WriteAllText(path, Encoding.UTF8.GetString(tail, start + 1, tail.Length - start - 1), Encoding.UTF8);
            else File.WriteAllBytes(path, tail);
        }
        catch { }
    }
}
