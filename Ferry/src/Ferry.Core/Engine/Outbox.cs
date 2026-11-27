namespace Ferry.Core.Engine;

/// <summary>
/// Hands out pieces to a device's data connections, round-robin across its active outgoing
/// transfers so concurrent transfers share the link fairly.
/// </summary>
internal sealed class Outbox
{
    readonly object _gate = new();
    readonly List<OutgoingTransfer> _transfers = new();
    int _cursor;
    TaskCompletionSource _signal = CreateSignal();

    static TaskCompletionSource CreateSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Add(OutgoingTransfer transfer)
    {
        lock (_gate)
        {
            if (!_transfers.Contains(transfer)) _transfers.Add(transfer);
        }

        Pulse();
    }

    public void Remove(OutgoingTransfer transfer)
    {
        lock (_gate) _transfers.Remove(transfer);
    }

    /// <summary>Wakes waiting connections because new work may be available.</summary>
    public void Pulse() => Interlocked.Exchange(ref _signal, CreateSignal()).TrySetResult();

    public async ValueTask<(OutgoingTransfer Transfer, long Piece)> TakeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            // Capture the signal before looking for work so a Pulse in between isn't missed.
            var signal = Volatile.Read(ref _signal);
            if (TryTake(out var transfer, out var piece)) return (transfer!, piece);
            await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    bool TryTake(out OutgoingTransfer? transfer, out long piece)
    {
        lock (_gate)
        {
            int count = _transfers.Count;
            for (int i = 0; i < count; i++)
            {
                int index = (_cursor + i) % count;
                var candidate = _transfers[index];
                if (candidate.State == TransferState.Transferring && candidate.TryTakePiece(out piece))
                {
                    _cursor = (index + 1) % count;
                    transfer = candidate;
                    return true;
                }
            }
        }

        transfer = null;
        piece = -1;
        return false;
    }
}
