using System;
using System.Threading;
using System.Threading.Tasks;
using PortKiller.Updates;

namespace PortKiller.Desktop.Application.Updates;

public interface IDesktopUpdateSource
{
    UpdateSnapshot Snapshot { get; }
    event Action<UpdateSnapshot>? Changed;
    Task CheckAsync(CancellationToken token);
    Task DownloadAsync(CancellationToken token);
    void Pause();
}

/// <summary>兼容独立更新窗口的明确服务适配，不参与生产组合根装配。</summary>
internal sealed class UpdateServiceSource(UpdateService service) : IDesktopUpdateSource
{
    public UpdateSnapshot Snapshot => service.Snapshot;
    public event Action<UpdateSnapshot>? Changed { add => service.Changed += value; remove => service.Changed -= value; }
    public Task CheckAsync(CancellationToken token) => service.CheckAsync(token, download: false);
    public Task DownloadAsync(CancellationToken token) => service.DownloadAvailableAsync(token);
    public void Pause() => service.PauseDownload();
}
