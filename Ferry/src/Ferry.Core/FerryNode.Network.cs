using System.Net;
using System.Net.Sockets;
using Ferry.Core.Engine;
using Ferry.Core.Net;
using Ferry.Core.Protocol;
using Ferry.Core.Security;

namespace Ferry.Core;

public sealed partial class FerryNode
{
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    const long BeaconLifetimeMs = 15_000;
    const long ProbeLifetimeMs = 60_000;

    // Limits on what unauthenticated network traffic can tie up. A paired VM behind VirtualBox
    // NAT connects from 127.0.0.1 with up to 17 connections at once, so the per-address cap
    // leaves room for that.
    const string IncompatibleVersionProblem = "This device runs a different version of Ferry. Install the same version on both devices to reconnect.";

    const int MaxPendingHandshakes = 128;
    const int MaxPendingHandshakesPerAddress = 32;
    const int MaxConcurrentDownloads = 4;
    const int MaxNearbyDevices = 64;

    int _pendingHandshakes;
    int _activeDownloads;
    readonly Dictionary<IPAddress, int> _pendingByAddress = new();

    enum NearbySource
    {
        Beacon,
        Probe,
        Manual,
        Inbound,
    }

    sealed record NearbyDevice(string Id, string Name, IPEndPoint? EndPoint, long SeenAt, NearbySource Source);

    sealed class ConnectState
    {
        public long NextAttempt;
        public int Failures;
        public bool InProgress;
    }

    readonly Dictionary<string, NearbyDevice> _nearby = new(StringComparer.Ordinal);
    readonly Dictionary<string, (IPEndPoint EndPoint, long SeenAt)> _peerBeacons = new(StringComparer.Ordinal);
    readonly Dictionary<string, ConnectState> _connectStates = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _peerProblems = new(StringComparer.Ordinal);

    // ---- Devices snapshot -------------------------------------------------------------------

    public IReadOnlyList<DeviceSnapshot> GetDevices()
    {
        var trusted = _devices.GetAll();
        var devices = new List<DeviceSnapshot>(trusted.Count + 4);
        lock (_gate)
        {
            foreach (var device in trusted)
            {
                _sessions.TryGetValue(device.Id, out var session);
                var online = session is { IsClosed: false };
                _peerProblems.TryGetValue(device.Id, out var problem);
                var address = online ? DescribeAddress(session!.RemoteEndPoint.Address) : null;
                devices.Add(new DeviceSnapshot(device.Id, device.Name, IsPaired: true, online, address,
                    online ? DateTime.UtcNow : device.LastSeenUtc, device.AutoAccept,
                    CanPair: problem is not null && problem != IncompatibleVersionProblem, problem));
            }

            foreach (var nearby in _nearby.Values)
            {
                if (trusted.Any(d => d.Id == nearby.Id)) continue;
                devices.Add(new DeviceSnapshot(nearby.Id, nearby.Name, IsPaired: false, IsOnline: true,
                    nearby.EndPoint is null ? null : DescribeAddress(nearby.EndPoint.Address), DateTime.UtcNow,
                    AutoAccept: false, CanPair: nearby.EndPoint is not null, Problem: null));
            }
        }

        return devices;
    }

    static string DescribeAddress(IPAddress address) => IPAddress.IsLoopback(address) ? "local connection" : address.ToString();

    // ---- Inbound connections ----------------------------------------------------------------

