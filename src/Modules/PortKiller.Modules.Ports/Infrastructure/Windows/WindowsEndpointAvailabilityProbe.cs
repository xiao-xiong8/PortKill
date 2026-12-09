using System.Net;
using System.Net.Sockets;

namespace PortKiller.Docker;

public sealed class WindowsEndpointAvailabilityProbe : IEndpointAvailabilityProbe
{
    public Task<(bool? Available, string Evidence)> ProbeAsync(HostEndpoint endpoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool mapped = endpoint.Address.IsIPv4MappedToIPv6;
        var single = Bind(endpoint, dualMode: mapped);
        if (single.Available != true || !endpoint.Address.Equals(IPAddress.IPv6Any))
            return Task.FromResult(single);

        token.ThrowIfCancellationRequested();
        var dual = Bind(endpoint, dualMode: true);
        return Task.FromResult(dual.Available == true
            ? ((bool?)true, "IPv6 单栈及双栈均通过独占绑定探测。")
            : ((bool?)null, "IPv6 单栈可绑定，双栈可用性未确认。" + dual.Evidence));
    }

    private static (bool? Available, string Evidence) Bind(HostEndpoint endpoint, bool dualMode)
    {
        try
        {
            bool tcp = endpoint.Transport == PortTransport.Tcp;
            using var socket = new Socket(endpoint.Address.AddressFamily, tcp ? SocketType.Stream : SocketType.Dgram,
                tcp ? ProtocolType.Tcp : ProtocolType.Udp) { ExclusiveAddressUse = true };
            if (endpoint.Address.AddressFamily == AddressFamily.InterNetworkV6) socket.DualMode = dualMode;
            socket.Bind(new IPEndPoint(endpoint.Address, endpoint.Port));
            return (true, "本机当前权限下，指定地址与协议的独占绑定探测通过。");
        }
        catch (SocketException error)
        {
            bool? available = error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied ? false : null;
            string hint = error.SocketErrorCode == SocketError.AccessDenied
                ? "可能命中系统排除端口范围（Hyper-V/WinNAT）或权限策略。"
                : error.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? "该端点仍存在冲突绑定或隐藏套接字占用。"
                    : string.Empty;
            return (available, $"{endpoint} 绑定探测失败 [Socket {error.ErrorCode}]。{hint}{error.Message}");
        }
    }
}
