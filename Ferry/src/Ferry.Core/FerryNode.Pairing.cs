using System.Net;
using Ferry.Core.Protocol;
using Ferry.Core.Security;

namespace Ferry.Core;

public sealed partial class FerryNode
{
    static readonly TimeSpan PairingTimeout = TimeSpan.FromMinutes(2);
    static readonly TimeSpan PairingExchangeTimeout = TimeSpan.FromSeconds(15);

    // Anyone on the network can ask to pair, and new identities cost nothing, so incoming requests
    // are limited globally rather than per device: one at a time, at most three per two minutes,
    // and a quiet period after any request that was declined, canceled or timed out.
    const int MaxPairingPromptsPerWindow = 3;
    const long PairingPromptWindowMs = 120_000;
    const long QuietAfterDeclineMs = 20_000;
    const long PeerQuietAfterDeclineMs = 60_000;

    readonly List<PairingSession> _pairings = new();
    readonly Dictionary<string, long> _pairingCooldowns = new(StringComparer.Ordinal);
    readonly Queue<long> _recentPairingPrompts = new();
    long _pairingQuietUntil;

    public async Task<PairingSession> PairAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        IPEndPoint? endPoint;
        lock (_gate)
        {
            endPoint = _nearby.TryGetValue(deviceId, out var nearby) ? nearby.EndPoint : null;
            if (endPoint is null && _peerBeacons.TryGetValue(deviceId, out var beacon)) endPoint = beacon.EndPoint;
        }

        if (endPoint is null && _devices.Get(deviceId) is { } known)
        {
            foreach (var text in known.Endpoints)
            {
                if (IPEndPoint.TryParse(text, out var parsed))
                {
                    endPoint = parsed;
                    break;
                }
            }
        }

        if (endPoint is null)
            throw new InvalidOperationException("This device can't be reached from here. Start pairing from the other device instead.");

        var connection = await SecureConnection.ConnectAsync(endPoint, _identity, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
        try
        {
            if (connection.RemoteId != deviceId)
                throw new InvalidOperationException("A different device answered at that address. Refresh the list and try again.");

            await connection.SendAsync(MessageType.Hello, CreateHello(ConnectionKind.Pair, _devices.IsTrusted(deviceId)), FerryJson.Default.HelloMessage, cancellationToken)
                .ConfigureAwait(false);
            var ack = await connection.ReceiveAsync(MessageType.HelloAck, FerryJson.Default.HelloAckMessage, HandshakeTimeout, cancellationToken).ConfigureAwait(false);
            var name = CleanName(ack.Name);

            switch (ack.Error)
            {
                case null:
                    break;
                case HelloErrors.Busy:
                    throw new InvalidOperationException($"{name} isn't accepting pairing requests right now. Wait a moment and try again.");
                case HelloErrors.Incompatible:
                    throw new InvalidOperationException($"{name} runs a different version of Ferry. Update both devices to the same version.");
                default:
                    throw new InvalidOperationException($"{name} couldn't start pairing ({ack.Error}).");
            }

            // Commit-reveal: the responder has committed to its nonce; ours goes out before we see theirs.
            using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            var commit = await connection.ReceiveAsync(MessageType.PairCommit, FerryJson.Default.PairCommitMessage, PairingExchangeTimeout, exchange.Token)
                .ConfigureAwait(false);
            var commitment = DecodeBase64(commit.Commitment, 32);
            var initiatorNonce = PairingCode.CreateNonce();
            await connection.SendAsync(MessageType.PairNonce, new PairNonceMessage { Nonce = Convert.ToBase64String(initiatorNonce) },
                FerryJson.Default.PairNonceMessage, exchange.Token).ConfigureAwait(false);
            var reveal = await connection.ReceiveAsync(MessageType.PairNonce, FerryJson.Default.PairNonceMessage, PairingExchangeTimeout, exchange.Token)
                .ConfigureAwait(false);
            var responderNonce = DecodeBase64(reveal.Nonce, PairingCode.NonceSize);

            if (!PairingCode.VerifyCommitment(commitment, deviceId, _identity.Fingerprint, responderNonce))
            {
                Log.Warn($"Pairing with \"{name}\" at {endPoint} failed the commitment check.");
                throw new InvalidOperationException(
                    "The other device's pairing data didn't check out, so pairing was stopped. If this keeps happening, something on your network may be interfering.");
            }

            var code = PairingCode.Compute(_identity.Fingerprint, deviceId, initiatorNonce, responderNonce);
            var session = new PairingSession(deviceId, name, code, isIncoming: false, DescribeAddress(endPoint.Address));
            StartPairing(session, connection, endPoint);
            Log.Info($"Started pairing with \"{name}\" at {endPoint}.");
            return session;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    async Task<bool> AcceptPairingAsync(SecureConnection connection, string peerName, IPEndPoint? endPoint)
    {
        var peerId = connection.RemoteId;
        if (!TryReservePairingPrompt(peerId))
        {
            await SendAckAsync(connection, _devices.IsTrusted(peerId), HelloErrors.Busy).ConfigureAwait(false);
            return false;
        }

        await SendAckAsync(connection, _devices.IsTrusted(peerId), null).ConfigureAwait(false);

        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var responderNonce = PairingCode.CreateNonce();
        await connection.SendAsync(MessageType.PairCommit,
            new PairCommitMessage { Commitment = Convert.ToBase64String(PairingCode.Commit(_identity.Fingerprint, peerId, responderNonce)) },
            FerryJson.Default.PairCommitMessage, exchange.Token).ConfigureAwait(false);
        var initiator = await connection.ReceiveAsync(MessageType.PairNonce, FerryJson.Default.PairNonceMessage, PairingExchangeTimeout, exchange.Token)
            .ConfigureAwait(false);
        var initiatorNonce = DecodeBase64(initiator.Nonce, PairingCode.NonceSize);
        await connection.SendAsync(MessageType.PairNonce, new PairNonceMessage { Nonce = Convert.ToBase64String(responderNonce) },
            FerryJson.Default.PairNonceMessage, exchange.Token).ConfigureAwait(false);

        var code = PairingCode.Compute(peerId, _identity.Fingerprint, initiatorNonce, responderNonce);
        var session = new PairingSession(peerId, peerName, code, isIncoming: true, DescribeAddress(connection.RemoteEndPoint.Address));
        StartPairing(session, connection, endPoint);
        Log.Info($"\"{peerName}\" at {connection.RemoteEndPoint} asked to pair.");
        PairingRequested?.Invoke(this, session);
        return true;
    }

    bool TryReservePairingPrompt(string peerId)
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            while (_recentPairingPrompts.Count > 0 && now - _recentPairingPrompts.Peek() > PairingPromptWindowMs) _recentPairingPrompts.Dequeue();
            foreach (var (id, until) in _pairingCooldowns.ToArray())
            {
                if (now >= until) _pairingCooldowns.Remove(id);
            }

            var refused = _pairings.Any(p => p.IsIncoming && !p.IsFinished)
                          || now < _pairingQuietUntil
                          || _pairingCooldowns.ContainsKey(peerId)
                          || _recentPairingPrompts.Count >= MaxPairingPromptsPerWindow;
            if (refused) return false;

            _recentPairingPrompts.Enqueue(now);
            return true;
        }
    }

