using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Ferry.Core.Protocol;

namespace Ferry.Core.Net;

internal sealed record Beacon(string Id, string Name, IPEndPoint EndPoint);

/// <summary>
/// Announces this device on every local subnet with UDP broadcasts and listens for others.
/// Beacons are only hints about where a device might be; identity is always verified over TLS.
/// </summary>
internal sealed class DiscoveryService : IDisposable
{
    static readonly byte[] Magic = "FRY1"u8.ToArray();
    static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(4);

    readonly string _localId;
    readonly int _port;
    readonly Func<BeaconMessage> _createBeacon;
    readonly CancellationTokenSource _cts = new();
    readonly object _gate = new();
    readonly Dictionary<IPAddress, UdpClient> _senders = new();
    UdpClient? _receiver;

    public DiscoveryService(string localId, int port, Func<BeaconMessage> createBeacon)
    {
        _localId = localId;
        _port = port;
        _createBeacon = createBeacon;
    }

    public event Action<Beacon>? BeaconReceived;

    public void Start()
    {
        try
        {
            var receiver = new UdpClient(AddressFamily.InterNetwork);
            receiver.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            receiver.EnableBroadcast = true;
            IgnoreConnectionResets(receiver.Client);
            receiver.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
            _receiver = receiver;
            _ = Task.Run(ReceiveLoopAsync);
        }
        catch (SocketException ex)
        {
            Log.Warn($"Device discovery can't listen on UDP port {_port}; other devices may need to be added by address.", ex);
        }

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _ = Task.Run(AnnounceLoopAsync);
    }

    /// <summary>Broadcasts our presence. A query also asks every listener to answer right away.</summary>
    public void Announce(bool query)
    {
        var beacon = _createBeacon();
        beacon.Query = query;
        var payload = Encode(beacon);

        foreach (var (local, broadcast) in NetworkInfo.GetBroadcastTargets())
        {
            try
            {
                GetSender(local).Send(payload, payload.Length, new IPEndPoint(broadcast, _port));
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                DropSender(local);
            }
        }
    }

    async Task AnnounceLoopAsync()
    {
        try
        {
            Announce(query: true);
            while (true)
            {
                await Task.Delay(AnnounceInterval, _cts.Token).ConfigureAwait(false);
                Announce(query: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    async Task ReceiveLoopAsync()
    {
        var receiver = _receiver!;
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await receiver.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            var beacon = Decode(result.Buffer);
            if (beacon is null || beacon.Id == _localId) continue;

            if (beacon.Query) Reply(result.RemoteEndPoint.Address);
            if (beacon.Port is < 1 or > 65535) continue;

            var name = DeviceNames.Sanitize(beacon.Name);
            BeaconReceived?.Invoke(new Beacon(beacon.Id, name.Length == 0 ? "Unnamed device" : name, new IPEndPoint(result.RemoteEndPoint.Address, beacon.Port)));
        }
    }

    void Reply(IPAddress address)
    {
        try
        {
            var beacon = _createBeacon();
            beacon.Query = false;
            var payload = Encode(beacon);
            _receiver?.Send(payload, payload.Length, new IPEndPoint(address, _port));
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
    }

    void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            foreach (var client in _senders.Values) client.Dispose();
            _senders.Clear();
        }

        if (!_cts.IsCancellationRequested) Announce(query: true);
    }

    UdpClient GetSender(IPAddress local)
    {
        lock (_gate)
        {
            if (_senders.TryGetValue(local, out var existing)) return existing;
            var client = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
            _senders[local] = client;
            return client;
        }
    }

    void DropSender(IPAddress local)
    {
        lock (_gate)
        {
            if (_senders.Remove(local, out var client)) client.Dispose();
        }
    }

    static byte[] Encode(BeaconMessage beacon)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(beacon, FerryJson.Default.BeaconMessage);
        var payload = new byte[Magic.Length + json.Length];
        Magic.CopyTo(payload, 0);
        json.CopyTo(payload, Magic.Length);
        return payload;
    }

    static BeaconMessage? Decode(byte[] data)
    {
        if (data.Length < Magic.Length + 2 || data.Length > 2048 || !data.AsSpan(0, Magic.Length).SequenceEqual(Magic)) return null;
        try
        {
            var beacon = JsonSerializer.Deserialize(data.AsSpan(Magic.Length), FerryJson.Default.BeaconMessage);
            if (beacon is null || beacon.App != "ferry" || beacon.Protocol != ProtocolInfo.Version) return null;
            return beacon.Id.Length == 64 && beacon.Id.All(char.IsAsciiHexDigitLower) ? beacon : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// On Windows an ICMP "port unreachable" makes the next UDP receive throw. Turn that off.
    /// </summary>
    static void IgnoreConnectionResets(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        try
        {
            socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch (SocketException)
        {
        }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _cts.Cancel();
        _receiver?.Dispose();
        lock (_gate)
        {
            foreach (var client in _senders.Values) client.Dispose();
            _senders.Clear();
        }
    }
}
