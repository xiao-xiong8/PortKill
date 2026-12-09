using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Models;
using PortKiller.Services;

namespace PortKiller.Features.Ports;

public partial class PortsViewModel
{
    private const string EmptyWatchHistoryText = "等待关注端口的状态变化";
    private readonly PortWatch _watch = new();
    private long? _lastWatchNotice;
    private DateTimeOffset? _filteredObservation;

    public IReadOnlyList<PortFavorite> FavoritePorts => _watch.Favorites;
    public IReadOnlyList<string> FavoriteProtocols { get; } = ["TCP", "UDP"];
    public string WatchNotificationAction => WatchNotificationsPaused ? "恢复变化通知" : "暂停变化通知";
    internal CancellationToken ExportToken => _lifetime;

    [ObservableProperty] private bool _isWatchPanelOpen;
    [ObservableProperty] private bool _favoritesOnly;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(WatchNotificationAction))] private bool _watchNotificationsPaused;
    [ObservableProperty] private PortFavorite? _selectedFavorite;
    [ObservableProperty] private string _favoritePortText = "";
    [ObservableProperty] private string _favoriteAddress = "";
    [ObservableProperty] private string _favoriteProtocol = "TCP";
    [ObservableProperty] private string _favoriteNote = "";
    [ObservableProperty] private string _watchHistoryText = EmptyWatchHistoryText;

    internal PortReport CaptureFilteredReport() => new(DateTimeOffset.Now, _filteredObservation, "当前显示的筛选结果",
        HasScanError ? "源快照陈旧" : _filteredObservation.HasValue ? "已观察" : "尚未采集",
        FilteredItems.Select(PortReportRow.From).ToArray());

    internal PortReport CaptureEndpointReport(PortConnectionItem row) => new(DateTimeOffset.Now, _filteredObservation,
        $"{row.Protocol}/{row.IpVersion} {row.LocalEndpoint}", HasScanError ? "源快照陈旧" : "已显示",
        [PortReportRow.From(row)], row.DockerOwnership?.Evidence ?? "");

    internal void NotifyExport(string title, string message, bool error) => _dependencies.Notifications.Show(title, message, error);

    internal void RestoreWatch(AppSettings settings)
    {
        WatchNotificationsPaused = settings.WatchNotificationsPaused;
        _watch.SetFavorites(settings.FavoritePorts);
        OnPropertyChanged(nameof(FavoritePorts));
    }

    partial void OnFavoritesOnlyChanged(bool value) => ApplyFilter();
    partial void OnIsWatchPanelOpenChanged(bool value) => WatchHistoryText = value ? FormatWatchHistory() : "";

    partial void OnSelectedFavoriteChanged(PortFavorite? value)
    {
        if (value == null) return;
        FavoritePortText = value.Port.ToString();
        FavoriteProtocol = value.Protocol;
        FavoriteAddress = value.Address;
        FavoriteNote = value.Note;
    }

    private string FormatWatchHistory() => _watch.History.Any() ? string.Join("\n\n", _watch.History) : EmptyWatchHistoryText;

    [RelayCommand] private void ToggleWatchPanel() => IsWatchPanelOpen = !IsWatchPanelOpen;
    [RelayCommand] private void ClearWatchHistory() { _watch.Clear(); WatchHistoryText = EmptyWatchHistoryText; }

    internal void PrepareFavorite(PortConnectionItem row)
    {
        IsWatchPanelOpen = true;
        var rule = PortFavorite.Create(row.LocalPort, row.Protocol, row.LocalAddress, null);
        SelectedFavorite = rule == null ? null : FavoritePorts.FirstOrDefault(e => (e.Port, e.Protocol, e.Address) == (rule.Port, rule.Protocol, rule.Address));
        if (SelectedFavorite != null) return;
        FavoritePortText = row.LocalPort.ToString();
        FavoriteProtocol = row.Protocol;
        FavoriteAddress = row.LocalAddress;
        FavoriteNote = "";
    }

    [RelayCommand]
    private void SaveFavorite()
    {
        var favorite = int.TryParse(FavoritePortText, out int port) ? PortFavorite.Create(port, FavoriteProtocol, FavoriteAddress, FavoriteNote) : null;
        if (favorite == null) { ShowToast("收藏信息有误", "请输入 1 到 65535 的端口，以及可选的 IP 地址或 CIDR 网段。", true, recordReport: false); return; }
        var next = FavoritePorts.Where(r => (r.Port, r.Protocol, r.Address) != (favorite.Port, favorite.Protocol, favorite.Address)).Append(favorite).ToArray();
        if (next.Length > PortWatch.FavoriteLimit) { ShowToast("收藏已满", $"最多收藏 {PortWatch.FavoriteLimit} 项。", true, recordReport: false); return; }
        if (SaveFavorites(next)) SelectedFavorite = favorite;
    }

    [RelayCommand]
    private void RemoveFavorite()
    {
        if (SelectedFavorite is { } rule && SaveFavorites(FavoritePorts.Where(e => e != rule).ToArray()))
            SelectedFavorite = null;
    }

    private bool SaveFavorites(PortFavorite[] next)
    {
        if (!CanStageSettings || !UpdateSettings(s => s.FavoritePorts = next, rollbackOnFailure: true)) return false;
        _watch.SetFavorites(next);
        if (_dependencies.Workspace.NativeSnapshot is { } snapshot && !_dependencies.Workspace.IsSnapshotStale)
            _watch.Observe(snapshot, force: true);
        OnPropertyChanged(nameof(FavoritePorts));
        ApplyFilter();
        return true;
    }

    [RelayCommand]
    private void ToggleWatchNotifications()
    {
        bool paused = !WatchNotificationsPaused;
        if (CanStageSettings && UpdateSettings(s => s.WatchNotificationsPaused = paused, rollbackOnFailure: true))
            WatchNotificationsPaused = paused;
    }

    private void ObserveWatchedPorts(ScanResult snapshot)
    {
        int count = _watch.Observe(snapshot);
        if (count == 0) return;
        if (IsWatchPanelOpen) WatchHistoryText = FormatWatchHistory();
        if (WatchNotificationsPaused || _lastWatchNotice is long previous && Stopwatch.GetElapsedTime(previous) < TimeSpan.FromSeconds(10)) return;
        _lastWatchNotice = Stopwatch.GetTimestamp();
        _dependencies.Notifications.Show("关注端口发生变化", $"本次观察到 {count} 项变化，详细信息见端口关注历史。");
    }
}