    async Task HandleInboundSocketAsync(Socket socket)
    {
        IPEndPoint remote;
        try
        {
            remote = NetworkInfo.Normalize((IPEndPoint)socket.RemoteEndPoint!);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            socket.Dispose();
            return;
        }

        if (!TryEnterHandshake(remote.Address))
        {
            socket.Dispose();
            return;
        }

        try
        {
            SecureConnection.Tune(socket);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            handshake.CancelAfter(HandshakeTimeout);

            // Ferry speaks TLS and plain HTTP on the same port; the first byte tells them apart.
            var first = new byte[1];
            int read = await socket.ReceiveAsync(first, SocketFlags.Peek, handshake.Token).ConfigureAwait(false);
            if (read == 0)
            {
                socket.Dispose();
            }
            else if (first[0] == 0x16)
            {
                await HandleTlsInboundAsync(socket, remote, handshake.Token).ConfigureAwait(false);
            }
            else if (first[0] is (byte)'G' or (byte)'H')
            {
                if (!Settings.ShareInstaller)
                {
                    socket.Dispose();
                }
                else if (Interlocked.Increment(ref _activeDownloads) > MaxConcurrentDownloads)
                {
                    Interlocked.Decrement(ref _activeDownloads);
                    socket.Dispose();
                }
                else
                {
                    try
                    {
                        await InstallerServer.HandleAsync(socket, _options.InstallerPath, DeviceName, _cts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeDownloads);
                    }
                }
            }
            else
            {
                socket.Dispose();
            }
        }
        catch (Exception ex)
        {
            socket.Dispose();
            if (!_cts.IsCancellationRequested) Log.Info($"Dropped a connection from {remote}: {ex.Message}");
        }
        finally
        {
            ExitHandshake(remote.Address);
        }
    }

    bool TryEnterHandshake(IPAddress address)
    {
        lock (_gate)
        {
            _pendingByAddress.TryGetValue(address, out var fromAddress);
            if (_pendingHandshakes >= MaxPendingHandshakes || fromAddress >= MaxPendingHandshakesPerAddress) return false;
            _pendingHandshakes++;
            _pendingByAddress[address] = fromAddress + 1;
            return true;
        }
    }

    void ExitHandshake(IPAddress address)
    {
        lock (_gate)
        {
            _pendingHandshakes--;
            if (_pendingByAddress.TryGetValue(address, out var fromAddress) && fromAddress > 1) _pendingByAddress[address] = fromAddress - 1;
            else _pendingByAddress.Remove(address);
        }
    }

    async Task HandleTlsInboundAsync(Socket socket, IPEndPoint remote, CancellationToken handshakeToken)
    {
        var connection = await SecureConnection.AcceptAsync(socket, remote, _identity, handshakeToken).ConfigureAwait(false);
        var keep = false;
        try
        {
            var hello = await connection.ReceiveAsync(MessageType.Hello, FerryJson.Default.HelloMessage, HandshakeTimeout, handshakeToken).ConfigureAwait(false);
            if (connection.RemoteId == _identity.Fingerprint) return;

            if (hello.Protocol != ProtocolInfo.Version)
            {
                var knownDevice = _devices.IsTrusted(connection.RemoteId);
                await SendAckAsync(connection, knownDevice, HelloErrors.Incompatible).ConfigureAwait(false);
                if (knownDevice) SetPeerProblem(connection.RemoteId, IncompatibleVersionProblem);
                return;
            }

            var peerName = CleanName(hello.Name);
            var trusted = _devices.IsTrusted(connection.RemoteId);
            var endPoint = ReachableEndPoint(remote, hello.ListenPort);

            switch (hello.Kind)
            {
                case ConnectionKind.Probe:
                    await SendAckAsync(connection, trusted, null).ConfigureAwait(false);
                    if (trusted)
                    {
                        if (endPoint is not null) _devices.RecordEndpoint(connection.RemoteId, endPoint);
                    }
                    else
                    {
                        RememberNearby(connection.RemoteId, peerName, endPoint, NearbySource.Inbound);
                    }

                    return;

                case ConnectionKind.Pair:
                    keep = await AcceptPairingAsync(connection, peerName, endPoint).ConfigureAwait(false);
                    return;

                case ConnectionKind.Control:
                    if (!trusted || !hello.Trusted)
                    {
                        await SendAckAsync(connection, trusted, HelloErrors.NotPaired).ConfigureAwait(false);
                        if (trusted) SetPeerProblem(connection.RemoteId, "This device no longer recognizes your PC. Pair again to reconnect.");
                        return;
                    }

                    var session = new PeerSession(this, connection, hello.SessionId, peerName, hello.ListenPort, isInitiator: false);
                    if (!RegisterSession(session))
                    {
                        await SendAckAsync(connection, trusted: true, HelloErrors.Duplicate).ConfigureAwait(false);
                        return;
                    }

                    keep = true;
                    try
                    {
                        await SendAckAsync(connection, trusted: true, null).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        session.Close(PeerSession.DescribeDisconnect(ex));
                        return;
                    }

                    session.Start();
                    OnSessionActivated(session, endPoint);
                    return;

                case ConnectionKind.Data:
                    PeerSession? owner;
                    lock (_gate)
                    {
                        owner = _sessions.TryGetValue(connection.RemoteId, out var current) && current.Id == hello.SessionId && !current.IsClosed
                            ? current
                            : null;
                    }

                    if (owner is null)
                    {
                        await SendAckAsync(connection, trusted, HelloErrors.UnknownSession).ConfigureAwait(false);
                        return;
                    }

                    await SendAckAsync(connection, trusted: true, null).ConfigureAwait(false);
                    keep = true;
                    owner.AttachDataConnection(connection);
                    return;
            }
        }
        finally
        {
            if (!keep) connection.Dispose();
        }
    }

