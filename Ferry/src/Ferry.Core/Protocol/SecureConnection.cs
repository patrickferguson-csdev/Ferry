using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization.Metadata;
using Ferry.Core.Security;

namespace Ferry.Core.Protocol;

/// <summary>A mutually authenticated TLS connection to another device.</summary>
internal sealed class SecureConnection : IDisposable
{
    readonly Socket _socket;
    readonly SemaphoreSlim _writeLock = new(1, 1);
    readonly byte[] _headerBuffer = new byte[Wire.HeaderSize];
    int _disposed;

    SecureConnection(Socket socket, SslStream stream, IPEndPoint remoteEndPoint, bool isInbound)
    {
        _socket = socket;
        Stream = stream;
        RemoteEndPoint = remoteEndPoint;
        IsInbound = isInbound;
        RemoteId = DeviceIdentity.ComputeFingerprint(stream.RemoteCertificate!.GetRawCertData());
    }

    public SslStream Stream { get; }

    /// <summary>Fingerprint of the certificate the other side proved it owns.</summary>
    public string RemoteId { get; }

    public IPEndPoint RemoteEndPoint { get; }

    public bool IsInbound { get; }

    /// <summary>Largest control message accepted. Stays small until the peer is known to be paired.</summary>
    public int MaxIncomingPayload { get; set; } = Wire.UntrustedMaxPayload;

    /// <summary>TLS 1.2 or newer only (Windows 10 negotiates 1.2, Windows 11 can use 1.3).</summary>
    const SslProtocols AllowedProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;

    public static async Task<SecureConnection> ConnectAsync(IPEndPoint endPoint, DeviceIdentity identity, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            Tune(socket);
            await socket.ConnectAsync(endPoint, timeoutSource.Token).ConfigureAwait(false);
            var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "ferry.device",
                ClientCertificateContext = identity.CertificateContext,
                RemoteCertificateValidationCallback = AcceptAnyPresentedCertificate,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                EnabledSslProtocols = AllowedProtocols,
            }, timeoutSource.Token).ConfigureAwait(false);
            return new SecureConnection(socket, ssl, endPoint, isInbound: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new TimeoutException($"Timed out connecting to {endPoint}.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static async Task<SecureConnection> AcceptAsync(Socket socket, IPEndPoint remoteEndPoint, DeviceIdentity identity, CancellationToken cancellationToken)
    {
        var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = identity.CertificateContext,
            ClientCertificateRequired = true,
            RemoteCertificateValidationCallback = AcceptAnyPresentedCertificate,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            EnabledSslProtocols = AllowedProtocols,
        }, cancellationToken).ConfigureAwait(false);
        return new SecureConnection(socket, ssl, remoteEndPoint, isInbound: true);
    }

    /// <summary>
    /// TLS proves the peer owns the certificate's private key. Whether we trust that certificate is
    /// decided afterwards by comparing its fingerprint against the paired-device list.
    /// </summary>
    static bool AcceptAnyPresentedCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        certificate is not null;

    public static void Tune(Socket socket)
    {
        socket.NoDelay = true;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch (SocketException)
        {
        }
    }

    public async Task SendAsync(byte[] frame, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SendAsync<T>(MessageType type, T message, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) =>
        SendAsync(Wire.EncodeControl(type, message, typeInfo), cancellationToken);

    public Task<ControlFrame> ReceiveAsync(CancellationToken cancellationToken) =>
        Wire.ReadControlAsync(Stream, _headerBuffer, MaxIncomingPayload, cancellationToken);

    public async Task<T> ReceiveAsync<T>(MessageType expectedType, JsonTypeInfo<T> typeInfo, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        ControlFrame frame;
        try
        {
            frame = await ReceiveAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{RemoteEndPoint} didn't answer in time.");
        }

        if (frame.Type != expectedType) throw new ProtocolException($"Expected {expectedType} but received {frame.Type}.");
        return Wire.Parse(frame, typeInfo);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }

        Stream.Dispose();
        _socket.Dispose();
    }
}
