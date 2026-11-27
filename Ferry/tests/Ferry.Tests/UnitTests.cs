using Ferry.Core;
using Ferry.Core.Engine;
using Ferry.Core.Security;
using Ferry.Core.Transfers;

namespace Ferry.Tests;

public class PathSafetyTests
{
    [Theory]
    [InlineData("report.pdf")]
    [InlineData("My Folder")]
    [InlineData(".gitignore")]
    [InlineData("名前.txt")]
    public void AcceptsOrdinaryNames(string name) => Assert.True(PathSafety.IsValidName(name));

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:")]
    [InlineData("file:stream")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("LPT1.log")]
    [InlineData("bad\u0001name")]
    [InlineData("photo‮gpj.exe")]
    [InlineData("report⁦.pdf")]
    [InlineData("a‏b.txt")]
    public void RejectsDangerousNames(string name) => Assert.False(PathSafety.IsValidName(name));

    [Fact]
    public void CleansTextFromOtherDevices()
    {
        Assert.Equal("VM-1", TextSafety.Clean("  VM‮-\u00011\r\n ", 40));
        Assert.Equal("abc…", TextSafety.Clean("abcdef", 3));
        Assert.Equal("", TextSafety.Clean(null, 10));
        Assert.Equal("EVIL-PC", DeviceNames.Sanitize("EVIL⁧-PC"));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("root/../../escape.txt")]
    [InlineData("/absolute")]
    [InlineData("root//double")]
    [InlineData("root\\windows")]
    public void RejectsTraversal(string path) => Assert.False(PathSafety.IsValidRelativePath(path));

