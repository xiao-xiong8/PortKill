using PortKiller.Services;

namespace PortKiller.Desktop.Application.Settings;

/// <summary>桌面配置存储边界；实现负责沿用原有迁移、清洗及原子替换规则。</summary>
internal interface IDesktopSettingsStore
{
    AppSettings Load();
    bool Save(AppSettings settings);
}
