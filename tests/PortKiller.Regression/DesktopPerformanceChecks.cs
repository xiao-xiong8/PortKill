using PortKiller.Desktop.Application.Ports;
using PortKiller.Docker;
using PortKiller.Models;
using PortKiller.Native;
using PortKiller.Services;

namespace PortKiller.Regression;

internal static class DesktopPerformanceChecks
{
    internal static async Task SnapshotReuseAndProjections()
    {
        using var runtime = DesktopTestRuntime.Create();
        var workspace = runtime.Workspace;
        var row = Listening(8080, 4);
        int publications = 0;
        runtime.Snapshots.Changed += () => publications++;
        workspace.AcceptScan(new() { Items = new[] { row }, Fingerprint = 1 }, true);
        var original = workspace.NativeSnapshot!.Items;
        row.ProcessPath = "changed.exe";
        workspace.AcceptScan(new() { Items = new[] { row }, Fingerprint = 1, HasChanged = false }, false);
        Program.Assert(publications == 1 && ReferenceEquals(original, workspace.NativeSnapshot!.Items)
            && workspace.NativeSnapshot.Items[0].ProcessPath == null,
            "未变化的扫描更换或泄漏已发布快照。");
        workspace.AcceptScan(new() { Items = new[] { row }, Fingerprint = 1, HasChanged = false }, true);
        Program.Assert(publications == 2 && workspace.NativeSnapshot!.Items[0].ProcessPath == "changed.exe",
            "强制刷新没有更新快照。");
        workspace.AcceptScan(new() { Fingerprint = 2, HasChanged = false }, false);
        Program.Assert(publications == 3 && workspace.Items.Count == 0, "空扫描没有清除已消失的连接。");

        var rows = new[] { Listening(99, 4), Listening(10, 5), Listening(10, 5),
            Listening(30, 8), Listening(30, 9), Listening(12, 4), Listening(15, 10) };
        runtime.Snapshots.Publish(rows);
        var hud = runtime.Snapshots.CopyHudListeners();
        Program.Assert(hud.Total == 7 && hud.Listening == 7 && hud.Rows.Select(x => x.LocalPort).SequenceEqual(new[] { 10, 12, 15, 30 })
            && hud.Rows[^1].Pid == 8, "HUD 前四个去重监听项或排序变化。");
        var kernel = runtime.Snapshots.CopyKernelListeners();
        Program.Assert(kernel.Select(x => x.LocalPort).SequenceEqual(new[] { 12, 99 }), "内核监听投影丢失或乱序。");
        hud.Rows[1].Pid = 100;
        kernel[0].LocalPort = 123;
        Program.Assert(runtime.Snapshots.CopyKernelListeners()[0].LocalPort == 12
            && runtime.Snapshots.CopyHudListeners().Rows[1].Pid == 4, "投影修改污染共享快照。");
        await runtime.StopAsync();
    }

    internal static void OfflineDockerAndEndpointFilter()
    {
        var ordinary = Listening(8080, 100);
        var invalid = Listening(8081, 101);
        invalid.LocalAddress = "invalid";
        var inventory = DockerInventory.Unavailable("mock offline");
        var rows = new[] { ordinary, invalid };
        var enriched = DockerInventoryCoordinator.Enrich(rows, inventory);
        for (int i = 0; i < rows.Length; i++)
        {
            var expected = EndpointOwnershipResolver.Resolve(rows[i], inventory, rows);
            Program.Assert(enriched[i].DockerOwnership == expected && rows[i].DockerOwnership == null,
                "离线快速路径改变了端点归属或修改输入。");
        }
        var scoped = new DockerEndpointFilter("8080", "fe80::1%3", "TCP", "IPv6", "全部占用者");
        ordinary.IpVersion = "IPv6";
        ordinary.LocalAddress = "fe80::1%3";
        Program.Assert(scoped.Matches(ordinary), "未匹配指定作用域的 IPv6 地址。");
        ordinary.LocalAddress = "fe80::1%4";
        Program.Assert(!scoped.Matches(ordinary), "把不同作用域 IPv6 地址匹配为同一端点。");
    }

    internal static void ExactPortIndex()
    {
        var mutable = Enumerable.Range(0, 2000).Select(i => Listening(12000 + i % 1000, 100 + i)).ToArray();
        var rows = Array.AsReadOnly(mutable);
        var query = new PortQuery(rows, new Dictionary<ProcessIdentity, ProcessMetadata>(), "", "全部分类",
            "全部状态", 4, false, EndpointFilter: new("12300", "127.0.0.1", "TCP", "IPv4", "Windows 进程"));
        var scan = PortConnectionQueryService.Evaluate(query);
        var indexed = PortConnectionQueryService.Evaluate(query with { IndexSnapshot = true });
        Program.Assert(scan.Count == 2 && scan.SequenceEqual(indexed), "精确端口索引改变筛选范围、行身份或排序。");
        var updated = Array.AsReadOnly(mutable.Where(row => row.LocalPort != 12300).ToArray());
        Program.Assert(PortConnectionQueryService.Evaluate(query with { Items = updated, IndexSnapshot = true }).Count == 0,
            "新快照沿用了已失效的端口索引。");
    }

    internal static void InspectorPortLimit()
    {
        var established = Listening(82, 100);
        established.RawState = MibTcpState.Established;
        var rows = new[] { established, Listening(82, 100), Listening(1, 200) }
            .Concat(Enumerable.Range(80, 14).Reverse().Select(port => Listening(port, 100))).ToArray();
        var ports = new ProcessDetailService().GetListeningPorts(100, rows);
        Program.Assert(ports.Select(port => port.Port).SequenceEqual(Enumerable.Range(80, 8).Select(port => port.ToString()))
            && ports.All(port => port.IsListening), "详情未保留最小的八个端口，或重复状态未优先显示监听中。");
    }

    private static PortConnection Listening(int port, int pid) => new()
    {
        LocalPort = port, Pid = pid, ProcessName = pid == 4 ? "System" : "sample.exe",
        LocalAddress = "127.0.0.1", Protocol = "TCP", IpVersion = "IPv4", RawState = MibTcpState.Listen, State = "LISTENING"
    };
}
