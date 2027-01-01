using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Torrent.Core.Audit;

namespace Torrent.Core.Network;

public sealed record NetworkAdapterInfo(
    string Id,
    string Name,
    string Description,
    string? IPv4Address,
    bool IsUp,
    bool LooksLikeVpn)
{
    public string DisplayName =>
        $"{(LooksLikeVpn ? "[VPN] " : "")}{Name} ({IPv4Address ?? "No IPv4"}) - {(IsUp ? "UP" : "DOWN")}";
}

public sealed class KillSwitchTrippedException : IOException
{
    public KillSwitchTrippedException(string message) : base(message) { }
}

/// <summary>
/// ネットワークインターフェース（VPN アダプタ等）へのソケット強制バインドと、
/// NIC 切断時に即座に全通信を遮断するリアルタイム VPN Kill-Switch を提供するセキュリティガード。
/// </summary>
public sealed class NetworkGuard : IDisposable
{
    private static readonly string[] VpnKeywords =
    {
        "wireguard", "openvpn", "tap", "tun", "wintun", "nordlynx", "mullvad",
        "proton", "tailscale", "zerotier", "vpn", "ppp", "cisco", "fortinet"
    };

    private readonly AuditLog _audit;
    private readonly Timer _pollTimer;
    private readonly object _sync = new();

    private string _boundInterfaceId = string.Empty;
    private string _boundInterfaceName = string.Empty;
    private bool _killSwitchEnabled;
    private IPAddress? _boundIPv4;
    private bool _isKillSwitchTripped;
    private bool _disposed;

    public event Action<bool, string>? KillSwitchStateChanged;

    public string BoundInterfaceId => _boundInterfaceId;
    public string BoundInterfaceName => _boundInterfaceName;
    public bool KillSwitchEnabled => _killSwitchEnabled;
    public bool IsKillSwitchTripped => _isKillSwitchTripped;
    public IPAddress? BoundIPv4 => _boundIPv4;

    public NetworkGuard(AuditLog audit)
    {
        _audit = audit;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _pollTimer = new Timer(_ => EvaluateInterfaceState(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public static List<NetworkAdapterInfo> GetAvailableAdapters()
    {
        var list = new List<NetworkAdapterInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            string? ipv4 = null;
            try
            {
                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        ipv4 = uni.Address.ToString();
                        break;
                    }
                }
            }
            catch
            {
                // Skip unreadable adapter properties
            }

            var combined = $"{nic.Name} {nic.Description}".ToLowerInvariant();
            bool isVpn = nic.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
                         || VpnKeywords.Any(k => combined.Contains(k));

            list.Add(new NetworkAdapterInfo(
                nic.Id,
                nic.Name,
                nic.Description,
                ipv4,
                nic.OperationalStatus == OperationalStatus.Up,
                isVpn));
        }

        return list
            .OrderByDescending(a => a.LooksLikeVpn)
            .ThenByDescending(a => a.IsUp)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void Configure(string interfaceId, string interfaceName, bool killSwitchEnabled)
    {
        lock (_sync)
        {
            _boundInterfaceId = interfaceId ?? string.Empty;
            _boundInterfaceName = interfaceName ?? string.Empty;
            _killSwitchEnabled = killSwitchEnabled && !string.IsNullOrWhiteSpace(_boundInterfaceId);
        }

        EvaluateInterfaceState(forceLog: true);
    }

    public void EvaluateInterfaceState(bool forceLog = false)
    {
        bool previousTripped;
        bool newTripped;
        string reason;
        IPAddress? resolvedIp = null;

        lock (_sync)
        {
            previousTripped = _isKillSwitchTripped;

            if (string.IsNullOrWhiteSpace(_boundInterfaceId))
            {
                _boundIPv4 = null;
                _isKillSwitchTripped = false;
                newTripped = false;
                reason = "インターフェース未固定（自動）";
            }
            else
            {
                var nic = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => string.Equals(n.Id, _boundInterfaceId, StringComparison.OrdinalIgnoreCase));

                if (nic is not null && nic.OperationalStatus == OperationalStatus.Up)
                {
                    foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (uni.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            resolvedIp = uni.Address;
                            break;
                        }
                    }
                }

                _boundIPv4 = resolvedIp;

                if (resolvedIp is null && _killSwitchEnabled)
                {
                    _isKillSwitchTripped = true;
                    newTripped = true;
                    reason = $"Kill-Switch 作動: バインド対象NIC ({_boundInterfaceName}) が切断されました。全通信を停止しています。";
                }
                else
                {
                    _isKillSwitchTripped = false;
                    newTripped = false;
                    reason = resolvedIp is not null
                        ? $"保護中: {_boundInterfaceName} ({resolvedIp})"
                        : $"警告: {_boundInterfaceName} はオフライン（Kill-Switch 無効）";
                }
            }
        }

        if (forceLog || previousTripped != newTripped)
        {
            if (newTripped)
                _audit.Blocked(AuditCategory.KillSwitch, reason);
            else
                _audit.Info(AuditCategory.Security, reason);

            KillSwitchStateChanged?.Invoke(newTripped, reason);
        }
    }

    public void EnsureTrafficAllowed()
    {
        if (_isKillSwitchTripped)
            throw new KillSwitchTrippedException("VPN Kill-Switch が作動中のため通信が遮断されました。");
    }

    public IPEndPoint GetBindEndPoint(int port = 0)
    {
        EnsureTrafficAllowed();
        var ip = _boundIPv4 ?? IPAddress.Any;
        return new IPEndPoint(ip, port);
    }

    public Socket CreateBoundTcpSocket()
    {
        EnsureTrafficAllowed();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };

        var boundIp = _boundIPv4;
        if (boundIp is not null)
        {
            socket.Bind(new IPEndPoint(boundIp, 0));
        }
        return socket;
    }

    public UdpClient CreateBoundUdpClient(int port = 0)
    {
        EnsureTrafficAllowed();
        var ep = GetBindEndPoint(port);
        var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(ep);
        return udp;
    }

    public HttpClient CreateBoundHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                EnsureTrafficAllowed();
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, ct)
                    .ConfigureAwait(false);
                if (addresses.Length == 0)
                    throw new SocketException((int)SocketError.HostNotFound);

                var socket = CreateBoundTcpSocket();
                try
                {
                    await socket.ConnectAsync(addresses[0], context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout
        };
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => EvaluateInterfaceState();
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => EvaluateInterfaceState();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _pollTimer.Dispose();
    }
}
