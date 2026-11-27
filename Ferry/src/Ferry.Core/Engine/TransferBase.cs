using System.Diagnostics;
using Ferry.Core.Protocol;
using Ferry.Core.Storage;

namespace Ferry.Core.Engine;

/// <summary>State shared by every transfer, live or finished.</summary>
internal abstract class TransferBase
{
    long _bytesDone;
    volatile TransferState _state;

    protected TransferBase(Guid id, TransferDirection direction, string peerId, string peerName, string name, bool isFolder, int fileCount, long totalBytes, DateTime createdUtc)
    {
        Id = id;
        Direction = direction;
        PeerId = peerId;
        PeerName = peerName;
        Name = name;
        IsFolder = isFolder;
        FileCount = fileCount;
        TotalBytes = totalBytes;
        CreatedUtc = createdUtc;
    }

    public Guid Id { get; }

    public TransferDirection Direction { get; }

    public string PeerId { get; }

    public string PeerName { get; set; }

    public string Name { get; }

    public bool IsFolder { get; }

    public int FileCount { get; }

    public long TotalBytes { get; }

    public DateTime CreatedUtc { get; }

    public DateTime? FinishedUtc { get; set; }

    public TransferState State
    {
        get => _state;
        set => _state = value;
    }

    /// <summary>The user (here or on the other device) paused this transfer.</summary>
    public bool Paused { get; set; }

    public bool PausedByPeer { get; set; }

    public string? Error { get; set; }

    public long BytesDone => Math.Clamp(Interlocked.Read(ref _bytesDone), 0, TotalBytes);

    public long LastSavedBytes { get; set; } = -1;

    public SpeedMeter Speed { get; } = new();

    public abstract string? LocalPath { get; }

    public void AddBytes(long count) => Interlocked.Add(ref _bytesDone, count);

    public void SetBytes(long value) => Interlocked.Exchange(ref _bytesDone, value);

    public TransferSnapshot ToSnapshot()
    {
        var state = State;
        var done = BytesDone;
        var speed = state == TransferState.Transferring ? Speed.BytesPerSecond : 0;
        TimeSpan? remaining = null;
        if (speed > 1024)
        {
            var seconds = (TotalBytes - done) / speed;
            if (seconds < TimeSpan.FromDays(30).TotalSeconds) remaining = TimeSpan.FromSeconds(seconds);
        }

        return new TransferSnapshot(Id, Direction, state, Name, IsFolder, FileCount, PeerId, PeerName, TotalBytes, done,
            speed, remaining, Error, LocalPath, PausedByPeer, CreatedUtc, FinishedUtc);
    }

    public virtual TransferRecord ToRecord() => new()
    {
        Id = Id,
        Direction = Direction,
        State = State,
        Paused = Paused,
        PausedByPeer = PausedByPeer,
        PeerId = PeerId,
        PeerName = PeerName,
        Name = Name,
        IsFolder = IsFolder,
        FileCount = FileCount,
        TotalBytes = TotalBytes,
        BytesDone = BytesDone,
        Error = Error,
        CreatedUtc = CreatedUtc,
        FinishedUtc = FinishedUtc,
        LocalPath = LocalPath,
    };
}

/// <summary>A completed, declined, canceled or failed transfer restored from disk for the history list.</summary>
internal sealed class FinishedTransfer : TransferBase
{
    readonly string? _localPath;

    public FinishedTransfer(TransferRecord record)
        : base(record.Id, record.Direction, record.PeerId, record.PeerName, record.Name, record.IsFolder, record.FileCount, record.TotalBytes, record.CreatedUtc)
    {
        State = record.State;
        Error = record.Error;
        FinishedUtc = record.FinishedUtc;
        _localPath = record.LocalPath;
        SetBytes(record.BytesDone);
    }

    public override string? LocalPath => _localPath;
}

/// <summary>Throughput over a sliding three-second window.</summary>
internal sealed class SpeedMeter
{
    const double WindowSeconds = 3;
    readonly Queue<(long Timestamp, long Bytes)> _samples = new();
    double _bytesPerSecond;

    public double BytesPerSecond
    {
        get
        {
            lock (_samples) return _bytesPerSecond;
        }
    }

    public void Sample(long totalBytes)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_samples)
        {
            _samples.Enqueue((now, totalBytes));
            while (_samples.Count > 2 && Stopwatch.GetElapsedTime(_samples.Peek().Timestamp, now).TotalSeconds > WindowSeconds)
                _samples.Dequeue();

            var (firstTimestamp, firstBytes) = _samples.Peek();
            var seconds = Stopwatch.GetElapsedTime(firstTimestamp, now).TotalSeconds;
            _bytesPerSecond = seconds > 0.25 ? Math.Max(0, (totalBytes - firstBytes) / seconds) : 0;
        }
    }

    public void Reset()
    {
        lock (_samples)
        {
            _samples.Clear();
            _bytesPerSecond = 0;
        }
    }
}

internal static class Bitfield
{
    public static int ByteLength(long bits) => checked((int)((bits + 7) / 8));

    public static bool Get(ReadOnlySpan<byte> field, long index) => (field[(int)(index >> 3)] & (1 << (int)(index & 7))) != 0;

    public static void Set(Span<byte> field, long index) => field[(int)(index >> 3)] |= (byte)(1 << (int)(index & 7));

    public static byte[] Decode(string? base64, long bits)
    {
        if (string.IsNullOrEmpty(base64)) return new byte[ByteLength(bits)];
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new ProtocolException("The piece bitfield isn't valid.");
        }

        if (bytes.Length != ByteLength(bits)) throw new ProtocolException("The piece bitfield has the wrong size.");
        return bytes;
    }
}