    [Fact]
    public void FindsAvailableNames()
    {
        var directory = Directory.CreateTempSubdirectory("ferry-names-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "a.txt"), "x");
            File.WriteAllText(Path.Combine(directory, "a (2).txt"), "x");
            Directory.CreateDirectory(Path.Combine(directory, "Photos"));

            Assert.Equal(Path.Combine(directory, "a (3).txt"), PathSafety.GetAvailablePath(directory, "a.txt", isDirectory: false));
            Assert.Equal(Path.Combine(directory, "Photos (2)"), PathSafety.GetAvailablePath(directory, "Photos", isDirectory: true));
            Assert.Equal(Path.Combine(directory, "new.bin"), PathSafety.GetAvailablePath(directory, "new.bin", isDirectory: false));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public class PieceMapTests
{
    [Fact]
    public void SplitsPiecesAcrossFilesAndSkipsEmptyOnes()
    {
        // Files: 3 bytes, empty, 5 bytes, empty, 4 bytes = 12 bytes in 4-byte pieces.
        var map = new PieceMap([3, 0, 5, 0, 4], pieceSize: 4);
        Assert.Equal(12, map.TotalSize);
        Assert.Equal(3, map.PieceCount);

        var segments = new List<PieceSegment>();
        map.GetSegments(0, segments);
        Assert.Equal([new PieceSegment(0, 0, 0, 3), new PieceSegment(2, 0, 3, 1)], segments);

        map.GetSegments(1, segments);
        Assert.Equal([new PieceSegment(2, 1, 0, 4)], segments);

        map.GetSegments(2, segments);
        Assert.Equal([new PieceSegment(4, 0, 0, 4)], segments);
    }

    [Fact]
    public void LastPieceIsShort()
    {
        var map = new PieceMap([10], pieceSize: 4);
        Assert.Equal(3, map.PieceCount);
        Assert.Equal(2, map.GetPieceLength(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => map.GetPieceLength(3));
    }

    [Fact]
    public void EmptyTransferHasNoPieces() => Assert.Equal(0, new PieceMap([0, 0], 1 << 20).PieceCount);
}

public class ManifestTests
{
    [Fact]
    public void BuilderOutputPassesValidation()
    {
        var root = Directory.CreateTempSubdirectory("ferry-manifest-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "Project")).FullName;
            Directory.CreateDirectory(Path.Combine(folder, "empty"));
            Directory.CreateDirectory(Path.Combine(folder, "src", "deep"));
            File.WriteAllBytes(Path.Combine(folder, "src", "deep", "code.cs"), new byte[1234]);
            File.WriteAllBytes(Path.Combine(folder, "readme.md"), []);
            var loose = Path.Combine(root, "loose.bin");
            File.WriteAllBytes(loose, new byte[10]);

            var (manifest, sources) = ManifestBuilder.Build([folder, loose]);

            Assert.Null(ManifestValidator.Validate(manifest));
            Assert.Equal(["Project", "loose.bin"], manifest.Roots);
            Assert.Equal("2 items", manifest.Name);
            Assert.Equal(1244, manifest.TotalSize);
            Assert.Equal(manifest.Files.Count, sources.Length);
            Assert.Contains("Project/empty", manifest.Directories);
            Assert.Contains(manifest.Files, f => f.Path == "Project/src/deep/code.cs" && f.Size == 1234);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ValidatorRejectsHostileManifests()
    {
        TransferManifest Make(params string[] files) => new()
        {
            Id = Guid.NewGuid(),
            Name = "x",
            PieceSize = 1 << 20,
            Roots = ["root"],
            Files = files.Select(f => new ManifestFile { Path = f, Size = 1 }).ToList(),
            TotalSize = files.Length,
        };

        Assert.NotNull(ManifestValidator.Validate(Make("root/../../evil.exe")));
        Assert.NotNull(ManifestValidator.Validate(Make("elsewhere/file.txt")));
        Assert.NotNull(ManifestValidator.Validate(Make("root/a", "root/A")));
        Assert.NotNull(ManifestValidator.Validate(Make("root/a", "root/a/b")));
        Assert.NotNull(ManifestValidator.Validate(Make("root/CON")));

        var wrongTotal = Make("root/a");
        Assert.NotNull(ManifestValidator.Validate(new TransferManifest
        {
            Id = wrongTotal.Id, Name = "x", PieceSize = wrongTotal.PieceSize, Roots = wrongTotal.Roots, Files = wrongTotal.Files, TotalSize = 999,
        }));

        Assert.Null(ManifestValidator.Validate(Make("root/a", "root/b/c")));
    }

    [Fact]
    public void ReceiverIgnoresTheSendersDisplayName()
    {
        var manifest = new TransferManifest
        {
            Id = Guid.NewGuid(),
            Name = "holiday-photos.zip",
            PieceSize = 1 << 20,
            TotalSize = 10,
            Roots = ["invoice.exe"],
            Files = [new ManifestFile { Path = "invoice.exe", Size = 10 }],
        };
        Assert.Null(ManifestValidator.Validate(manifest));
        var transfer = new IncomingTransfer(manifest, "peer", "Peer", Path.GetTempPath(), DateTime.UtcNow, have: null);
        Assert.Equal("invoice.exe", transfer.Name);
    }

    [Fact]
    public void RejectsTransfersWithTooManyPieces()
    {
        long size = (8L * 1024 * 1024 + 1) << 20;
        var manifest = new TransferManifest
        {
            Id = Guid.NewGuid(),
            PieceSize = 1 << 20,
            TotalSize = size,
            Roots = ["huge.bin"],
            Files = [new ManifestFile { Path = "huge.bin", Size = size }],
        };
        Assert.Equal("The transfer is too large.", ManifestValidator.Validate(manifest));
    }

    [Theory]
    [InlineData(0, 1 << 20)]
    [InlineData(100L << 20, 1 << 20)]
    [InlineData(4L << 30, 2 << 20)]
    [InlineData(100L << 30, 4 << 20)]
    public void ChoosesPieceSize(long total, int expected) => Assert.Equal(expected, ManifestBuilder.ChoosePieceSize(total));
}

public class WireTests
{
    [Fact]
    public async Task RefusesOversizedMessagesBeforeAllocating()
    {
        // A frame header announcing 50 MB, as an attacker would send before identifying itself.
        var header = new byte[5];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, 50 * 1024 * 1024);
        header[4] = 1;
        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<Ferry.Core.Protocol.ProtocolException>(() =>
            Ferry.Core.Protocol.Wire.ReadControlAsync(stream, new byte[5], Ferry.Core.Protocol.Wire.UntrustedMaxPayload, CancellationToken.None));
    }
}

public class EndgameTests
{
    [Fact]
    public void OnlyResendsPiecesReportedMissingTwice()
    {
        var manifest = new TransferManifest
        {
            Id = Guid.NewGuid(),
            Name = "a.bin",
            PieceSize = 1 << 20,
            TotalSize = 4L << 20,
            Roots = ["a.bin"],
            Files = [new ManifestFile { Path = "a.bin", Size = 4L << 20 }],
        };
        var transfer = new OutgoingTransfer(manifest, [@"C:\does-not-matter\a.bin"], "peer", "Peer", null, DateTime.UtcNow);
        transfer.ApplyHave(new byte[1]);
        while (transfer.TryTakePiece(out _)) transfer.PieceSent(1 << 20);
        Assert.True(transfer.IsDrained);

        var have = new byte[1];
        Bitfield.Set(have, 0);
        Bitfield.Set(have, 1);
        Bitfield.Set(have, 3);

        // First report: piece 2 is probably still in flight.
        Assert.Equal(0, transfer.ResendConfirmedMissing(have));
        Assert.True(transfer.IsDrained);

        // Second report still lacks it: re-send exactly that piece.
        Assert.Equal(1, transfer.ResendConfirmedMissing(have));
        Assert.Equal(1, transfer.RemainingPieces);
        Assert.True(transfer.TryTakePiece(out var piece));
        Assert.Equal(2, piece);
    }
}

public class IdentityTests
{
    [Fact]
    public void PairingCodeDependsOnFreshNoncesAndCommitmentsBind()
    {
        using var a = DeviceIdentity.CreateEphemeral();
        using var b = DeviceIdentity.CreateEphemeral();
        Assert.Equal(64, a.Fingerprint.Length);
        Assert.NotEqual(a.Fingerprint, b.Fingerprint);

        var nonceA = PairingCode.CreateNonce();
        var nonceB = PairingCode.CreateNonce();
        var code = PairingCode.Compute(a.Fingerprint, b.Fingerprint, nonceA, nonceB);
        Assert.Matches("^[0-9]{6}$", code);
        Assert.Equal(code, PairingCode.Compute(a.Fingerprint, b.Fingerprint, nonceA, nonceB));

        // Each pairing uses fresh nonces, so codes can't be precomputed from the (public) device ids.
        var distinct = Enumerable.Range(0, 20)
            .Select(_ => PairingCode.Compute(a.Fingerprint, b.Fingerprint, PairingCode.CreateNonce(), nonceB))
            .Distinct().Count();
        Assert.True(distinct >= 18);

        // The responder can't change its nonce after committing to it.
        var commitment = PairingCode.Commit(b.Fingerprint, a.Fingerprint, nonceB);
        Assert.True(PairingCode.VerifyCommitment(commitment, b.Fingerprint, a.Fingerprint, nonceB));
        Assert.False(PairingCode.VerifyCommitment(commitment, b.Fingerprint, a.Fingerprint, PairingCode.CreateNonce()));
        Assert.False(PairingCode.VerifyCommitment(commitment, a.Fingerprint, b.Fingerprint, nonceB));
    }

    [Fact]
    public void IdentitySurvivesReloadAndIsEncryptedOnDisk()
    {
        var directory = Directory.CreateTempSubdirectory("ferry-identity-").FullName;
        try
        {
            var path = Path.Combine(directory, "identity.pfx");
            string first;
            using (var identity = DeviceIdentity.LoadOrCreate(path)) first = identity.Fingerprint;
            using var reloaded = DeviceIdentity.LoadOrCreate(path);
            Assert.Equal(first, reloaded.Fingerprint);
            Assert.True(reloaded.Certificate.HasPrivateKey);

            // Stored with Windows DPAPI, not as a plain key file anyone could copy.
            Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith("FERRYKEY1"u8));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void BitfieldRoundTrips()
    {
        var field = new byte[Bitfield.ByteLength(20)];
        Bitfield.Set(field, 0);
        Bitfield.Set(field, 9);
        Bitfield.Set(field, 19);
        var decoded = Bitfield.Decode(Convert.ToBase64String(field), 20);
        Assert.True(Bitfield.Get(decoded, 0));
        Assert.True(Bitfield.Get(decoded, 9));
        Assert.True(Bitfield.Get(decoded, 19));
        Assert.False(Bitfield.Get(decoded, 10));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1536, "1.50 KB")]
    [InlineData(5L << 30, "5.00 GB")]
    public void FormatsBytes(long bytes, string expected) =>
        Assert.Equal(expected, Formatting.Bytes(bytes).Replace(',', '.'));
}
