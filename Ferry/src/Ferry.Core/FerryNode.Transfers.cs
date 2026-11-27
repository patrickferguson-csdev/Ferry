using Ferry.Core.Engine;
using Ferry.Core.Protocol;
using Ferry.Core.Storage;
using Ferry.Core.Transfers;

namespace Ferry.Core;

public sealed partial class FerryNode
{
    const int MaxUnfinishedIncomingPerDevice = 32;

    internal Outbox GetOutbox(string peerId)
    {
        lock (_gate)
        {
            if (!_outboxes.TryGetValue(peerId, out var outbox))
            {
                outbox = new Outbox();
                _outboxes[peerId] = outbox;
            }

            return outbox;
        }
    }

    TransferBase? FindTransfer(Guid id, string? peerId = null)
    {
        lock (_gate)
        {
            return _transfers.TryGetValue(id, out var transfer) && (peerId is null || transfer.PeerId == peerId) ? transfer : null;
        }
    }

    // ---- Restoring after a restart ----------------------------------------------------------

    void LoadTransfers()
    {
        var finished = new List<TransferBase>();
        foreach (var record in _store.LoadRecords())
        {
            try
            {
                var transfer = Restore(record);
                lock (_gate) _transfers[record.Id] = transfer;
                if (transfer.State.IsFinal()) finished.Add(transfer);
            }
            catch (Exception ex)
            {
                Log.Error($"Couldn't restore transfer \"{record.Name}\".", ex);
            }
        }

        // Keep the history list bounded.
        foreach (var old in finished.OrderByDescending(t => t.FinishedUtc ?? t.CreatedUtc).Skip(MaxFinishedTransfers))
        {
            lock (_gate) _transfers.Remove(old.Id);
            _store.Delete(old.Id);
        }
    }

    TransferBase Restore(TransferRecord record)
    {
        if (record.State.IsFinal()) return new FinishedTransfer(record);

        var payload = _store.LoadPayload(record.Id);
        if (payload is null || payload.Manifest.Id != record.Id ||
            (record.Direction == TransferDirection.Outgoing && payload.Sources?.Count != payload.Manifest.Files.Count))
        {
            record.State = TransferState.Failed;
            record.Error = "Ferry couldn't restore this transfer after restarting.";
            record.FinishedUtc = DateTime.UtcNow;
            _store.SaveRecord(record);
            _store.DeletePayload(record.Id);
            return new FinishedTransfer(record);
        }

        if (record.Direction == TransferDirection.Outgoing)
        {
            var outgoing = new OutgoingTransfer(payload.Manifest, payload.Sources!.ToArray(), record.PeerId, record.PeerName, record.LocalPath, record.CreatedUtc)
            {
                Paused = record.Paused,
                PausedByPeer = record.PausedByPeer,
            };
            outgoing.SetBytes(record.BytesDone);
            outgoing.State = record.Paused ? TransferState.Paused : TransferState.WaitingForDevice;
            GetOutbox(outgoing.PeerId).Add(outgoing);
            return outgoing;
        }

        byte[]? have = null;
        try
        {
            have = Bitfield.Decode(record.Have, payload.Manifest.PieceCount);
        }
        catch (ProtocolException)
        {
            Log.Warn($"Resume data for \"{record.Name}\" was unreadable; it will start over.");
        }

        var incoming = new IncomingTransfer(payload.Manifest, record.PeerId, record.PeerName, record.DownloadDirectory ?? Settings.DownloadDirectory, record.CreatedUtc, have)
        {
            Paused = record.Paused,
            PausedByPeer = record.PausedByPeer,
        };
        if (record.StagingDirectory is not null) incoming.StagingDirectory = record.StagingDirectory;
        incoming.State = record.State == TransferState.AwaitingApproval
            ? TransferState.AwaitingApproval
            : record.Paused ? TransferState.Paused : TransferState.WaitingForDevice;
        return incoming;
    }

    // ---- Sending ----------------------------------------------------------------------------

