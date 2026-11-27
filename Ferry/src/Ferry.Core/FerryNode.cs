using System.Diagnostics;
using Ferry.Core.Engine;
using Ferry.Core.Net;
using Ferry.Core.Protocol;
using Ferry.Core.Security;
using Ferry.Core.Storage;

namespace Ferry.Core;

public sealed class FerryOptions
{
    /// <summary>Folder for identity, settings, paired devices and transfer state. Null keeps everything in memory.</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Use this identity instead of loading or creating one (tests).</summary>
    public DeviceIdentity? Identity { get; init; }

    /// <summary>Settings to start from when none are saved yet.</summary>
    public FerrySettings? InitialSettings { get; init; }

    /// <summary>Overrides the port from settings. 0 picks any free port.</summary>
    public int? ListenPort { get; init; }

    public bool EnableDiscovery { get; init; } = true;

    /// <summary>Only accept connections from this PC (used by tests).</summary>
    public bool LoopbackOnly { get; init; }

    /// <summary>Probe default gateways for Ferry. Finds the host from inside a NAT'ed virtual machine.</summary>
    public bool EnableGatewayProbe { get; init; } = true;

    /// <summary>The Ferry executable to offer to other PCs over HTTP, if this build can share itself.</summary>
    public string? InstallerPath { get; init; }
}

/// <summary>
/// The transfer engine: owns the network listener, discovery, sessions with paired devices and
/// every transfer. All public members are thread-safe.
/// </summary>
public sealed partial class FerryNode : IFerryService, IAsyncDisposable
{
    const int HistoryLength = 60;
    const int MaxFinishedTransfers = 300;

    readonly FerryOptions _options;
    readonly FerryPaths? _paths;
    readonly DeviceIdentity _identity;
    readonly bool _ownsIdentity;
    readonly DeviceStore _devices;
    readonly TransferStore _store;
    readonly object _gate = new();
    readonly CancellationTokenSource _cts = new();
    readonly Dictionary<string, PeerSession> _sessions = new(StringComparer.Ordinal);
    readonly Dictionary<Guid, TransferBase> _transfers = new();
    readonly Dictionary<string, Outbox> _outboxes = new(StringComparer.Ordinal);
    readonly ThroughputSample[] _history = new ThroughputSample[HistoryLength];
    int _historyHead;
    FerrySettings _settings;
    ConnectionListener? _listener;
    DiscoveryService? _discovery;
    IReadOnlyList<string> _cachedAddresses = [];
    long _addressesCachedAt = -1;
    long _totalReceived;
    long _totalSent;
    int _started;
    int _disposed;

    public FerryNode(FerryOptions options)
    {
        _options = options;
        if (options.DataDirectory is not null)
        {
            _paths = new FerryPaths(options.DataDirectory);
            _paths.EnsureCreated();
        }

        _identity = options.Identity ?? (_paths is not null ? DeviceIdentity.LoadOrCreate(_paths.IdentityFile) : DeviceIdentity.CreateEphemeral());
        _ownsIdentity = options.Identity is null;
        _settings = LoadSettings();
        _devices = new DeviceStore(_paths?.DevicesFile);
        _store = new TransferStore(_paths?.TransfersDirectory);
    }

    public string DeviceId => _identity.Fingerprint;

    public int ListenPort => _listener?.Port ?? 0;

    internal long TotalBytesSent => Interlocked.Read(ref _totalSent);

    internal long TotalBytesReceived => Interlocked.Read(ref _totalReceived);

    string DeviceName
    {
        get
        {
            lock (_gate) return _settings.DeviceName;
        }
    }

    public event EventHandler? Changed;

    public event EventHandler<PairingSession>? PairingRequested;

    public event EventHandler<TransferSnapshot>? OfferReceived;

    public event EventHandler<TransferSnapshot>? TransferFinished;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        LoadTransfers();
        _listener = ConnectionListener.Bind(_options.ListenPort ?? Settings.Port, _options.LoopbackOnly);
        _ = _listener.RunAsync(HandleInboundSocketAsync, _cts.Token);

        if (_options.EnableDiscovery)
        {
            _discovery = new DiscoveryService(_identity.Fingerprint, ProtocolInfo.DiscoveryPort, CreateBeacon);
            _discovery.BeaconReceived += OnBeacon;
            _discovery.Start();
        }