    Task SendAckAsync(SecureConnection connection, bool trusted, string? error) =>
        connection.SendAsync(MessageType.HelloAck, new HelloAckMessage
        {
            Protocol = ProtocolInfo.Version,
            Name = DeviceName,
            ListenPort = ListenPort,
            AppVersion = ProtocolInfo.AppVersion,
            Trusted = trusted,
            Error = error,
        }, FerryJson.Default.HelloAckMessage, _cts.Token);

    HelloMessage CreateHello(string kind, bool trusted, Guid sessionId = default) => new()
    {
        Protocol = ProtocolInfo.Version,
        Kind = kind,
        Name = DeviceName,
        ListenPort = ListenPort,
        AppVersion = ProtocolInfo.AppVersion,
        Trusted = trusted,
        SessionId = sessionId,
    };

    static string CleanName(string? name)
    {
        var clean = DeviceNames.Sanitize(name);
        return clean.Length == 0 ? "Unnamed device" : clean;
    }

    /// <summary>
    /// Where we could connect back to a peer. A loopback address with our own port means the
    /// peer reached us through VirtualBox NAT (10.0.2.2 maps to the host's loopback), so there's
    /// no way back; the peer will keep the connection alive instead.
    /// </summary>
    IPEndPoint? ReachableEndPoint(IPEndPoint remote, int listenPort)
    {
        if (listenPort is < 1 or > 65535) return null;
        if (IPAddress.IsLoopback(remote.Address) && listenPort == ListenPort) return null;
        return new IPEndPoint(remote.Address, listenPort);
    }

    // ---- Sessions ---------------------------------------------------------------------------

    /// <summary>
    /// Registers a new session for a device. If both devices connected to each other at the same
    /// time, both sides deterministically keep the connection opened by the smaller device id.
    /// </summary>
    bool RegisterSession(PeerSession session)
    {
        PeerSession? replaced = null;
        lock (_gate)
        {
            if (_disposed != 0) return false;
            if (_sessions.TryGetValue(session.PeerId, out var existing) && !existing.IsClosed)
            {
                bool keepNew;
                if (existing.IsInitiator == session.IsInitiator)
                {
                    keepNew = true;
                }
                else
                {
                    var newOpener = session.IsInitiator ? _identity.Fingerprint : session.PeerId;
                    var oldOpener = existing.IsInitiator ? _identity.Fingerprint : existing.PeerId;
                    keepNew = string.CompareOrdinal(newOpener, oldOpener) < 0;
                }

                if (!keepNew) return false;
                replaced = existing;
            }

            _sessions[session.PeerId] = session;
        }

        replaced?.Close("Replaced by a newer connection.");
        return true;
    }