    static byte[] DecodeBase64(string? text, int expectedLength)
    {
        try
        {
            var bytes = Convert.FromBase64String(text ?? "");
            if (bytes.Length == expectedLength) return bytes;
        }
        catch (FormatException)
        {
        }

        throw new ProtocolException("Malformed pairing data.");
    }

    void StartPairing(PairingSession session, SecureConnection connection, IPEndPoint? endPoint)
    {
        var loop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        loop.CancelAfter(PairingTimeout);
        lock (_gate) _pairings.Add(session);

        session.LocalConfirmed = () => _ = SendQuietlyAsync(connection, MessageType.PairConfirm);
        session.LocalCanceled = () => _ = SendQuietlyAsync(connection, MessageType.PairCancel);
        session.StateChanged += (_, _) =>
        {
            if (!session.IsFinished) return;
            if (session.State == PairingState.Completed)
            {
                CompletePairing(session, endPoint);
            }
            else if (session.IsIncoming)
            {
                // Declined, canceled or timed out: stay quiet for a while before showing another request.
                var now = Environment.TickCount64;
                lock (_gate)
                {
                    _pairingCooldowns[session.PeerId] = now + PeerQuietAfterDeclineMs;
                    _pairingQuietUntil = now + QuietAfterDeclineMs;
                }
            }

            try
            {
                // Give the final message a moment to arrive, then close the connection.
                loop.CancelAfter(750);
            }
            catch (ObjectDisposedException)
            {
            }
        };

        _ = Task.Run(() => RunPairingLoopAsync(session, connection, loop));
    }

    async Task RunPairingLoopAsync(PairingSession session, SecureConnection connection, CancellationTokenSource loop)
    {
        try
        {
            while (true)
            {
                var frame = await connection.ReceiveAsync(loop.Token).ConfigureAwait(false);
                switch (frame.Type)
                {
                    case MessageType.PairConfirm:
                        session.OnRemoteConfirmed();
                        break;
                    case MessageType.PairCancel:
                        session.Fail(PairingState.Rejected, session.IsIncoming
                            ? $"{session.PeerName} canceled the pairing request."
                            : $"{session.PeerName} declined the pairing request.");
                        break;
                    case MessageType.Ping:
                        await connection.SendAsync(MessageType.Pong, EmptyMessage.Instance, FerryJson.Default.EmptyMessage, loop.Token).ConfigureAwait(false);
                        break;
                    default:
                        throw new ProtocolException($"Unexpected {frame.Type} message while pairing.");
                }
            }
        }
        catch (Exception) when (session.IsFinished)
        {
            // Expected: the connection closes once pairing is over.
        }
        catch (OperationCanceledException)
        {
            session.Fail(PairingState.Failed, "Pairing timed out. Start again when both devices are ready.");
        }
        catch (Exception ex)
        {
            Log.Info($"Pairing with \"{session.PeerName}\" was interrupted: {ex.Message}");
            session.Fail(PairingState.Failed, $"Lost the connection to {session.PeerName}.");
        }
        finally
        {
            connection.Dispose();
            lock (_gate) _pairings.Remove(session);
            loop.Dispose();
        }
    }

    void CompletePairing(PairingSession session, IPEndPoint? endPoint)
    {
        _devices.AddOrUpdate(session.PeerId, session.PeerName, endPoint);
        lock (_gate)
        {
            _peerProblems.Remove(session.PeerId);
            _nearby.Remove(session.PeerId);
            var state = GetConnectState(session.PeerId);
            state.Failures = 0;
            // The device that started pairing connects first; the other waits a moment to avoid a race.
            state.NextAttempt = Environment.TickCount64 + (session.IsIncoming ? 1500 : 0);
        }

        Log.Info($"Paired with \"{session.PeerName}\" ({DeviceIdentity.FormatShortId(session.PeerId)}).");
        RaiseChanged();
        _ = Task.Delay(300).ContinueWith(_ => RunConnectManager(), TaskScheduler.Default);
    }

    async Task SendQuietlyAsync(SecureConnection connection, MessageType type)
    {
        try
        {
            await connection.SendAsync(type, EmptyMessage.Instance, FerryJson.Default.EmptyMessage, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Info($"Couldn't send {type}: {ex.Message}");
        }
    }
}
