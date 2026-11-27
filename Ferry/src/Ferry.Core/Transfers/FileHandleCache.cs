using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ferry.Core.Transfers;

/// <summary>
/// Keeps a bounded set of open file handles for a transfer. Handles are reference counted so a
/// handle is never closed while a read or write is using it; idle handles are closed LRU-first.
/// </summary>
internal sealed class FileHandleCache : IDisposable
{
    readonly Func<int, SafeFileHandle> _open;
    readonly int _capacity;
    readonly object _gate = new();
    readonly object _openGate = new();
    readonly Dictionary<int, Entry> _entries = new();
    readonly LinkedList<int> _recent = new();
    bool _disposed;

    public FileHandleCache(Func<int, SafeFileHandle> open, int capacity = 64)
    {
        _open = open;
        _capacity = capacity;
    }

    public Lease Acquire(int fileIndex)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(fileIndex, out var entry)) return Lend(fileIndex, entry);
        }

        // Opens are single-flight: two connections writing pieces of the same file at once must
        // share one handle, because a second open would be refused by the first one's share mode.
        // Lookups of already-open handles (above) never wait on this lock.
        lock (_openGate)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(fileIndex, out var entry)) return Lend(fileIndex, entry);
            }

            var handle = _open(fileIndex);

            lock (_gate)
            {
                if (_disposed)
                {
                    handle.Dispose();
                    throw new ObjectDisposedException(nameof(FileHandleCache));
                }

                var created = new Entry(handle, _recent.AddFirst(fileIndex));
                _entries[fileIndex] = created;
                var lease = Lend(fileIndex, created);
                EvictIdle();
                return lease;
            }
        }
    }

    Lease Lend(int fileIndex, Entry entry)
    {
        entry.Leases++;
        _recent.Remove(entry.Node);
        _recent.AddFirst(entry.Node);
        return new Lease(this, fileIndex, entry.Handle);
    }

    void Release(int fileIndex)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(fileIndex, out var entry)) return;
            entry.Leases--;
            if (_disposed && entry.Leases == 0)
            {
                Remove(fileIndex, entry);
                return;
            }

            EvictIdle();
        }
    }

    void EvictIdle()
    {
        var node = _recent.Last;
        while (_entries.Count > _capacity && node is not null)
        {
            var previous = node.Previous;
            var entry = _entries[node.Value];
            if (entry.Leases == 0) Remove(node.Value, entry);
            node = previous;
        }
    }

    void Remove(int fileIndex, Entry entry)
    {
        _recent.Remove(entry.Node);
        _entries.Remove(fileIndex);
        entry.Handle.Dispose();
    }

    /// <summary>Closes idle handles now and in-use handles as soon as they are released.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var (index, entry) in _entries.ToArray())
            {
                if (entry.Leases == 0) Remove(index, entry);
            }
        }
    }

    sealed class Entry(SafeFileHandle handle, LinkedListNode<int> node)
    {
        public SafeFileHandle Handle { get; } = handle;
        public LinkedListNode<int> Node { get; } = node;
        public int Leases { get; set; }
    }

    public readonly struct Lease : IDisposable
    {
        readonly FileHandleCache? _owner;
        readonly int _fileIndex;

        internal Lease(FileHandleCache owner, int fileIndex, SafeFileHandle handle)
        {
            _owner = owner;
            _fileIndex = fileIndex;
            Handle = handle;
        }

        public SafeFileHandle Handle { get; }

        public void Dispose() => _owner?.Release(_fileIndex);
    }
}

internal static class NativeFile
{
    const uint FsctlSetSparse = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode, ref byte inBuffer, uint inBufferSize,
        IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

    /// <summary>
    /// Marks (or unmarks) a file as sparse. Sparse files let pieces be written out of order without
    /// NTFS zero-filling the gap first, which would otherwise roughly double the disk writes.
    /// The handle must have been opened without <see cref="FileOptions.Asynchronous"/>.
    /// </summary>
    public static bool TrySetSparse(SafeFileHandle handle, bool sparse)
    {
        if (!OperatingSystem.IsWindows()) return false;
        byte flag = sparse ? (byte)1 : (byte)0;
        return DeviceIoControl(handle, FsctlSetSparse, ref flag, 1, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }
}