    void OnSessionActivated(PeerSession session, IPEndPoint? endPoint)
    {
        _devices.SetName(session.PeerId, session.PeerName);
        if (endPoint is not null) _devices.RecordEndpoint(session.PeerId, endPoint);
        _devices.MarkSeen(session.PeerId);
        lock (_gate)
        {
            _peerProblems.Remove(session.PeerId);
            var state = GetConnectState(session.PeerId);
            state.Failures = 0;
        }

        Log.Info($"Connected to \"{session.PeerName}\" at {session.RemoteEndPoint} ({(session.IsInitiator ? "we connected" : "they connected")}).");
        ResumeTransfersWith(session);
        RaiseChanged();
    }

    internal void OnSessionClosed(PeerSession session, string reason)
    {
        bool wasCurrent;
        lock (_gate)
        {
            wasCurrent = _sessions.TryGetValue(session.PeerId, out var current) && ReferenceEquals(current, session);
            if (wasCurrent)
            {
                _sessions.Remove(session.PeerId);
                GetConnectState(session.PeerId).NextAttempt = Environment.TickCount64 + 1000;
            }
        }

        if (!wasCurrent) return;
        Log.Info($"Disconnected from \"{session.PeerName}\": {reason}");
        _devices.MarkSeen(session.PeerId);
        SuspendTransfersWith(session.PeerId);
        RaiseChanged();
    }

    PeerSession? CurrentSession(string peerId)
    {
        lock (_gate) return _sessions.TryGetValue(peerId, out var session) && !session.IsClosed ? session : null;
    }

    bool HasSession(string peerId) => CurrentSession(peerId) is not null;

    bool HasAnySession()
    {
        lock (_gate) return _sessions.Count > 0;
    }

    ConnectState GetConnectState(string peerId)
    {
        if (!_connectStates.TryGetValue(peerId, out var state))
        {
            state = new ConnectState();
            _connectStates[peerId] = state;
        }

        return state;
    }

    void SetPeerProblem(string peerId, string problem)
    {
        lock (_gate) _peerProblems[peerId] = problem;
        RaiseChanged();
    }

    /// <summary>Opens a control connection to a paired device, then its data connections.</summary>
    async Task<bool> TryOpenSessionAsync(string peerId, IPEndPoint endPoint, SecureConnection? existingConnection, CancellationToken cancellationToken)
    {
        var connection = existingConnection
                         ?? await SecureConnection.ConnectAsync(endPoint, _identity, ConnectTimeout, cancellationToken).ConfigureAwait(false);
        var keep = false;
        try
        {
            if (connection.RemoteId != peerId) return false;

            var sessionId = Guid.NewGuid();
            await connection.SendAsync(MessageType.Hello, CreateHello(ConnectionKind.Control, trusted: true, sessionId), FerryJson.Default.HelloMessage, cancellationToken)
                .ConfigureAwait(false);
            var ack = await connection.ReceiveAsync(MessageType.HelloAck, FerryJson.Default.HelloAckMessage, HandshakeTimeout, cancellationToken).ConfigureAwait(false);

            if (ack.Error == HelloErrors.Incompatible)
            {
                SetPeerProblem(peerId, IncompatibleVersionProblem);
                return false;
            }

            if (ack.Error == HelloErrors.NotPaired || !ack.Trusted)
            {
                SetPeerProblem(peerId, "This device no longer recognizes your PC. Pair again to reconnect.");
                return false;
            }

            if (ack.Error is not null) return HasSession(peerId);

            var session = new PeerSession(this, connection, sessionId, CleanName(ack.Name), ack.ListenPort, isInitiator: true);
            if (!RegisterSession(session)) return HasSession(peerId);

            keep = true;
            session.Start();
            OnSessionActivated(session, endPoint);
            OpenDataConnections(session, endPoint);
            return true;
        }
        finally
        {
            if (!keep) connection.Dispose();
        }
    }

