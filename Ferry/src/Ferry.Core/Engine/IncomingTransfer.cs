using System.IO.Hashing;
using Ferry.Core.Protocol;
using Ferry.Core.Storage;
using Ferry.Core.Transfers;
using Microsoft.Win32.SafeHandles;

namespace Ferry.Core.Engine;

internal enum PieceWriteResult
{
    Written,
    Duplicate,
    HashMismatch,
    NotReady,
}

/// <summary>
/// The receiving side. Pieces are verified, written in place into a hidden staging folder next
/// to the destination, and tracked in a bitfield that survives restarts. When every piece has
/// arrived, the items are moved into the destination folder in one rename each.
/// </summary>
internal sealed class IncomingTransfer : TransferBase
{
    public const string PartialFolderName = ".ferry-partial";

    const long SparseThreshold = 8L << 20;
    const int Missing = 0;
    const int Writing = 1;
    const int Have = 2;

    readonly int[] _pieces;
    readonly object _filesGate = new();
    FileHandleCache? _files;
    long _haveCount;
    int _dirty;
    int _finalizing;
    int _acceptRequested;

    public IncomingTransfer(TransferManifest manifest, string peerId, string peerName, string downloadDirectory, DateTime createdUtc, byte[]? have)
        : base(manifest.Id, TransferDirection.Incoming, peerId, peerName,
            // Shown name comes from the validated item names, never from the sender's label.
            TransferManifest.DescribeRoots(manifest.Roots),
            manifest.IsFolder, manifest.Files.Count, manifest.TotalSize, createdUtc)
    {
        Manifest = manifest;
        Map = PieceMap.FromManifest(manifest);
        DownloadDirectory = Path.GetFullPath(downloadDirectory);
        StagingDirectory = Path.Combine(DownloadDirectory, PartialFolderName, manifest.Id.ToString("N"));
        _pieces = new int[checked((int)Map.PieceCount)];

        if (have is not null)
        {
            long bytes = 0;
            for (long i = 0; i < Map.PieceCount; i++)
            {
                if (!Bitfield.Get(have, i)) continue;
                _pieces[i] = Have;
                _haveCount++;
                bytes += Map.GetPieceLength(i);
            }

            SetBytes(bytes);
        }
    }

    public TransferManifest Manifest { get; }

    public PieceMap Map { get; }

    public string DownloadDirectory { get; }

    public string StagingDirectory { get; set; }

    public List<string>? FinalPaths { get; private set; }

    public override string? LocalPath => FinalPaths switch
    {
        { Count: 1 } paths => paths[0],
        { Count: > 1 } => DownloadDirectory,
        _ => null,
    };

    public bool HasAllPieces => Interlocked.Read(ref _haveCount) >= Map.PieceCount;

    public bool IsFinalizing => Volatile.Read(ref _finalizing) == 1;

    string DataDirectory => Path.Combine(StagingDirectory, "data");

    public bool TryMarkAcceptRequested() => Interlocked.Exchange(ref _acceptRequested, 1) == 0;

    public bool TryBeginFinalize() => Interlocked.Exchange(ref _finalizing, 1) == 0;

    /// <summary>Returns true once per batch of changes, so state is only saved when needed.</summary>
    public bool TakeDirty() => Interlocked.Exchange(ref _dirty, 0) == 1;

    /// <summary>Creates the staging folders and opens the transfer for writing. Safe to call repeatedly.</summary>
    public void Prepare()
    {
        var partialRoot = Directory.CreateDirectory(Path.Combine(DownloadDirectory, PartialFolderName));
        try
        {
            partialRoot.Attributes |= FileAttributes.Hidden;
        }
        catch (IOException)
        {
        }

        if (!Directory.Exists(DataDirectory) && Interlocked.Read(ref _haveCount) > 0)
        {
            Log.Warn($"Partial data for '{Name}' is gone; starting it over.");
            Array.Clear(_pieces);
            Interlocked.Exchange(ref _haveCount, 0);
            SetBytes(0);
            Volatile.Write(ref _dirty, 1);
        }

        Directory.CreateDirectory(DataDirectory);
        foreach (var directory in Manifest.Directories)
            Directory.CreateDirectory(Path.Combine(DataDirectory, PathSafety.ToSystemPath(directory)));

        lock (_filesGate) _files ??= new FileHandleCache(OpenForWrite);
    }

    SafeFileHandle OpenForWrite(int index)
    {
        var path = FilePath(index);
        var size = Map.GetFileSize(index);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        if (size >= SparseThreshold && !File.Exists(path))
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            NativeFile.TrySetSparse(stream.SafeFileHandle, sparse: true);
            stream.SetLength(size);
        }