        _ = Task.Run(MaintenanceLoopAsync);
        Log.Info($"Ferry {ProtocolInfo.AppVersion} started as \"{DeviceName}\" ({_identity.ShortId}), listening on port {ListenPort}.");
    }

    // ---- Settings ---------------------------------------------------------------------------

    public FerrySettings Settings
    {
        get
        {
            lock (_gate) return _settings.Clone();
        }
    }

    FerrySettings LoadSettings()
    {
        var settings = (_paths is null ? null : JsonFile.Read(_paths.SettingsFile, FerryStorageJson.Default.FerrySettings))
                       ?? _options.InitialSettings?.Clone()
                       ?? new FerrySettings();
        settings.Normalize();
        SaveSettings(settings);
        return settings;
    }

    void SaveSettings(FerrySettings settings)
    {
        if (_paths is null) return;
        try
        {
            JsonFile.Write(_paths.SettingsFile, settings, FerryStorageJson.Default.FerrySettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Could not save settings.", ex);
        }
    }

    public void UpdateSettings(FerrySettings settings)
    {
        var next = settings.Clone();
        next.Normalize();
        FerrySettings previous;
        PeerSession[] sessions;
        lock (_gate)
        {
            previous = _settings;
            _settings = next;
            sessions = _sessions.Values.ToArray();
        }

        SaveSettings(next);
        if (previous.DeviceName != next.DeviceName)
        {
            foreach (var session in sessions)
                session.Post(MessageType.Info, new InfoMessage { Name = next.DeviceName }, FerryJson.Default.InfoMessage);
            _discovery?.Announce(query: false);
        }

        RaiseChanged();
    }

    // ---- Snapshots --------------------------------------------------------------------------

    public LocalDeviceInfo LocalDevice
    {
        get
        {
            var settings = Settings;
            var addresses = GetCachedAddresses();
            var port = _listener?.Port ?? settings.Port;
            var url = settings.ShareInstaller && _options.InstallerPath is not null && addresses.Count > 0
                ? $"http://{addresses[0]}:{port}/"
                : null;
            return new LocalDeviceInfo(_identity.Fingerprint, _identity.ShortId, settings.DeviceName, port, addresses, url);
        }
    }

    IReadOnlyList<string> GetCachedAddresses()
    {
        lock (_gate)
        {
            if (_addressesCachedAt >= 0 && Environment.TickCount64 - _addressesCachedAt < 5000) return _cachedAddresses;
        }

        var addresses = NetworkInfo.GetLocalAddresses().Select(a => a.ToString()).ToList();
        lock (_gate)
        {
            _cachedAddresses = addresses;
            _addressesCachedAt = Environment.TickCount64;
        }

        return addresses;
    }

    public IReadOnlyList<TransferSnapshot> GetTransfers()
    {
        lock (_gate) return _transfers.Values.Select(t => t.ToSnapshot()).ToList();
    }

    public IReadOnlyList<ThroughputSample> GetThroughputHistory()
    {
        var samples = new ThroughputSample[HistoryLength];
        lock (_gate)
        {
            for (int i = 0; i < HistoryLength; i++) samples[i] = _history[(_historyHead + i) % HistoryLength];
        }

        return samples;
    }

    void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log.Error("A change listener failed.", ex);
        }
    }

    // ---- Background work --------------------------------------------------------------------

    async Task MaintenanceLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        long lastReceived = 0, lastSent = 0;
        var lastSampleAt = Stopwatch.GetTimestamp();
        long nextGatewayProbe = Environment.TickCount64 + 1500;
        int tick = 0;

        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                tick++;
                try
                {
                    TransferBase[] live;
                    lock (_gate) live = _transfers.Values.Where(t => !t.State.IsFinal()).ToArray();
                    foreach (var transfer in live) transfer.Speed.Sample(transfer.BytesDone);

                    if (tick % 2 == 0)
                    {
                        var now = Stopwatch.GetTimestamp();
                        var seconds = Math.Max(0.001, Stopwatch.GetElapsedTime(lastSampleAt, now).TotalSeconds);
                        lastSampleAt = now;
                        var received = Interlocked.Read(ref _totalReceived);
                        var sent = Interlocked.Read(ref _totalSent);
                        var sample = new ThroughputSample((received - lastReceived) / seconds, (sent - lastSent) / seconds);
                        lastReceived = received;
                        lastSent = sent;
                        lock (_gate)
                        {
                            _history[_historyHead] = sample;
                            _historyHead = (_historyHead + 1) % HistoryLength;
                        }

                        RunConnectManager();
                        CheckFinishing(live);
                        ExpireNearby();
                    }

                    if (tick % 4 == 0) Checkpoint(live);

                    if (_options.EnableGatewayProbe && Environment.TickCount64 >= nextGatewayProbe)
                    {
                        nextGatewayProbe = Environment.TickCount64 + 15_000;
                        if (!HasAnySession()) _ = ProbeGatewaysAsync();
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("Background maintenance failed.", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    void Checkpoint(IEnumerable<TransferBase> live)
    {
        foreach (var transfer in live)
        {
            var dirty = transfer is IncomingTransfer incoming ? incoming.TakeDirty() : transfer.BytesDone != transfer.LastSavedBytes;
            if (dirty) Save(transfer);
        }
    }

    void Save(TransferBase transfer)
    {
        transfer.LastSavedBytes = transfer.BytesDone;
        _store.SaveRecord(transfer.ToRecord());
    }

    // ---- Shutdown ---------------------------------------------------------------------------

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _discovery?.Dispose();
        _listener?.Dispose();

        PeerSession[] sessions;
        PairingSession[] pairings;
        TransferBase[] live;
        lock (_gate)
        {
            sessions = _sessions.Values.ToArray();
            pairings = _pairings.ToArray();
            live = _transfers.Values.Where(t => !t.State.IsFinal()).ToArray();
        }

        foreach (var session in sessions) session.Close("Ferry is shutting down.");
        foreach (var pairing in pairings) pairing.Fail(PairingState.Failed, "Ferry is shutting down.");

        // Let in-flight disk writes settle before persisting final resume state.
        await Task.Delay(100).ConfigureAwait(false);
        foreach (var transfer in live)
        {
            if (transfer is IncomingTransfer incoming && !incoming.IsFinalizing) incoming.CloseFiles();
            if (transfer is OutgoingTransfer outgoing) outgoing.DisposeFiles();
            Save(transfer);
        }

        if (_ownsIdentity) _identity.Dispose();
        Log.Info("Ferry stopped.");
    }
}