    void OpenDataConnections(PeerSession session, IPEndPoint endPoint)
    {
        var count = Settings.ParallelStreams;
        for (int i = 0; i < count; i++)
        {
            _ = Task.Run(async () =>
            {
                SecureConnection? connection = null;
                try
                {
                    connection = await SecureConnection.ConnectAsync(endPoint, _identity, ConnectTimeout, session.Token).ConfigureAwait(false);
                    if (connection.RemoteId != session.PeerId) throw new ProtocolException("A different device answered.");
                    await connection.SendAsync(MessageType.Hello, CreateHello(ConnectionKind.Data, trusted: true, session.Id), FerryJson.Default.HelloMessage, session.Token)
                        .ConfigureAwait(false);
                    var ack = await connection.ReceiveAsync(MessageType.HelloAck, FerryJson.Default.HelloAckMessage, HandshakeTimeout, session.Token).ConfigureAwait(false);
                    if (ack.Error is not null) throw new ProtocolException($"The data connection was refused ({ack.Error}).");
                    session.AttachDataConnection(connection);
                }
                catch (Exception ex)
                {
                    connection?.Dispose();
                    if (!session.IsClosed) session.Close($"Couldn't open a data connection: {PeerSession.DescribeDisconnect(ex)}");
                }
            });
        }
    }

    // ---- Reconnecting -----------------------------------------------------------------------

    void RunConnectManager()
    {
        if (_cts.IsCancellationRequested) return;
        var now = Environment.TickCount64;

        foreach (var device in _devices.GetAll())
        {
            ConnectState state;
            var candidates = new List<IPEndPoint>();
            lock (_gate)
            {
                if (_sessions.ContainsKey(device.Id)) continue;
                state = GetConnectState(device.Id);
                if (state.InProgress || now < state.NextAttempt) continue;
                if (_peerBeacons.TryGetValue(device.Id, out var beacon) && now - beacon.SeenAt < BeaconLifetimeMs * 2)
                    candidates.Add(beacon.EndPoint);
            }

            foreach (var text in device.Endpoints)
            {
                if (IPEndPoint.TryParse(text, out var endPoint) && !candidates.Contains(endPoint)) candidates.Add(endPoint);
            }

            if (candidates.Count == 0) continue;
            lock (_gate) state.InProgress = true;
            _ = ConnectToPeerAsync(device.Id, device.Name, candidates, state);
        }
    }