    public async Task<Guid> SendAsync(string deviceId, IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        var device = _devices.Get(deviceId) ?? throw new InvalidOperationException("That device isn't paired anymore.");
        var (manifest, sources) = await Task.Run(() => ManifestBuilder.Build(paths, cancellationToken), cancellationToken).ConfigureAwait(false);

        var transfer = new OutgoingTransfer(manifest, sources, deviceId, device.Name, Path.GetFullPath(paths[0]), DateTime.UtcNow)
        {
            SourcesVerified = true,
        };
        _store.SavePayload(manifest.Id, new TransferPayload { Manifest = manifest, Sources = sources.ToList() });

        PeerSession? session;
        lock (_gate)
        {
            session = _sessions.TryGetValue(deviceId, out var current) && !current.IsClosed ? current : null;
            transfer.State = session is null ? TransferState.WaitingForDevice : TransferState.AwaitingAcceptance;
            _transfers[transfer.Id] = transfer;
        }

        GetOutbox(deviceId).Add(transfer);
        Save(transfer);
        session?.Post(MessageType.Offer, new OfferMessage { Manifest = manifest }, FerryJson.Default.OfferMessage);
        Log.Info($"Sending \"{manifest.Name}\" ({manifest.Files.Count:N0} files, {Formatting.Bytes(manifest.TotalSize)}) to \"{device.Name}\".");
        RaiseChanged();
        return transfer.Id;
    }

    /// <summary>Re-offers unfinished outgoing transfers when a device (re)connects.</summary>
    void ResumeTransfersWith(PeerSession session)
    {
        List<TransferBase> related;
        lock (_gate) related = _transfers.Values.Where(t => t.PeerId == session.PeerId && !t.State.IsFinal()).ToList();

        foreach (var transfer in related)
        {
            transfer.PeerName = session.PeerName;
            if (transfer is not OutgoingTransfer outgoing) continue;

            if (!outgoing.SourcesVerified)
            {
                var problem = outgoing.VerifySources();
                if (problem is not null)
                {
                    Finish(outgoing, TransferState.Failed, problem, notifyPeer: true);
                    continue;
                }

                outgoing.SourcesVerified = true;
            }

            lock (_gate)
            {
                if (outgoing.State == TransferState.WaitingForDevice) outgoing.State = TransferState.AwaitingAcceptance;
            }

            session.Post(MessageType.Offer, new OfferMessage { Manifest = outgoing.Manifest, Paused = outgoing.Paused }, FerryJson.Default.OfferMessage);
        }
    }

    /// <summary>A device went offline: park its transfers until it's back.</summary>
    void SuspendTransfersWith(string peerId)
    {
        List<TransferBase> affected;
        lock (_gate)
        {
            affected = _transfers.Values.Where(t => t.PeerId == peerId && !t.State.IsFinal()).ToList();
            foreach (var transfer in affected)
            {
                if (transfer is OutgoingTransfer outgoing) outgoing.AcceptedInSession = false;
                if (transfer is IncomingTransfer { IsFinalizing: true }) continue;
                if (transfer.State is TransferState.Transferring or TransferState.Finishing or TransferState.AwaitingAcceptance)
                    transfer.State = TransferState.WaitingForDevice;
            }
        }

        foreach (var transfer in affected)
        {
            switch (transfer)
            {
                case OutgoingTransfer outgoing:
                    outgoing.CloseFiles();
                    break;
                case IncomingTransfer { IsFinalizing: false } incoming:
                    incoming.CloseFiles();
                    break;
            }

            Save(transfer);
        }
    }

    // ---- Control messages -------------------------------------------------------------------

    internal async Task HandleControlMessageAsync(PeerSession session, ControlFrame frame)
    {
        switch (frame.Type)
        {
            case MessageType.Info:
                OnInfo(session, Wire.Parse(frame, FerryJson.Default.InfoMessage));
                break;
            case MessageType.Offer:
                await OnOfferAsync(session, Wire.Parse(frame, FerryJson.Default.OfferMessage)).ConfigureAwait(false);
                break;
            case MessageType.Accept:
                OnAccept(session, Wire.Parse(frame, FerryJson.Default.AcceptMessage));
                break;
            case MessageType.Have:
                OnHave(session, Wire.Parse(frame, FerryJson.Default.HaveMessage));
                break;
            case MessageType.HaveRequest:
                OnHaveRequest(session, Wire.Parse(frame, FerryJson.Default.TransferEventMessage));
                break;
            case MessageType.PieceRejected:
                OnPieceRejected(session, Wire.Parse(frame, FerryJson.Default.PieceRejectedMessage));
                break;
            case MessageType.Decline:
            case MessageType.Cancel:
            case MessageType.Failed:
            case MessageType.Complete:
            case MessageType.Pause:
            case MessageType.Resume:
                OnTransferEvent(session, frame.Type, Wire.Parse(frame, FerryJson.Default.TransferEventMessage));
                break;
            default:
                Log.Info($"Ignoring unknown message {(int)frame.Type} from \"{session.PeerName}\".");
                break;
        }
    }

