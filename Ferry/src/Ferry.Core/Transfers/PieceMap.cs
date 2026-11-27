namespace Ferry.Core.Transfers;

/// <summary>A contiguous slice of a piece that lives in one file.</summary>
internal readonly record struct PieceSegment(int FileIndex, long FileOffset, int BufferOffset, int Length);

/// <summary>Maps piece indexes onto the files of a transfer.</summary>
internal sealed class PieceMap
{
    readonly long[] _starts;
    readonly long[] _sizes;

    public PieceMap(IReadOnlyList<long> fileSizes, int pieceSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pieceSize);
        _sizes = fileSizes.ToArray();
        _starts = new long[_sizes.Length];

        long offset = 0;
        for (int i = 0; i < _sizes.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(_sizes[i]);
            _starts[i] = offset;
            offset = checked(offset + _sizes[i]);
        }

        TotalSize = offset;
        PieceSize = pieceSize;
        PieceCount = TotalSize == 0 ? 0 : (TotalSize + pieceSize - 1) / pieceSize;
    }

    public static PieceMap FromManifest(TransferManifest manifest) =>
        new(manifest.Files.Select(f => f.Size).ToArray(), manifest.PieceSize);

    public long TotalSize { get; }

    public int PieceSize { get; }

    public long PieceCount { get; }

    public int FileCount => _sizes.Length;

    public long GetFileSize(int fileIndex) => _sizes[fileIndex];

    public int GetPieceLength(long index)
    {
        if ((ulong)index >= (ulong)PieceCount) throw new ArgumentOutOfRangeException(nameof(index));
        return (int)Math.Min(PieceSize, TotalSize - index * PieceSize);
    }

    public void GetSegments(long index, List<PieceSegment> segments)
    {
        segments.Clear();
        long offset = index * PieceSize;
        int remaining = GetPieceLength(index);
        int file = FindFile(offset);
        int bufferOffset = 0;

        while (remaining > 0)
        {
            while (_sizes[file] == 0) file++;
            long fileOffset = offset - _starts[file];
            int count = (int)Math.Min(remaining, _sizes[file] - fileOffset);
            segments.Add(new PieceSegment(file, fileOffset, bufferOffset, count));
            offset += count;
            bufferOffset += count;
            remaining -= count;
            file++;
        }
    }

    /// <summary>The last file whose start offset is at or before <paramref name="offset"/>.</summary>
    int FindFile(long offset)
    {
        int lo = 0, hi = _starts.Length - 1, result = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_starts[mid] <= offset)
            {
                result = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return result;
    }
}