        return File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
    }

    string FilePath(int index) => Path.Combine(DataDirectory, PathSafety.ToSystemPath(Manifest.Files[index].Path));

    public byte[] GetHaveBitfield()
    {
        var field = new byte[Bitfield.ByteLength(Map.PieceCount)];
        for (long i = 0; i < _pieces.Length; i++)
        {
            if (Volatile.Read(ref _pieces[i]) == Have) Bitfield.Set(field, i);
        }

        return field;
    }

    public async ValueTask<PieceWriteResult> WritePieceAsync(long index, ReadOnlyMemory<byte> data, UInt128 expectedHash, List<PieceSegment> segments, CancellationToken cancellationToken)
    {
        if ((ulong)index >= (ulong)Map.PieceCount) throw new ProtocolException("Piece index out of range.");
        if (data.Length != Map.GetPieceLength(index)) throw new ProtocolException("Piece has the wrong length.");

        FileHandleCache? files;
        lock (_filesGate) files = _files;
        if (files is null) return PieceWriteResult.NotReady;

        if (Interlocked.CompareExchange(ref _pieces[index], Writing, Missing) != Missing) return PieceWriteResult.Duplicate;

        try
        {
            if (XxHash128.HashToUInt128(data.Span) != expectedHash)
            {
                Volatile.Write(ref _pieces[index], Missing);
                return PieceWriteResult.HashMismatch;
            }

            Map.GetSegments(index, segments);
            foreach (var segment in segments)
            {
                using var lease = files.Acquire(segment.FileIndex);
                await RandomAccess.WriteAsync(lease.Handle, data.Slice(segment.BufferOffset, segment.Length), segment.FileOffset, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            Volatile.Write(ref _pieces[index], Missing);
            throw;
        }

        Volatile.Write(ref _pieces[index], Have);
        Interlocked.Increment(ref _haveCount);
        AddBytes(data.Length);
        Volatile.Write(ref _dirty, 1);
        return PieceWriteResult.Written;
    }

    /// <summary>
    /// Checks every file, optionally tags it as downloaded, restores timestamps, and moves the
    /// items into the destination folder.
    /// </summary>
    public void FinalizeFiles(bool markAsDownloaded)
    {
        CloseFiles();
        var marking = markAsDownloaded;

        foreach (var directory in Manifest.Directories)
            Directory.CreateDirectory(Path.Combine(DataDirectory, PathSafety.ToSystemPath(directory)));

        for (int i = 0; i < Manifest.Files.Count; i++)
        {
            var file = Manifest.Files[i];
            var path = FilePath(i);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            if (!File.Exists(path))
            {
                if (file.Size != 0) throw new IOException($"'{file.Path}' is missing from the received data.");
                File.Create(path).Dispose();
            }
            else
            {
                var length = new FileInfo(path).Length;
                if (length != file.Size) throw new IOException($"'{file.Path}' has the wrong size ({length:N0} instead of {file.Size:N0} bytes).");
                if (file.Size >= SparseThreshold) ClearSparseFlag(path);
            }

            // Written before the timestamp, because writing the tag updates the file's modified time.
            if (marking && !TryMarkAsDownloaded(path))
            {
                marking = false;
                Log.Warn($"Couldn't tag \"{Name}\" as downloaded; the download folder's drive may not support it (for example FAT32 or exFAT).");
            }

            try
            {
                File.SetLastWriteTimeUtc(path, new DateTime(file.Modified, DateTimeKind.Utc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
            {
            }
        }

        Directory.CreateDirectory(DownloadDirectory);
        var finalPaths = new List<string>(Manifest.Roots.Count);
        foreach (var root in Manifest.Roots)
        {
            var source = Path.Combine(DataDirectory, root);
            var isDirectory = Directory.Exists(source);
            var destination = PathSafety.GetAvailablePath(DownloadDirectory, root, isDirectory);
            if (isDirectory) Directory.Move(source, destination);
            else File.Move(source, destination);
            finalPaths.Add(destination);
        }

        FinalPaths = finalPaths;
        DeleteStaging();
    }

    /// <summary>
    /// The same "Mark of the Web" browsers attach to downloads: an NTFS stream named
    /// Zone.Identifier with ZoneId=3 (Internet). Windows SmartScreen then checks received programs
    /// before they run, and Office opens received documents in Protected View.
    /// </summary>
    internal static bool TryMarkAsDownloaded(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", System.Text.Encoding.ASCII);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    static void ClearSparseFlag(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            NativeFile.TrySetSparse(handle, sparse: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void CloseFiles()
    {
        FileHandleCache? files;
        lock (_filesGate)
        {
            files = _files;
            _files = null;
        }

        files?.Dispose();
    }

    public void DeletePartialData()
    {
        CloseFiles();
        DeleteStaging();
    }

    void DeleteStaging()
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                if (Directory.Exists(StagingDirectory)) Directory.Delete(StagingDirectory, recursive: true);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5)
                {
                    Log.Warn($"Could not remove partial data for '{Name}'.", ex);
                    break;
                }

                Thread.Sleep(150 * attempt);
            }
        }

        try
        {
            var partialRoot = Path.GetDirectoryName(StagingDirectory)!;
            if (Directory.Exists(partialRoot) && !Directory.EnumerateFileSystemEntries(partialRoot).Any()) Directory.Delete(partialRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public override TransferRecord ToRecord()
    {
        var record = base.ToRecord();
        record.DownloadDirectory = DownloadDirectory;
        if (!State.IsFinal())
        {
            record.StagingDirectory = StagingDirectory;
            record.Have = Convert.ToBase64String(GetHaveBitfield());
        }

        return record;
    }
}
