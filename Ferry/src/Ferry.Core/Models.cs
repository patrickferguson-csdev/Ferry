namespace Ferry.Core;

public enum TransferDirection
{
    Outgoing,
    Incoming,
}

public enum TransferState
{
    /// <summary>Incoming: waiting for you to accept or decline.</summary>
    AwaitingApproval,

    /// <summary>Outgoing: waiting for the other device to accept.</summary>
    AwaitingAcceptance,

    /// <summary>The other device is offline. The transfer resumes automatically when it reconnects.</summary>
    WaitingForDevice,

    Transferring,

    Paused,

    /// <summary>All data has been sent or received and is being verified and moved into place.</summary>
    Finishing,

    Completed,
    Declined,
    Canceled,
    Failed,
}

public static class TransferStateExtensions
{
    public static bool IsFinal(this TransferState state) =>
        state is TransferState.Completed or TransferState.Declined or TransferState.Canceled or TransferState.Failed;
}

public sealed record TransferSnapshot(
    Guid Id,
    TransferDirection Direction,
    TransferState State,
    string Name,
    bool IsFolder,
    int FileCount,
    string PeerId,
    string PeerName,
    long TotalBytes,
    long BytesDone,
    double BytesPerSecond,
    TimeSpan? TimeRemaining,
    string? Error,
    string? LocalPath,
    bool PausedByPeer,
    DateTime CreatedUtc,
    DateTime? FinishedUtc);

public sealed record DeviceSnapshot(
    string Id,
    string Name,
    bool IsPaired,
    bool IsOnline,
    string? Address,
    DateTime? LastSeenUtc,
    bool AutoAccept,
    bool CanPair,
    string? Problem);

public sealed record LocalDeviceInfo(
    string Id,
    string ShortId,
    string Name,
    int Port,
    IReadOnlyList<string> Addresses,
    string? InstallerUrl);

public readonly record struct ThroughputSample(double DownloadBytesPerSecond, double UploadBytesPerSecond);

public enum PairingState
{
    WaitingForConfirmation,
    WaitingForPeer,
    Completed,
    Rejected,
    Failed,
}
