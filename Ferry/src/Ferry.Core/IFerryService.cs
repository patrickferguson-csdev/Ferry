namespace Ferry.Core;

/// <summary>Everything the user interface needs from the transfer engine.</summary>
public interface IFerryService
{
    LocalDeviceInfo LocalDevice { get; }

    FerrySettings Settings { get; }

    void UpdateSettings(FerrySettings settings);

    IReadOnlyList<TransferSnapshot> GetTransfers();

    IReadOnlyList<DeviceSnapshot> GetDevices();

    /// <summary>One sample per second for the last minute, oldest first.</summary>
    IReadOnlyList<ThroughputSample> GetThroughputHistory();

    /// <summary>Something changed (devices, transfer list, states). Raised on a background thread.</summary>
    event EventHandler? Changed;

    /// <summary>Another device wants to pair. Raised on a background thread.</summary>
    event EventHandler<PairingSession>? PairingRequested;

    /// <summary>A device offered files that need your approval. Raised on a background thread.</summary>
    event EventHandler<TransferSnapshot>? OfferReceived;

    /// <summary>A transfer completed, failed, was declined or canceled. Raised on a background thread.</summary>
    event EventHandler<TransferSnapshot>? TransferFinished;

    Task<PairingSession> PairAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>Looks for Ferry at an IP address or host name (optionally with :port).</summary>
    Task<DeviceSnapshot> ConnectToAddressAsync(string address, CancellationToken cancellationToken = default);

    void Rescan();

    void ForgetDevice(string deviceId);

    void SetAutoAccept(string deviceId, bool autoAccept);

    Task<Guid> SendAsync(string deviceId, IReadOnlyList<string> paths, CancellationToken cancellationToken = default);

    void AcceptTransfer(Guid id);

    void DeclineTransfer(Guid id);

    void PauseTransfer(Guid id);

    void ResumeTransfer(Guid id);

    void CancelTransfer(Guid id);

    void RemoveTransfer(Guid id);

    void ClearFinishedTransfers();
}
