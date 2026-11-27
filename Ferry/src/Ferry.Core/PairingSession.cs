using Ferry.Core.Security;

namespace Ferry.Core;

/// <summary>
/// One pairing attempt. Both devices show the same six-digit code; pairing completes once the
/// people at both devices confirm the codes match.
/// </summary>
public sealed class PairingSession
{
    readonly object _gate = new();
    bool _localConfirmed;
    bool _remoteConfirmed;

    public PairingSession(string peerId, string peerName, string code, bool isIncoming, string? peerAddress = null)
    {
        PeerId = peerId;
        PeerName = peerName;
        Code = code;
        IsIncoming = isIncoming;
        PeerAddress = peerAddress;
    }

    public string PeerId { get; }

    public string PeerName { get; }

    /// <summary>Where the other device connected from, so you can tell a request is really from it.</summary>
    public string? PeerAddress { get; }

    public string Code { get; }

    public string FormattedCode => PairingCode.Format(Code);

    /// <summary>The other device started this pairing.</summary>
    public bool IsIncoming { get; }

    public PairingState State { get; private set; } = PairingState.WaitingForConfirmation;

    public string? Message { get; private set; }

    public bool IsFinished => State is PairingState.Completed or PairingState.Rejected or PairingState.Failed;

    public bool RemoteConfirmed
    {
        get
        {
            lock (_gate) return _remoteConfirmed;
        }
    }

    public event EventHandler? StateChanged;

    internal Action? LocalConfirmed { get; set; }

    internal Action? LocalCanceled { get; set; }

    public void Confirm()
    {
        lock (_gate)
        {
            if (State != PairingState.WaitingForConfirmation) return;
            _localConfirmed = true;
            State = _remoteConfirmed ? PairingState.Completed : PairingState.WaitingForPeer;
        }

        LocalConfirmed?.Invoke();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (IsFinished) return;
            State = PairingState.Rejected;
            Message = "Pairing was canceled.";
        }

        LocalCanceled?.Invoke();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void OnRemoteConfirmed()
    {
        lock (_gate)
        {
            if (IsFinished || _remoteConfirmed) return;
            _remoteConfirmed = true;
            if (_localConfirmed) State = PairingState.Completed;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void Fail(PairingState state, string message)
    {
        lock (_gate)
        {
            if (IsFinished) return;
            State = state;
            Message = message;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
