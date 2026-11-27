using System.Net;
using System.Net.Sockets;

namespace Ferry.Core.Net;

/// <summary>Accepts TCP connections on one port for both IPv4 and IPv6.</summary>
internal sealed class ConnectionListener : IDisposable
{
    readonly Socket _socket;

    ConnectionListener(Socket socket)
    {
        _socket = socket;
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    public int Port { get; }

    /// <summary>
    /// Binds the preferred port, or one of the next nine if it's taken. Port 0 picks any free port.
    /// <paramref name="loopbackOnly"/> accepts local connections only (tests; never triggers a firewall prompt).
    /// </summary>
    public static ConnectionListener Bind(int preferredPort, bool loopbackOnly = false)
    {
        var candidates = preferredPort == 0
            ? [0]
            : Enumerable.Range(preferredPort, 10).Where(p => p <= 65535).ToArray();

        SocketException? lastError = null;
        foreach (var port in candidates)
        {
            IPAddress bindAddress;
            Socket socket;
            if (loopbackOnly)
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
                bindAddress = IPAddress.Loopback;
            }
            else
            {
                socket = CreateSocket(out bindAddress);
            }

            try
            {
                socket.Bind(new IPEndPoint(bindAddress, port));
                socket.Listen(256);
                return new ConnectionListener(socket);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                lastError = ex;
            }
        }

        throw new IOException($"Ferry couldn't open network port {preferredPort} (or the nine after it). Another program may be using them.", lastError);
    }

    static Socket CreateSocket(out IPAddress anyAddress)
    {
        if (Socket.OSSupportsIPv6)
        {
            var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.DualMode = true;
                socket.ExclusiveAddressUse = true;
                anyAddress = IPAddress.IPv6Any;
                return socket;
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
        }

        var ipv4 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        anyAddress = IPAddress.Any;
        return ipv4;
    }

    public async Task RunAsync(Func<Socket, Task> handler, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _socket.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                Log.Warn("Accepting a connection failed.", ex);
                continue;
            }

            _ = Task.Run(() => handler(client), CancellationToken.None);
        }
    }

    public void Dispose() => _socket.Dispose();
}
