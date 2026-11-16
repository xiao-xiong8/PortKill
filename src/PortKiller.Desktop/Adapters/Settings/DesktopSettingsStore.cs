using PortKiller.Desktop.Application.Settings;
using PortKiller.Services;

namespace PortKiller.Adapters.Settings;

/// <summary>保留现有配置路径、JSON 源生成上下文及失败日志。</summary>
internal sealed class DesktopSettingsStore : IDesktopSettingsStore
{
    public AppSettings Load() => SettingsService.Load();
    public bool Save(AppSettings settings) => SettingsService.Save(settings);
}
