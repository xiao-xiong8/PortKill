namespace PortKiller.Desktop.Application.Updates;

/// <summary>由组合根选择更新目录，测试宿主使用独立的安装和缓存位置。</summary>
internal sealed record DesktopUpdatePaths(string InstallDirectory, string CacheDirectory);
