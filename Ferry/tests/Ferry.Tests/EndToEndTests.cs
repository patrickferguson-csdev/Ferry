using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Ferry.Core;
using Ferry.Core.Protocol;
using Ferry.Core.Security;
using Xunit.Abstractions;

namespace Ferry.Tests;

/// <summary>
/// Runs two real Ferry nodes against each other over loopback TLS: pairing, transfers,
/// resume after a restart, cancel and decline. Everything touches the real disk.
/// </summary>
public sealed class EndToEndTests : IAsyncLifetime
{
    readonly ITestOutputHelper _output;
    readonly string _root = Directory.CreateTempSubdirectory("ferry-e2e-").FullName;
    readonly List<FerryNode> _nodes = new();

    public EndToEndTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync()
    {
        Log.Initialize(Path.Combine(Path.GetTempPath(), "ferry-test-logs"));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var node in _nodes) await node.DisposeAsync();
        Log.Shutdown();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                break;
            }
            catch (IOException)
            {
                await Task.Delay(200);
            }
        }
    }

    [Fact]
    public async Task SendsAFolderWithEveryKindOfEntry()
    {
        var (alpha, bravo) = await CreatePairAsync();
        var source = Path.Combine(_root, "source", "Project");
        var random = new Random(42);
        Directory.CreateDirectory(Path.Combine(source, "empty", "nested-empty"));
        WriteRandom(Path.Combine(source, "zero.bin"), 0, random);
        WriteRandom(Path.Combine(source, "one.bin"), 1, random);
        WriteRandom(Path.Combine(source, "big", "large.bin"), (37 << 20) + 12345, random);
        WriteRandom(Path.Combine(source, "big", "medium.bin"), 5 << 20, random);
        for (int i = 0; i < 400; i++)
            WriteRandom(Path.Combine(source, "small", $"dir{i % 7}", $"file{i}.dat"), random.Next(0, 20_000), random);
        var stamp = new DateTime(2020, 5, 17, 10, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(source, "one.bin"), stamp);

        var id = await bravo.SendAsync(alpha.DeviceId, [source]);
        var received = await WaitForStateAsync(alpha, id, TransferState.Completed, TimeSpan.FromSeconds(60));
        await WaitForStateAsync(bravo, id, TransferState.Completed, TimeSpan.FromSeconds(10));

        var destination = Path.Combine(_root, "alpha-downloads", "Project");
        Assert.Equal(destination, received.LocalPath);
        AssertSameTree(source, destination);
        Assert.True(Directory.Exists(Path.Combine(destination, "empty", "nested-empty")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(destination, "one.bin")));
        Assert.False(Directory.Exists(Path.Combine(_root, "alpha-downloads", ".ferry-partial")));

        // Received files carry the Mark of the Web, like browser downloads.
        Assert.Contains("ZoneId=3", File.ReadAllText(Path.Combine(destination, "big", "large.bin") + ":Zone.Identifier"));
    }

    [Fact]
    public async Task StrangersCantOverloadFerryBeforePairing()
    {
        var alpha = StartNode("alpha");
        using var stranger = DeviceIdentity.CreateEphemeral();
        var endPoint = new IPEndPoint(IPAddress.Loopback, alpha.ListenPort);

        using (var connection = await SecureConnection.ConnectAsync(endPoint, stranger, TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            // Announce a 60 MB "hello" without having paired.
            var header = new byte[5];
            BinaryPrimitives.WriteInt32LittleEndian(header, 60 * 1024 * 1024);
            header[4] = (byte)MessageType.Hello;
            await connection.Stream.WriteAsync(header);
            await connection.Stream.WriteAsync(new byte[1024]);

            // Ferry hangs up instead of reserving 60 MB for an unidentified device.
            int read;
            try
            {
                read = await connection.Stream.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (IOException)
            {
                read = 0;
            }

            Assert.Equal(0, read);
        }

        // ...and keeps working for everyone else.
        var bravo = StartNode("bravo");
        var found = await bravo.ConnectToAddressAsync($"127.0.0.1:{alpha.ListenPort}");
        Assert.Equal(alpha.DeviceId, found.Id);
    }

    [Fact]
    public async Task DeclinedPairingRequestsAreFollowedByAQuietPeriod()
    {
        var alpha = StartNode("alpha");
        var bravo = StartNode("bravo");
        var charlie = StartNode("charlie");
        var requested = new TaskCompletionSource<PairingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        alpha.PairingRequested += (_, session) => requested.TrySetResult(session);

        await bravo.ConnectToAddressAsync($"127.0.0.1:{alpha.ListenPort}");
        var outgoing = await bravo.PairAsync(alpha.DeviceId);
        var incoming = await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("local connection", incoming.PeerAddress);
        incoming.Cancel();
        await WaitUntilAsync(() => outgoing.State == PairingState.Rejected, TimeSpan.FromSeconds(10));

        // A burst of requests (say, from someone cycling through fake identities) gets no new prompt.
        await charlie.ConnectToAddressAsync($"127.0.0.1:{alpha.ListenPort}");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => charlie.PairAsync(alpha.DeviceId));
        Assert.Contains("isn't accepting pairing requests", refused.Message);
        Assert.DoesNotContain(alpha.GetDevices(), d => d.IsPaired);
    }

    [Fact]
    public async Task SendsInBothDirectionsAndRenamesOnCollision()
    {
        var (alpha, bravo) = await CreatePairAsync();
        var file = Path.Combine(_root, "source", "notes.txt");
        WriteRandom(file, 3 << 20, new Random(7));

        var first = await alpha.SendAsync(bravo.DeviceId, [file]);
        await WaitForStateAsync(bravo, first, TransferState.Completed, TimeSpan.FromSeconds(30));
        var second = await alpha.SendAsync(bravo.DeviceId, [file]);
        var snapshot = await WaitForStateAsync(bravo, second, TransferState.Completed, TimeSpan.FromSeconds(30));
        Assert.Equal(Path.Combine(_root, "bravo-downloads", "notes (2).txt"), snapshot.LocalPath);
        Assert.Equal(Hash(file), Hash(snapshot.LocalPath!));

        var back = await bravo.SendAsync(alpha.DeviceId, [snapshot.LocalPath!]);
        var returned = await WaitForStateAsync(alpha, back, TransferState.Completed, TimeSpan.FromSeconds(30));
        Assert.Equal(Hash(file), Hash(returned.LocalPath!));
    }

    [Fact]
    public async Task ResumesAfterTheReceiverRestarts()
    {
        var (alpha, bravo) = await CreatePairAsync(parallelStreams: 2);
        var file = Path.Combine(_root, "source", "disk-image.iso");
        const long size = 384L << 20;
        WriteRandom(file, size, new Random(3));

        var id = await bravo.SendAsync(alpha.DeviceId, [file]);
        await WaitUntilAsync(() => Find(alpha, id) is { BytesDone: > size / 10 }, TimeSpan.FromSeconds(30));
        await alpha.DisposeAsync();
        _nodes.Remove(alpha);
        var sentBeforeRestart = bravo.TotalBytesSent;
        Assert.NotEqual(TransferState.Completed, Find(bravo, id)?.State);

        var restarted = StartNode("alpha");
        var done = await WaitForStateAsync(restarted, id, TransferState.Completed, TimeSpan.FromSeconds(90));
        await WaitForStateAsync(bravo, id, TransferState.Completed, TimeSpan.FromSeconds(10));

        var resent = bravo.TotalBytesSent - sentBeforeRestart;
        _output.WriteLine($"Re-sent {resent / (1 << 20)} MiB of {size / (1 << 20)} MiB after the restart.");
        Assert.True(resent < size * 0.95, $"Expected a partial resend but {resent} of {size} bytes were sent again.");
        Assert.Equal(Hash(file), Hash(done.LocalPath!));
    }

    [Fact]
    public async Task CancelingOnTheReceiverStopsBothSidesAndCleansUp()
    {
        var (alpha, bravo) = await CreatePairAsync(parallelStreams: 1);
        var file = Path.Combine(_root, "source", "huge.bin");
        WriteRandom(file, 256L << 20, new Random(5));

        var id = await bravo.SendAsync(alpha.DeviceId, [file]);
        await WaitUntilAsync(() => Find(alpha, id) is { BytesDone: > 0 }, TimeSpan.FromSeconds(20));
        alpha.CancelTransfer(id);

        await WaitForStateAsync(alpha, id, TransferState.Canceled, TimeSpan.FromSeconds(5));
        await WaitForStateAsync(bravo, id, TransferState.Canceled, TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => !Directory.Exists(Path.Combine(_root, "alpha-downloads", ".ferry-partial")), TimeSpan.FromSeconds(10));
        Assert.False(File.Exists(Path.Combine(_root, "alpha-downloads", "huge.bin")));
    }

    [Fact]
    public async Task AsksBeforeAcceptingWhenAutoAcceptIsOff()
    {
        var (alpha, bravo) = await CreatePairAsync();
        alpha.SetAutoAccept(bravo.DeviceId, false);
        var offers = new List<TransferSnapshot>();
        alpha.OfferReceived += (_, offer) => { lock (offers) offers.Add(offer); };

        var file = Path.Combine(_root, "source", "offer.txt");
        WriteRandom(file, 1000, new Random(1));

        var declined = await bravo.SendAsync(alpha.DeviceId, [file]);
        await WaitForStateAsync(alpha, declined, TransferState.AwaitingApproval, TimeSpan.FromSeconds(10));
        Assert.Equal(TransferState.AwaitingAcceptance, Find(bravo, declined)!.State);
        alpha.DeclineTransfer(declined);
        await WaitForStateAsync(bravo, declined, TransferState.Declined, TimeSpan.FromSeconds(10));

        var accepted = await bravo.SendAsync(alpha.DeviceId, [file]);
        await WaitForStateAsync(alpha, accepted, TransferState.AwaitingApproval, TimeSpan.FromSeconds(10));
        alpha.AcceptTransfer(accepted);
        var result = await WaitForStateAsync(alpha, accepted, TransferState.Completed, TimeSpan.FromSeconds(20));
        Assert.Equal(Hash(file), Hash(result.LocalPath!));
        lock (offers) Assert.Equal(2, offers.Count);
    }

    [Fact]
    public async Task PausesAndResumesFromEitherSide()
    {
        var (alpha, bravo) = await CreatePairAsync(parallelStreams: 1);
        var file = Path.Combine(_root, "source", "pausable.bin");
        WriteRandom(file, 200L << 20, new Random(9));

        var id = await bravo.SendAsync(alpha.DeviceId, [file]);
        await WaitUntilAsync(() => Find(alpha, id) is { BytesDone: > 0 }, TimeSpan.FromSeconds(20));
        alpha.PauseTransfer(id);
        await WaitForStateAsync(bravo, id, TransferState.Paused, TimeSpan.FromSeconds(5));
        Assert.True(Find(bravo, id)!.PausedByPeer);

        await Task.Delay(400);
        var frozen = Find(alpha, id)!.BytesDone;
        await Task.Delay(600);
        Assert.Equal(frozen, Find(alpha, id)!.BytesDone);

        bravo.ResumeTransfer(id);
        var done = await WaitForStateAsync(alpha, id, TransferState.Completed, TimeSpan.FromSeconds(60));
        Assert.Equal(Hash(file), Hash(done.LocalPath!));
    }

    [Fact]
    public async Task UnpairedDevicesCannotSend()
    {
        var alpha = StartNode("alpha");
        var stranger = StartNode("stranger");
        var found = await stranger.ConnectToAddressAsync($"127.0.0.1:{alpha.ListenPort}");
        Assert.Equal(alpha.DeviceId, found.Id);
        Assert.False(found.IsPaired);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stranger.SendAsync(alpha.DeviceId, [_root]));
        Assert.Empty(alpha.GetTransfers());
    }

    [Fact]
    public async Task ForgettingADeviceEndsTheConnection()
    {
        var (alpha, bravo) = await CreatePairAsync();
        alpha.ForgetDevice(bravo.DeviceId);
        Assert.DoesNotContain(alpha.GetDevices(), d => d.Id == bravo.DeviceId && d.IsPaired);
        await WaitUntilAsync(() => bravo.GetDevices().Single(d => d.Id == alpha.DeviceId).Problem is not null, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Benchmark()
    {
        if (Environment.GetEnvironmentVariable("FERRY_BENCH") is null) return;

        var file = Path.Combine(_root, "source", "bench.bin");
        const long size = 2L << 30;
        WriteRandom(file, size, new Random(11));

        foreach (var streams in new[] { 1, 2, 4, 8 })
        {
            var (alpha, bravo) = await CreatePairAsync(parallelStreams: streams, suffix: $"-{streams}");
            var watch = Stopwatch.StartNew();
            var id = await bravo.SendAsync(alpha.DeviceId, [file]);
            var done = await WaitForStateAsync(alpha, id, TransferState.Completed, TimeSpan.FromMinutes(5));
            watch.Stop();
            _output.WriteLine($"{streams} stream(s): {size / watch.Elapsed.TotalSeconds / (1 << 20):F0} MiB/s");
            File.Delete(done.LocalPath!);
            await alpha.DisposeAsync();
            await bravo.DisposeAsync();
            _nodes.Remove(alpha);
            _nodes.Remove(bravo);
        }
    }

    // ---- Helpers ------------------------------------------------------------------------------

    FerryNode StartNode(string name, int parallelStreams = 4)
    {
        var node = new FerryNode(new FerryOptions
        {
            DataDirectory = Path.Combine(_root, name + "-data"),
            ListenPort = 0,
            LoopbackOnly = true,
            EnableDiscovery = false,
            EnableGatewayProbe = false,
            InitialSettings = new FerrySettings
            {
                DeviceName = name,
                DownloadDirectory = Path.Combine(_root, name + "-downloads"),
                ParallelStreams = parallelStreams,
            },
        });
        node.Start();
        _nodes.Add(node);
        return node;
    }

    async Task<(FerryNode Alpha, FerryNode Bravo)> CreatePairAsync(int parallelStreams = 4, string suffix = "")
    {
        var alpha = StartNode("alpha" + suffix, parallelStreams);
        var bravo = StartNode("bravo" + suffix, parallelStreams);

        var requested = new TaskCompletionSource<PairingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        alpha.PairingRequested += (_, session) => requested.TrySetResult(session);

        var found = await bravo.ConnectToAddressAsync($"127.0.0.1:{alpha.ListenPort}");
        Assert.Equal(alpha.DeviceId, found.Id);

        var outgoing = await bravo.PairAsync(alpha.DeviceId);
        var incoming = await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(outgoing.Code, incoming.Code);
        Assert.Equal("alpha" + suffix, outgoing.PeerName);
        Assert.Equal("bravo" + suffix, incoming.PeerName);

        incoming.Confirm();
        outgoing.Confirm();
        await WaitUntilAsync(() => incoming.State == PairingState.Completed && outgoing.State == PairingState.Completed, TimeSpan.FromSeconds(10));
        await WaitUntilAsync(
            () => alpha.GetDevices().Any(d => d.Id == bravo.DeviceId && d.IsOnline) && bravo.GetDevices().Any(d => d.Id == alpha.DeviceId && d.IsOnline),
            TimeSpan.FromSeconds(15));
        return (alpha, bravo);
    }

    static TransferSnapshot? Find(FerryNode node, Guid id) => node.GetTransfers().FirstOrDefault(t => t.Id == id);

    static async Task<TransferSnapshot> WaitForStateAsync(FerryNode node, Guid id, TransferState state, TimeSpan timeout)
    {
        TransferSnapshot? last = null;
        try
        {
            await WaitUntilAsync(() => (last = Find(node, id))?.State == state, timeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Expected {state} but the transfer is {last?.State.ToString() ?? "missing"} ({last?.Error}).");
        }

        return last!;
    }

    static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout) throw new TimeoutException("The condition wasn't met in time.");
            await Task.Delay(25);
        }
    }

    static void WriteRandom(string path, long size, Random random)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var buffer = new byte[1 << 20];
        long remaining = size;
        while (remaining > 0)
        {
            random.NextBytes(buffer);
            var count = (int)Math.Min(buffer.Length, remaining);
            stream.Write(buffer, 0, count);
            remaining -= count;
        }
    }

    static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    static void AssertSameTree(string expected, string actual)
    {
        static string Relative(string root, string path) => Path.GetRelativePath(root, path);
        var expectedFiles = Directory.GetFiles(expected, "*", SearchOption.AllDirectories).Select(p => Relative(expected, p)).Order().ToList();
        var actualFiles = Directory.GetFiles(actual, "*", SearchOption.AllDirectories).Select(p => Relative(actual, p)).Order().ToList();
        Assert.Equal(expectedFiles, actualFiles);
        foreach (var file in expectedFiles)
            Assert.Equal(Hash(Path.Combine(expected, file)), Hash(Path.Combine(actual, file)));

        var expectedDirectories = Directory.GetDirectories(expected, "*", SearchOption.AllDirectories).Select(p => Relative(expected, p)).Order().ToList();
        var actualDirectories = Directory.GetDirectories(actual, "*", SearchOption.AllDirectories).Select(p => Relative(actual, p)).Order().ToList();
        Assert.Equal(expectedDirectories, actualDirectories);
    }
}
