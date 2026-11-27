using System.Buffers;
using System.Net;
using System.Text.Json.Serialization.Metadata;
using Ferry.Core.Protocol;
using Ferry.Core.Transfers;
using System.IO.Hashing;

namespace Ferry.Core.Engine;

/// <summary>
/// A live, trusted connection to one device: a control connection for small messages plus N
/// data connections that carry pieces in both directions. If any connection fails, the whole
/// session closes and transfers resume from their bitfields on the next session.
/// </summary>
internal sealed class PeerSession
{
    static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(10);
    const long TimeoutMilliseconds = 35_000;

    readonly FerryNode _node;
    readonly CancellationTokenSource _cts = new();
    readonly List<SecureConnection> _dataConnections = new();
    long _lastActivity = Environment.TickCount64;
    int _closed;

    public PeerSession(FerryNode node, SecureConnection control, Guid id, string peerName, int peerListenPort, bool isInitiator)
    {
        _node = node;
        Control = control;
        // Both sides are paired now, so large messages (manifests of huge folders) are allowed.
        Control.MaxIncomingPayload = Wire.MaxControlPayload;
        Id = id;
        PeerName = peerName;
        PeerListenPort = peerListenPort;
        IsInitiator = isInitiator;
    }

    public Guid Id { get; }

    public SecureConnection Control { get; }

    public string PeerId => Control.RemoteId;

    public string PeerName { get; set; }

    public int PeerListenPort { get; }

    /// <summary>True if this device opened the connection.</summary>
    public bool IsInitiator { get; }

    public IPEndPoint RemoteEndPoint => Control.RemoteEndPoint;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public CancellationToken Token => _cts.Token;

    public int DataConnectionCount
    {
        get
        {
            lock (_dataConnections) return _dataConnections.Count;
        }
    }

    public void Start()
    {
        _ = Task.Run(RunControlLoopAsync);
        _ = Task.Run(RunKeepAliveAsync);
    }

    public void AttachDataConnection(SecureConnection connection)
    {
        lock (_dataConnections)
        {
            if (IsClosed)
            {
                connection.Dispose();
                return;
            }

            _dataConnections.Add(connection);
        }

        var channel = new DataChannel(_node, this, connection);
        _ = Task.Run(() => channel.RunSendLoopAsync(_cts.Token));
        _ = Task.Run(() => channel.RunReceiveLoopAsync(_cts.Token));
    }

    /// <summary>Queues a control message. Failures close the session.</summary>
    public void Post<T>(MessageType type, T message, JsonTypeInfo<T> typeInfo) => _ = SendAsync(type, message, typeInfo);

    public async Task SendAsync<T>(MessageType type, T message, JsonTypeInfo<T> typeInfo)
    {
        if (IsClosed) return;
        try
        {
            await Control.SendAsync(type, message, typeInfo, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Close(ex is OperationCanceledException ? "Connection closed." : $"Couldn't send {type}: {ex.Message}");
        }
    }

    public void MarkActivity() => Volatile.Write(ref _lastActivity, Environment.TickCount64);

    async Task RunControlLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var frame = await Control.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                MarkActivity();
                switch (frame.Type)
                {
                    case MessageType.Ping:
                        Post(MessageType.Pong, EmptyMessage.Instance, FerryJson.Default.EmptyMessage);
                        break;
                    case MessageType.Pong:
                        break;
                    default:
                        await _node.HandleControlMessageAsync(this, frame).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Close(DescribeDisconnect(ex));
        }
    }

    async Task RunKeepAliveAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(KeepAliveInterval, _cts.Token).ConfigureAwait(false);
                if (Environment.TickCount64 - Volatile.Read(ref _lastActivity) > TimeoutMilliseconds)
                {
                    Close("The device stopped responding.");
                    return;
                }

                await SendAsync(MessageType.Ping, EmptyMessage.Instance, FerryJson.Default.EmptyMessage).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal static string DescribeDisconnect(Exception ex) => ex switch
    {
        OperationCanceledException => "Connection closed.",
        EndOfStreamException => "The device closed the connection.",
        ProtocolException protocol => $"Protocol error: {protocol.Message}",
        IOException io => io.InnerException?.Message ?? io.Message,
        _ => ex.Message,
    };

    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _cts.Cancel();
        Control.Dispose();
        lock (_dataConnections)
        {
            foreach (var connection in _dataConnections) connection.Dispose();
            _dataConnections.Clear();
        }

        _node.OnSessionClosed(this, reason);
    }
}

/// <summary>One data connection: streams outgoing pieces and receives incoming ones.</summary>
internal sealed class DataChannel
{
    readonly FerryNode _node;
    readonly PeerSession _session;
    readonly SecureConnection _connection;

    public DataChannel(FerryNode node, PeerSession session, SecureConnection connection)
    {
        _node = node;
        _session = session;
        _connection = connection;
    }

    public async Task RunSendLoopAsync(CancellationToken cancellationToken)
    {
        var outbox = _node.GetOutbox(_session.PeerId);
        var buffer = ArrayPool<byte>.Shared.Rent(Wire.PieceFrameOverhead + ManifestBuilder.MaxPieceSize);
        var segments = new List<PieceSegment>(4);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var (transfer, piece) = await outbox.TakeAsync(cancellationToken).ConfigureAwait(false);
                int length = transfer.Map.GetPieceLength(piece);
                var data = buffer.AsMemory(Wire.PieceFrameOverhead, length);

                // Every piece taken from the queue is either reported sent or handed back, no matter
                // how this iteration ends, so the "is everything sent?" check can never get stuck.
                bool sent = false;
                try
                {
                    try
                    {
                        await transfer.ReadPieceAsync(piece, data, segments, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        // The transfer's files were closed because it ended or its device disconnected.
                        continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _node.OnSourceReadFailed(transfer, ex);
                        continue;
                    }

                    var hash = XxHash128.HashToUInt128(data.Span);
                    Wire.WritePieceHeader(buffer, transfer.Id, piece, hash, length);
                    await _connection.Stream.WriteAsync(buffer.AsMemory(0, Wire.PieceFrameOverhead + length), cancellationToken).ConfigureAwait(false);
                    sent = true;
                }
                finally
                {
                    if (sent) transfer.PieceSent(length);
                    else transfer.PieceNotSent(piece);
                }

                _node.OnPieceSent(_session, transfer, length);
            }
        }
        catch (Exception ex)
        {
            _session.Close(PeerSession.DescribeDisconnect(ex));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task RunReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var header = new byte[Wire.PieceFrameOverhead];
        var buffer = ArrayPool<byte>.Shared.Rent(ManifestBuilder.MaxPieceSize);
        var segments = new List<PieceSegment>(4);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await _connection.Stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
                var (length, transferId, piece, hash) = Wire.ReadPieceHeader(header, ManifestBuilder.MaxPieceSize);
                await _connection.Stream.ReadExactlyAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                _session.MarkActivity();
                await _node.HandlePieceAsync(_session, transferId, piece, hash, buffer.AsMemory(0, length), segments).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _session.Close(PeerSession.DescribeDisconnect(ex));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
