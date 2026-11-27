using Ferry.Core.Transfers;

namespace Ferry.Core.Engine;

/// <summary>
/// The sending side. Holds the queue of pieces the receiver is still missing; data connections
/// take pieces from it, read them straight from the source files and stream them out.
/// </summary>
internal sealed class OutgoingTransfer : TransferBase
{
    readonly string[] _sources;
    readonly string? _localPath;
    readonly object _queueGate = new();
    readonly Queue<long> _retry = new();
    FileHandleCache _files;
    long[] _pending = [];
    int _pendingNext;
    int _inFlight;
    HashSet<long> _reportedMissing = new();

    public OutgoingTransfer(TransferManifest manifest, string[] sources, string peerId, string peerName, string? localPath, DateTime createdUtc)
        : base(manifest.Id, TransferDirection.Outgoing, peerId, peerName, manifest.Name, manifest.IsFolder, manifest.Files.Count, manifest.TotalSize, createdUtc)
    {
        if (sources.Length != manifest.Files.Count) throw new ArgumentException("Every manifest file needs a source path.", nameof(sources));
        Manifest = manifest;
        Map = PieceMap.FromManifest(manifest);
        _sources = sources;
        _localPath = localPath;
        _files = CreateFileCache();
    }

    public TransferManifest Manifest { get; }

    public PieceMap Map { get; }

    public IReadOnlyList<string> Sources => _sources;

    public override string? LocalPath => _localPath;

    /// <summary>Sources were checked against the manifest since the app started.</summary>
    public bool SourcesVerified { get; set; }

    /// <summary>The receiver accepted on the current connection.</summary>
    public bool AcceptedInSession { get; set; }

    /// <summary>When the transfer entered <see cref="TransferState.Finishing"/> (Environment.TickCount64).</summary>
    public long FinishingSince { get; set; }

    FileHandleCache CreateFileCache() => new(index => File.OpenHandle(
        _sources[index], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
        FileOptions.Asynchronous | FileOptions.SequentialScan));

    /// <summary>Rebuilds the send queue from the receiver's bitfield of pieces it already has.</summary>
    public void ApplyHave(ReadOnlySpan<byte> have)
    {
        lock (_queueGate)
        {
            var missing = new List<long>();
            long haveBytes = 0;
            for (long i = 0; i < Map.PieceCount; i++)
            {
                if (Bitfield.Get(have, i)) haveBytes += Map.GetPieceLength(i);
                else missing.Add(i);
            }

            _pending = missing.ToArray();
            _pendingNext = 0;
            _retry.Clear();
            _reportedMissing.Clear();
            SetBytes(haveBytes);
        }

        Speed.Reset();
    }

    /// <summary>
    /// End of transfer: the receiver listed the pieces it doesn't have yet. Pieces still travelling
    /// on other connections show up as missing too, so a piece is only re-sent when two reports in
    /// a row (several seconds apart) say it's missing. Returns how many pieces were re-queued.
    /// </summary>
    public int ResendConfirmedMissing(ReadOnlySpan<byte> have)
    {
        lock (_queueGate)
        {
            var missingNow = new HashSet<long>();
            for (long i = 0; i < Map.PieceCount; i++)
            {
                if (!Bitfield.Get(have, i)) missingNow.Add(i);
            }

            int requeued = 0;
            foreach (var piece in missingNow)
            {
                if (!_reportedMissing.Contains(piece)) continue;
                _retry.Enqueue(piece);
                AddBytes(-Map.GetPieceLength(piece));
                requeued++;
            }

            // Re-queued pieces start a fresh observation; the rest wait for the next report.
            missingNow.ExceptWith(_retry);
            _reportedMissing = missingNow;
            return requeued;
        }
    }

    public bool TryTakePiece(out long index)
    {
        lock (_queueGate)
        {
            if (_retry.Count > 0) index = _retry.Dequeue();
            else if (_pendingNext < _pending.Length) index = _pending[_pendingNext++];
            else
            {
                index = -1;
                return false;
            }

            _inFlight++;
            return true;
        }
    }

    public void PieceSent(int length)
    {
        lock (_queueGate) _inFlight--;
        AddBytes(length);
    }

    public void PieceNotSent(long index)
    {
        lock (_queueGate)
        {
            _inFlight--;
            _retry.Enqueue(index);
        }
    }

    /// <summary>The receiver's hash check failed; send it again.</summary>
    public void PieceRejected(long index)
    {
        lock (_queueGate) _retry.Enqueue(index);
        AddBytes(-Map.GetPieceLength(index));
    }

    public bool IsDrained
    {
        get
        {
            lock (_queueGate) return _retry.Count == 0 && _pendingNext >= _pending.Length && _inFlight == 0;
        }
    }

    public long RemainingPieces
    {
        get
        {
            lock (_queueGate) return _retry.Count + (_pending.Length - _pendingNext);
        }
    }

    public async ValueTask ReadPieceAsync(long index, Memory<byte> destination, List<PieceSegment> segments, CancellationToken cancellationToken)
    {
        Map.GetSegments(index, segments);
        var files = Volatile.Read(ref _files);
        foreach (var segment in segments)
        {
            using var lease = files.Acquire(segment.FileIndex);
            int read = 0;
            while (read < segment.Length)
            {
                int count = await RandomAccess.ReadAsync(
                    lease.Handle,
                    destination.Slice(segment.BufferOffset + read, segment.Length - read),
                    segment.FileOffset + read,
                    cancellationToken).ConfigureAwait(false);
                if (count == 0) throw new IOException($"'{_sources[segment.FileIndex]}' got smaller while it was being sent.");
                read += count;
            }
        }
    }

    /// <summary>Checks that the source files still match the manifest (after a restart).</summary>
    public string? VerifySources()
    {
        for (int i = 0; i < _sources.Length; i++)
        {
            var info = new FileInfo(_sources[i]);
            if (!info.Exists) return $"'{_sources[i]}' was moved or deleted, so the transfer can't continue.";

            long size = info.Length;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true } target)
                size = target.Length;

            var expected = Manifest.Files[i];
            if (size != expected.Size || info.LastWriteTimeUtc.Ticks != expected.Modified)
                return $"'{_sources[i]}' was changed after the transfer started, so it can't be resumed. Send it again.";
        }

        return null;
    }

    /// <summary>Releases source file handles (they reopen on demand).</summary>
    public void CloseFiles() => Interlocked.Exchange(ref _files, CreateFileCache()).Dispose();

    public void DisposeFiles() => Volatile.Read(ref _files).Dispose();
}