    async Task ConnectToPeerAsync(string peerId, string peerName, List<IPEndPoint> candidates, ConnectState state)
    {
        var connected = false;
        Exception? lastError = null;
        try
        {
            foreach (var endPoint in candidates)
            {
                if (HasSession(peerId))
                {
                    connected = true;
                    break;
                }

                try
                {
                    connected = await TryOpenSessionAsync(peerId, endPoint, null, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (_cts.IsCancellationRequested) return;
                    lastError = ex;
                }

                if (connected) break;
            }
        }
        finally
        {
            int failures;
            lock (_gate)
            {
                state.InProgress = false;
                state.Failures = connected ? 0 : state.Failures + 1;
                failures = state.Failures;
                state.NextAttempt = Environment.TickCount64 + (connected ? 0 : Math.Min(30_000, 1000L << Math.Min(failures, 5)));
            }

            if (!connected && failures == 1 && lastError is not null)
                Log.Info($"Couldn't reach \"{peerName}\" yet ({lastError.Message}). Ferry will keep trying.");
        }
    }

    void KickConnectManager() => _ = Task.Run(RunConnectManager);

    // ---- Discovery --------------------------------------------------------------------------

    BeaconMessage CreateBeacon() => new()
    {
        Protocol = ProtocolInfo.Version,
        Id = _identity.Fingerprint,
        Name = DeviceName,
        Port = ListenPort,
    };

    void OnBeacon(Beacon beacon)
    {
        if (_devices.IsTrusted(beacon.Id))
        {
            var now = Environment.TickCount64;
            lock (_gate)
            {
                var reappeared = !_peerBeacons.TryGetValue(beacon.Id, out var previous) || now - previous.SeenAt > BeaconLifetimeMs;
                _peerBeacons[beacon.Id] = (beacon.EndPoint, now);
                var state = GetConnectState(beacon.Id);
                if (reappeared && !state.InProgress && !_sessions.ContainsKey(beacon.Id)) state.NextAttempt = 0;
            }

            return;
        }

        RememberNearby(beacon.Id, beacon.Name, beacon.EndPoint, NearbySource.Beacon);
    }

    void RememberNearby(string id, string name, IPEndPoint? endPoint, NearbySource source)
    {
        bool changed;
        lock (_gate)
        {
            _nearby.TryGetValue(id, out var existing);

            // Anyone can broadcast beacons with made-up ids; keep the list bounded by dropping the stalest.
            if (existing is null && _nearby.Count >= MaxNearbyDevices)
            {
                var stalest = _nearby.Values.MinBy(d => d.SeenAt)!;
                _nearby.Remove(stalest.Id);
            }

            // Don't let an address-less sighting overwrite a reachable address.
            var effectiveEndPoint = endPoint ?? existing?.EndPoint;
            changed = existing is null || existing.Name != name || !Equals(existing.EndPoint, effectiveEndPoint);
            _nearby[id] = new NearbyDevice(id, name, effectiveEndPoint, Environment.TickCount64, source);
        }

        if (changed) RaiseChanged();
    }

    void ExpireNearby()
    {
        var now = Environment.TickCount64;
        bool changed = false;
        lock (_gate)
        {
            foreach (var (id, device) in _nearby.ToArray())
            {
                var lifetime = device.Source == NearbySource.Beacon ? BeaconLifetimeMs : ProbeLifetimeMs;
                if (now - device.SeenAt > lifetime)
                {
                    _nearby.Remove(id);
                    changed = true;
                }
            }
        }

        if (changed) RaiseChanged();
    }

    public void Rescan()
    {
        _discovery?.Announce(query: true);
        if (_options.EnableGatewayProbe) _ = ProbeGatewaysAsync();
        KickConnectManager();
    }

    async Task ProbeGatewaysAsync()
    {
        var gateways = NetworkInfo.GetDefaultGateways();
        await Task.WhenAll(gateways.Select(async gateway =>
        {
            try
            {
                await ProbeAsync(new IPEndPoint(gateway, FerrySettings.DefaultPort), NearbySource.Probe, TimeSpan.FromSeconds(2.5), _cts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        })).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to an address to learn which device is there. Paired devices get a session right
    /// away; unpaired ones are listed as nearby. Returns null if nothing answered.
    /// </summary>
    async Task<DeviceSnapshot?> ProbeAsync(IPEndPoint endPoint, NearbySource source, TimeSpan timeout, CancellationToken cancellationToken)
    {
        SecureConnection connection;
        try
        {
            connection = await SecureConnection.ConnectAsync(endPoint, _identity, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or IOException or System.Security.Authentication.AuthenticationException)
        {
            return null;
        }

        var handedOff = false;
        try
        {
            var id = connection.RemoteId;
            if (id == _identity.Fingerprint) return null;

            if (_devices.IsTrusted(id))
            {
                _devices.RecordEndpoint(id, endPoint);
                if (!HasSession(id))
                {
                    handedOff = true;
                    try
                    {
                        await TryOpenSessionAsync(id, endPoint, connection, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Info($"Found a paired device at {endPoint} but couldn't connect: {ex.Message}");
                    }
                }

                return GetDevices().FirstOrDefault(d => d.Id == id);
            }

            await connection.SendAsync(MessageType.Hello, CreateHello(ConnectionKind.Probe, trusted: false), FerryJson.Default.HelloMessage, cancellationToken)
                .ConfigureAwait(false);
            var ack = await connection.ReceiveAsync(MessageType.HelloAck, FerryJson.Default.HelloAckMessage, HandshakeTimeout, cancellationToken).ConfigureAwait(false);
            if (ack.Error == HelloErrors.Incompatible)
                throw new InvalidOperationException("That device runs a different version of Ferry. Update both devices to the same version.");

            var name = CleanName(ack.Name);
            RememberNearby(id, name, endPoint, source);
            return new DeviceSnapshot(id, name, IsPaired: false, IsOnline: true, DescribeAddress(endPoint.Address), DateTime.UtcNow,
                AutoAccept: false, CanPair: true, Problem: null);
        }
        catch (Exception ex) when (ex is IOException or ProtocolException or TimeoutException or SocketException)
        {
            Log.Info($"Probe of {endPoint} failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (!handedOff) connection.Dispose();
        }
    }

    public async Task<DeviceSnapshot> ConnectToAddressAsync(string address, CancellationToken cancellationToken = default)
    {
        var endPoints = await ResolveAsync(address, cancellationToken).ConfigureAwait(false);
        foreach (var endPoint in endPoints)
        {
            var device = await ProbeAsync(endPoint, NearbySource.Manual, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
            if (device is not null) return device;
        }

        throw new InvalidOperationException(
            $"No Ferry device answered at {address.Trim()}. Check that Ferry is open on that PC and that Windows Firewall allows it.");
    }

    static async Task<IReadOnlyList<IPEndPoint>> ResolveAsync(string text, CancellationToken cancellationToken)
    {
        text = text.Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = text["http://".Length..];
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];
        if (text.Length == 0) throw new InvalidOperationException("Enter an IP address or PC name.");

        if (IPAddress.TryParse(text, out var bareAddress)) return [new IPEndPoint(bareAddress, FerrySettings.DefaultPort)];
        if (IPEndPoint.TryParse(text, out var parsed))
            return [parsed.Port == 0 ? new IPEndPoint(parsed.Address, FerrySettings.DefaultPort) : parsed];

        var host = text;
        var port = FerrySettings.DefaultPort;
        var colon = text.LastIndexOf(':');
        if (colon > 0 && int.TryParse(text[(colon + 1)..], out var explicitPort) && explicitPort is > 0 and <= 65535)
        {
            host = text[..colon];
            port = explicitPort;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            throw new InvalidOperationException($"Couldn't find a PC named \"{host}\" on the network.");
        }

        var ordered = addresses
            .Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .Select(a => new IPEndPoint(a, port))
            .ToList();
        if (ordered.Count == 0) throw new InvalidOperationException($"Couldn't find a PC named \"{host}\" on the network.");
        return ordered;
    }

    // ---- Paired device management -----------------------------------------------------------

    public void ForgetDevice(string deviceId)
    {
        if (!_devices.Remove(deviceId)) return;
        var session = CurrentSession(deviceId);
        List<TransferBase> affected;
        lock (_gate)
        {
            _peerProblems.Remove(deviceId);
            _peerBeacons.Remove(deviceId);
            _connectStates.Remove(deviceId);
            affected = _transfers.Values.Where(t => t.PeerId == deviceId && !t.State.IsFinal()).ToList();
        }

        foreach (var transfer in affected) Finish(transfer, TransferState.Canceled, "The device was removed.", notifyPeer: true);
        session?.Close("The device was removed.");
        Log.Info($"Removed paired device {DeviceIdentity.FormatShortId(deviceId)}.");
        RaiseChanged();
    }

    public void SetAutoAccept(string deviceId, bool autoAccept)
    {
        _devices.SetAutoAccept(deviceId, autoAccept);
        RaiseChanged();
    }
}