    void OnInfo(PeerSession session, InfoMessage message)
    {
        var name = CleanName(message.Name);
        session.PeerName = name;
        _devices.SetName(session.PeerId, name);
        lock (_gate)
        {
            foreach (var transfer in _transfers.Values)
            {
                if (transfer.PeerId == session.PeerId && !transfer.State.IsFinal()) transfer.PeerName = name;
            }
        }

        RaiseChanged();
    }

    async Task OnOfferAsync(PeerSession session, OfferMessage offer)
    {
        var manifest = offer.Manifest;
        var problem = ManifestValidator.Validate(manifest);
        if (problem is not null)
        {
            Log.Warn($"Rejected an invalid offer from \"{session.PeerName}\": {problem}");
            session.Post(MessageType.Failed, new TransferEventMessage { TransferId = manifest.Id, Reason = problem }, FerryJson.Default.TransferEventMessage);
            return;
        }

        var existing = FindTransfer(manifest.Id);
        if (existing is not null)
        {
            await OnRepeatedOfferAsync(session, existing, offer).ConfigureAwait(false);
            return;
        }

        // Even a paired device gets a limit, in case it's compromised and floods this PC with offers.
        int pending;
        lock (_gate)
        {
            pending = _transfers.Values.Count(t => t.PeerId == session.PeerId && t.Direction == TransferDirection.Incoming && !t.State.IsFinal());
        }

        if (pending >= MaxUnfinishedIncomingPerDevice)
        {
            session.Post(MessageType.Failed, new TransferEventMessage
            {
                TransferId = manifest.Id,
                Reason = "Too many transfers from this device are still waiting or in progress. Finish or cancel some first.",
            }, FerryJson.Default.TransferEventMessage);
            return;
        }

        var transfer = new IncomingTransfer(manifest, session.PeerId, session.PeerName, Settings.DownloadDirectory, DateTime.UtcNow, have: null)
        {
            State = TransferState.AwaitingApproval,
            Paused = offer.Paused,
            PausedByPeer = offer.Paused,
        };

        _store.SavePayload(manifest.Id, new TransferPayload { Manifest = manifest });
        lock (_gate) _transfers[manifest.Id] = transfer;
        Save(transfer);
        Log.Info($"\"{session.PeerName}\" is sending \"{transfer.Name}\" ({manifest.Files.Count:N0} files, {Formatting.Bytes(manifest.TotalSize)}).");

        if (_devices.Get(session.PeerId)?.AutoAccept == true)
        {
            transfer.TryMarkAcceptRequested();
            await AcceptIncomingAsync(transfer, session).ConfigureAwait(false);
        }
        else
        {
            RaiseChanged();
            OfferReceived?.Invoke(this, transfer.ToSnapshot());
        }
    }

    /// <summary>The sender re-offered a transfer we already know: answer so it can resume or wrap up.</summary>
    async Task OnRepeatedOfferAsync(PeerSession session, TransferBase existing, OfferMessage offer)
    {
        var id = existing.Id;
        if (existing.PeerId != session.PeerId || existing.Direction != TransferDirection.Incoming)
        {
            session.Post(MessageType.Failed, new TransferEventMessage { TransferId = id, Reason = "Transfer id conflict." }, FerryJson.Default.TransferEventMessage);
            return;
        }

        switch (existing.State)
        {
            case TransferState.Completed:
                session.Post(MessageType.Complete, new TransferEventMessage { TransferId = id }, FerryJson.Default.TransferEventMessage);
                return;
            case TransferState.Declined:
                session.Post(MessageType.Decline, new TransferEventMessage { TransferId = id }, FerryJson.Default.TransferEventMessage);
                return;
            case TransferState.Canceled:
                session.Post(MessageType.Cancel, new TransferEventMessage { TransferId = id }, FerryJson.Default.TransferEventMessage);
                return;
            case TransferState.Failed:
                session.Post(MessageType.Failed, new TransferEventMessage { TransferId = id, Reason = existing.Error }, FerryJson.Default.TransferEventMessage);
                return;
            case TransferState.AwaitingApproval:
                return;
        }

        if (existing is not IncomingTransfer incoming || incoming.IsFinalizing) return;
        if (offer.Paused && !incoming.Paused)
        {
            incoming.Paused = true;
            incoming.PausedByPeer = true;
        }

        await AcceptIncomingAsync(incoming, session).ConfigureAwait(false);
    }

    async Task AcceptIncomingAsync(IncomingTransfer transfer, PeerSession? session)
    {
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(transfer.DownloadDirectory);
                EnsureFreeSpace(transfer);
                transfer.Prepare();
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            var reason = ex is UnauthorizedAccessException
                ? $"Ferry isn't allowed to save files in {transfer.DownloadDirectory}."
                : ex.Message;
            Finish(transfer, TransferState.Failed, reason, notifyPeer: true);
            return;
        }

        session ??= CurrentSession(transfer.PeerId);
        lock (_gate)
        {
            if (transfer.State.IsFinal()) return;
            transfer.State = transfer.Paused ? TransferState.Paused : session is null ? TransferState.WaitingForDevice : TransferState.Transferring;
        }

        transfer.Speed.Reset();
        Save(transfer);
        session?.Post(MessageType.Accept, new AcceptMessage
        {
            TransferId = transfer.Id,
            Have = Convert.ToBase64String(transfer.GetHaveBitfield()),
            Paused = transfer.Paused,
        }, FerryJson.Default.AcceptMessage);
        RaiseChanged();

        if (transfer.HasAllPieces) BeginFinalize(transfer);
    }

    static void EnsureFreeSpace(IncomingTransfer transfer)
    {
        DriveInfo drive;
        try
        {
            var root = Path.GetPathRoot(transfer.DownloadDirectory);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return;
            drive = new DriveInfo(root);
            if (!drive.IsReady) return;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return;
        }

        var needed = transfer.TotalBytes - transfer.BytesDone;
        if (drive.AvailableFreeSpace < needed)
        {
            throw new IOException($"Not enough free space on {drive.Name.TrimEnd('\\')}: the transfer needs {Formatting.Bytes(needed)} " +
                                  $"but only {Formatting.Bytes(drive.AvailableFreeSpace)} is free.");
        }
    }

    OutgoingTransfer? FindOutgoing(PeerSession session, Guid id)
    {
        var transfer = FindTransfer(id, session.PeerId);
        if (transfer is OutgoingTransfer outgoing) return outgoing;

        // We don't have it (anymore): make sure the other side stops waiting for it.
        if (transfer is null || transfer.State is TransferState.Canceled or TransferState.Failed or TransferState.Declined)
            session.Post(MessageType.Cancel, new TransferEventMessage { TransferId = id }, FerryJson.Default.TransferEventMessage);
        return null;
    }

    void OnAccept(PeerSession session, AcceptMessage message)
    {
        var transfer = FindOutgoing(session, message.TransferId);
        if (transfer is null || transfer.State.IsFinal()) return;

        byte[] have;
        try
        {
            have = Bitfield.Decode(message.Have, transfer.Map.PieceCount);
        }
        catch (ProtocolException ex)
        {
            Finish(transfer, TransferState.Failed, ex.Message, notifyPeer: true);
            return;
        }

        transfer.ApplyHave(have);
        lock (_gate)
        {
            if (transfer.State.IsFinal()) return;
            transfer.AcceptedInSession = true;
            if (message.Paused && !transfer.Paused)
            {
                transfer.Paused = true;
                transfer.PausedByPeer = true;
            }

            transfer.State = transfer.Paused ? TransferState.Paused : TransferState.Transferring;
            transfer.FinishingSince = 0;
        }

        Log.Info($"\"{session.PeerName}\" accepted \"{transfer.Name}\" ({transfer.RemainingPieces:N0} of {transfer.Map.PieceCount:N0} pieces to send).");
        GetOutbox(transfer.PeerId).Pulse();
        Save(transfer);
        RaiseChanged();
        CheckDrained(transfer, session);
    }

    void OnHave(PeerSession session, HaveMessage message)
    {
        var transfer = FindOutgoing(session, message.TransferId);
        if (transfer is null || transfer.State != TransferState.Finishing) return;

        byte[] have;
        try
        {
            have = Bitfield.Decode(message.Have, transfer.Map.PieceCount);
        }
        catch (ProtocolException ex)
        {
            Finish(transfer, TransferState.Failed, ex.Message, notifyPeer: true);
            return;
        }

        var missing = transfer.ResendConfirmedMissing(have);
        if (missing == 0) return;

        lock (_gate)
        {
            if (transfer.State != TransferState.Finishing) return;
            transfer.State = transfer.Paused ? TransferState.Paused : TransferState.Transferring;
        }

        Log.Info($"Re-sending {missing:N0} pieces of \"{transfer.Name}\" that didn't arrive.");
        GetOutbox(transfer.PeerId).Pulse();
        RaiseChanged();
    }

    void OnHaveRequest(PeerSession session, TransferEventMessage message)
    {
        var transfer = FindTransfer(message.TransferId, session.PeerId);
        if (transfer is null)
        {
            session.Post(MessageType.Failed, new TransferEventMessage { TransferId = message.TransferId, Reason = "The transfer is no longer on this device." },
                FerryJson.Default.TransferEventMessage);
            return;
        }

        switch (transfer.State)
        {
            case TransferState.Completed:
                session.Post(MessageType.Complete, new TransferEventMessage { TransferId = transfer.Id }, FerryJson.Default.TransferEventMessage);
                break;
            case TransferState.Canceled:
            case TransferState.Declined:
                session.Post(MessageType.Cancel, new TransferEventMessage { TransferId = transfer.Id }, FerryJson.Default.TransferEventMessage);
                break;
            case TransferState.Failed:
                session.Post(MessageType.Failed, new TransferEventMessage { TransferId = transfer.Id, Reason = transfer.Error }, FerryJson.Default.TransferEventMessage);
                break;
            default:
                if (transfer is IncomingTransfer incoming)
                {
                    session.Post(MessageType.Have, new HaveMessage { TransferId = incoming.Id, Have = Convert.ToBase64String(incoming.GetHaveBitfield()) },
                        FerryJson.Default.HaveMessage);
                }

                break;
        }
    }

    void OnPieceRejected(PeerSession session, PieceRejectedMessage message)
    {
        if (FindTransfer(message.TransferId, session.PeerId) is not OutgoingTransfer transfer || transfer.State.IsFinal()) return;
        if (message.Piece < 0 || message.Piece >= transfer.Map.PieceCount) return;

        Log.Warn($"\"{session.PeerName}\" rejected piece {message.Piece} of \"{transfer.Name}\" (checksum mismatch); re-sending.");
        transfer.PieceRejected(message.Piece);
        lock (_gate)
        {
            if (transfer.State == TransferState.Finishing) transfer.State = TransferState.Transferring;
        }

        GetOutbox(transfer.PeerId).Pulse();
    }

    void OnTransferEvent(PeerSession session, MessageType type, TransferEventMessage message)
    {
        var transfer = FindTransfer(message.TransferId, session.PeerId);
        if (transfer is null || transfer.State.IsFinal()) return;
        var peer = session.PeerName;

        switch (type)
        {
            case MessageType.Decline when transfer.Direction == TransferDirection.Outgoing:
                Finish(transfer, TransferState.Declined, $"{peer} declined the transfer.", notifyPeer: false);
                break;
            case MessageType.Cancel:
                Finish(transfer, TransferState.Canceled, $"Canceled on {peer}.", notifyPeer: false);
                break;
            case MessageType.Failed:
                var reason = TextSafety.Clean(message.Reason, 300);
                if (reason.Length == 0) reason = "Something went wrong.";
                Finish(transfer, TransferState.Failed, $"{peer}: {reason}", notifyPeer: false);
                break;
            case MessageType.Complete when transfer is OutgoingTransfer outgoing:
                Finish(outgoing, TransferState.Completed, null, notifyPeer: false);
                break;
            case MessageType.Pause:
                SetPaused(transfer, paused: true, byPeer: true);
                break;
            case MessageType.Resume:
                SetPaused(transfer, paused: false, byPeer: true);
                break;
        }
    }

    // ---- Data -------------------------------------------------------------------------------

    internal async Task HandlePieceAsync(PeerSession session, Guid transferId, long piece, UInt128 hash, ReadOnlyMemory<byte> data, List<PieceSegment> segments)
    {
        if (FindTransfer(transferId, session.PeerId) is not IncomingTransfer transfer) return;
        if (transfer.State is not (TransferState.Transferring or TransferState.Paused or TransferState.WaitingForDevice)) return;

        PieceWriteResult result;
        try
        {
            result = await transfer.WritePieceAsync(piece, data, hash, segments, session.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Finish(transfer, TransferState.Failed, DescribeWriteError(ex), notifyPeer: true);
            return;
        }

        switch (result)
        {
            case PieceWriteResult.Written:
                Interlocked.Add(ref _totalReceived, data.Length);
                if (transfer.HasAllPieces) BeginFinalize(transfer);
                break;
            case PieceWriteResult.HashMismatch:
                Log.Warn($"Piece {piece} of \"{transfer.Name}\" failed verification; asking for it again.");
                session.Post(MessageType.PieceRejected, new PieceRejectedMessage { TransferId = transferId, Piece = piece }, FerryJson.Default.PieceRejectedMessage);
                break;
        }
    }

    static string DescribeWriteError(Exception ex)
    {
        const int ErrorDiskFull = unchecked((int)0x80070070);
        const int ErrorHandleDiskFull = unchecked((int)0x80070027);
        if (ex.HResult is ErrorDiskFull or ErrorHandleDiskFull) return "The disk is full.";
        if (ex is UnauthorizedAccessException) return "Ferry isn't allowed to write to the download folder.";
        return $"Couldn't write the received data: {ex.Message}";
    }

    internal void OnPieceSent(PeerSession session, OutgoingTransfer transfer, int length)
    {
        Interlocked.Add(ref _totalSent, length);
        CheckDrained(transfer, session);
    }

    internal void OnSourceReadFailed(OutgoingTransfer transfer, Exception ex)
    {
        var message = ex switch
        {
            UnauthorizedAccessException => "Ferry isn't allowed to read one of the files.",
            IOException { HResult: unchecked((int)0x80070020) } => "One of the files is locked by another program.",
            _ => ex.Message,
        };
        Finish(transfer, TransferState.Failed, message, notifyPeer: true);
    }

    /// <summary>Everything has been sent: ask the receiver which pieces, if any, are still missing.</summary>
    void CheckDrained(OutgoingTransfer transfer, PeerSession? session)
    {
        if (!transfer.IsDrained) return;
        lock (_gate)
        {
            if (transfer.State != TransferState.Transferring) return;
            transfer.State = TransferState.Finishing;
            transfer.FinishingSince = Environment.TickCount64;
        }

        (session ?? CurrentSession(transfer.PeerId))?.Post(MessageType.HaveRequest, new TransferEventMessage { TransferId = transfer.Id },
            FerryJson.Default.TransferEventMessage);
        RaiseChanged();
    }

    void CheckFinishing(IEnumerable<TransferBase> live)
    {
        var now = Environment.TickCount64;
        foreach (var transfer in live.OfType<OutgoingTransfer>())
        {
            if (transfer.State != TransferState.Finishing || now - transfer.FinishingSince < 8000) continue;
            transfer.FinishingSince = now;
            CurrentSession(transfer.PeerId)?.Post(MessageType.HaveRequest, new TransferEventMessage { TransferId = transfer.Id },
                FerryJson.Default.TransferEventMessage);
        }
    }

    void BeginFinalize(IncomingTransfer transfer)
    {
        if (!transfer.TryBeginFinalize()) return;
        lock (_gate)
        {
            if (transfer.State.IsFinal()) return;
            transfer.State = TransferState.Finishing;
        }

        RaiseChanged();
        _ = Task.Run(() =>
        {
            try
            {
                transfer.FinalizeFiles(markAsDownloaded: Settings.MarkReceivedFiles);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error($"Couldn't finish \"{transfer.Name}\".", ex);
                Finish(transfer, TransferState.Failed, $"Couldn't finish saving the files: {ex.Message}", notifyPeer: true);
                return;
            }

            Finish(transfer, TransferState.Completed, null, notifyPeer: false);
            CurrentSession(transfer.PeerId)?.Post(MessageType.Complete, new TransferEventMessage { TransferId = transfer.Id }, FerryJson.Default.TransferEventMessage);
        });
    }

    /// <summary>Moves a transfer to a final state, cleans up, and tells the other device if asked.</summary>
    void Finish(TransferBase transfer, TransferState state, string? error, bool notifyPeer)
    {
        lock (_gate)
        {
            if (transfer.State.IsFinal()) return;
            transfer.State = state;
            transfer.Error = error;
            transfer.FinishedUtc = DateTime.UtcNow;
            transfer.Paused = false;
        }

        switch (transfer)
        {
            case OutgoingTransfer outgoing:
                GetOutbox(outgoing.PeerId).Remove(outgoing);
                outgoing.DisposeFiles();
                break;
            case IncomingTransfer incoming when state != TransferState.Completed:
                _ = Task.Run(incoming.DeletePartialData);
                break;
        }

        _store.DeletePayload(transfer.Id);
        Save(transfer);

        if (notifyPeer)
        {
            var type = state switch
            {
                TransferState.Declined => MessageType.Decline,
                TransferState.Failed => MessageType.Failed,
                _ => MessageType.Cancel,
            };
            CurrentSession(transfer.PeerId)?.Post(type, new TransferEventMessage { TransferId = transfer.Id, Reason = error }, FerryJson.Default.TransferEventMessage);
        }

        var verb = transfer.Direction == TransferDirection.Outgoing ? "Sending" : "Receiving";
        Log.Info($"{verb} \"{transfer.Name}\" ended: {state}{(error is null ? "" : $" ({error})")}.");
        RaiseChanged();
        try
        {
            TransferFinished?.Invoke(this, transfer.ToSnapshot());
        }
        catch (Exception ex)
        {
            Log.Error("A transfer listener failed.", ex);
        }
    }

    // ---- User actions -----------------------------------------------------------------------

    public void AcceptTransfer(Guid id)
    {
        if (FindTransfer(id) is not IncomingTransfer { State: TransferState.AwaitingApproval } transfer) return;
        if (!transfer.TryMarkAcceptRequested()) return;
        _ = AcceptIncomingAsync(transfer, null);
    }

    public void DeclineTransfer(Guid id)
    {
        if (FindTransfer(id) is IncomingTransfer { State: TransferState.AwaitingApproval } transfer)
            Finish(transfer, TransferState.Declined, null, notifyPeer: true);
    }

    public void CancelTransfer(Guid id)
    {
        var transfer = FindTransfer(id);
        if (transfer is null || transfer.State.IsFinal()) return;
        if (transfer is IncomingTransfer { IsFinalizing: true }) return;
        Finish(transfer, TransferState.Canceled, null, notifyPeer: true);
    }

    public void PauseTransfer(Guid id)
    {
        var transfer = FindTransfer(id);
        if (transfer is not null) SetPaused(transfer, paused: true, byPeer: false);
    }

    public void ResumeTransfer(Guid id)
    {
        var transfer = FindTransfer(id);
        if (transfer is not null) SetPaused(transfer, paused: false, byPeer: false);
    }

    void SetPaused(TransferBase transfer, bool paused, bool byPeer)
    {
        var session = CurrentSession(transfer.PeerId);
        lock (_gate)
        {
            if (transfer.State.IsFinal() || transfer.State == TransferState.AwaitingApproval) return;
            if (transfer is IncomingTransfer { IsFinalizing: true }) return;
            if (transfer.Paused == paused) return;

            transfer.Paused = paused;
            transfer.PausedByPeer = paused && byPeer;
            if (paused)
            {
                if (transfer.State is TransferState.Transferring or TransferState.Finishing or TransferState.WaitingForDevice)
                    transfer.State = TransferState.Paused;
            }
            else if (transfer.State == TransferState.Paused)
            {
                transfer.State = session is null
                    ? TransferState.WaitingForDevice
                    : transfer is OutgoingTransfer { AcceptedInSession: false }
                        ? TransferState.AwaitingAcceptance
                        : TransferState.Transferring;
            }
        }

        Save(transfer);
        if (!byPeer)
            session?.Post(paused ? MessageType.Pause : MessageType.Resume, new TransferEventMessage { TransferId = transfer.Id }, FerryJson.Default.TransferEventMessage);

        if (!paused && transfer is OutgoingTransfer outgoing)
        {
            GetOutbox(outgoing.PeerId).Pulse();
            CheckDrained(outgoing, session);
        }

        RaiseChanged();
    }

    public void RemoveTransfer(Guid id)
    {
        lock (_gate)
        {
            if (!_transfers.TryGetValue(id, out var transfer) || !transfer.State.IsFinal()) return;
            _transfers.Remove(id);
        }

        _store.Delete(id);
        RaiseChanged();
    }

    public void ClearFinishedTransfers()
    {
        List<Guid> removed;
        lock (_gate)
        {
            removed = _transfers.Values.Where(t => t.State.IsFinal()).Select(t => t.Id).ToList();
            foreach (var id in removed) _transfers.Remove(id);
        }

        foreach (var id in removed) _store.Delete(id);
        if (removed.Count > 0) RaiseChanged();
    }
}
