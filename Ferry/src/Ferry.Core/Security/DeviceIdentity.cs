using System.Buffers.Binary;
using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Ferry.Core.Security;

/// <summary>
/// A device's long-term identity: a self-signed certificate whose SHA-256 fingerprint is the
/// device id. Peers pin each other's fingerprint at pairing time, so no certificate authority is involved.
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    const X509KeyStorageFlags KeyStorage = X509KeyStorageFlags.UserKeySet;

    DeviceIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Fingerprint = ComputeFingerprint(certificate.RawData);
        CertificateContext = SslStreamCertificateContext.Create(certificate, additionalCertificates: null, offline: true);
    }

    public X509Certificate2 Certificate { get; }

    /// <summary>Lowercase hex SHA-256 of the certificate. This is the device id.</summary>
    public string Fingerprint { get; }

    public string ShortId => FormatShortId(Fingerprint);

    internal SslStreamCertificateContext CertificateContext { get; }

    public static DeviceIdentity LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var pfx = ReadKeyFile(path, out var wasProtected);
                var existing = X509CertificateLoader.LoadPkcs12(pfx, password: null, KeyStorage);
                if (existing.HasPrivateKey && existing.NotAfter > DateTime.Now.AddDays(30))
                {
                    // Files from before key encryption are upgraded in place.
                    if (!wasProtected && OperatingSystem.IsWindows()) WriteKeyFile(path, pfx);
                    return new DeviceIdentity(existing);
                }

                existing.Dispose();
                Log.Warn("The device certificate is unusable; creating a new identity.");
            }
            catch (Exception ex) when (ex is CryptographicException or IOException)
            {
                Log.Warn("Could not load the device certificate; creating a new identity.", ex);
            }
        }

        var created = CreatePkcs12();
        WriteKeyFile(path, created);
        return new DeviceIdentity(X509CertificateLoader.LoadPkcs12(created, password: null, KeyStorage));
    }

    // On Windows the private key is stored encrypted with DPAPI, so only this Windows account can
    // read it; a copied or backed-up file is useless elsewhere.
    static readonly byte[] ProtectedMagic = "FERRYKEY1"u8.ToArray();
    static readonly byte[] ProtectionEntropy = "ferry-identity-v1"u8.ToArray();

    static void WriteKeyFile(string path, byte[] pfx)
    {
        byte[] stored = OperatingSystem.IsWindows()
            ? [.. ProtectedMagic, .. ProtectedData.Protect(pfx, ProtectionEntropy, DataProtectionScope.CurrentUser)]
            : pfx;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, stored);
        File.Move(temporary, path, overwrite: true);
    }

    static byte[] ReadKeyFile(string path, out bool wasProtected)
    {
        var stored = File.ReadAllBytes(path);
        wasProtected = stored.AsSpan().StartsWith(ProtectedMagic);
        if (!wasProtected) return stored;
        if (!OperatingSystem.IsWindows()) throw new CryptographicException("This key file was encrypted on Windows.");
        return ProtectedData.Unprotect(stored[ProtectedMagic.Length..], ProtectionEntropy, DataProtectionScope.CurrentUser);
    }

    /// <summary>An identity that only lives in memory (used by tests).</summary>
    public static DeviceIdentity CreateEphemeral() =>
        new(X509CertificateLoader.LoadPkcs12(CreatePkcs12(), password: null, KeyStorage));

    public static string ComputeFingerprint(ReadOnlySpan<byte> rawCertificate) =>
        Convert.ToHexStringLower(SHA256.HashData(rawCertificate));

    /// <summary>"4F2A-9C1D" — enough for a human to tell devices apart.</summary>
    public static string FormatShortId(string fingerprint) =>
        fingerprint.Length < 8 ? fingerprint.ToUpperInvariant() : $"{fingerprint[..4]}-{fingerprint[4..8]}".ToUpperInvariant();

    static byte[] CreatePkcs12()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Ferry Device", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2") }, false));

        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        return certificate.Export(X509ContentType.Pkcs12);
    }

    public void Dispose() => Certificate.Dispose();
}

/// <summary>
/// The six-digit code both devices show while pairing (a "short authentication string").
/// It covers both certificate fingerprints and a fresh random nonce from each side. The
/// responder commits to its nonce before seeing the initiator's, so a machine-in-the-middle
/// can't search for certificates or nonces that make its two separate sessions show the same
/// code: every attempt succeeds with probability one in a million, and a failed attempt is
/// visible to the people comparing screens. This mirrors Bluetooth's numeric-comparison pairing.
/// </summary>
public static class PairingCode
{
    public const int NonceSize = 32;

    public static byte[] CreateNonce() => RandomNumberGenerator.GetBytes(NonceSize);

    /// <summary>The responder's commitment to its nonce, sent before it sees the initiator's nonce.</summary>
    public static byte[] Commit(string responderFingerprint, string initiatorFingerprint, ReadOnlySpan<byte> responderNonce) =>
        Hash("ferry-commit-v2", responderFingerprint, initiatorFingerprint, responderNonce, []);

    public static bool VerifyCommitment(ReadOnlySpan<byte> commitment, string responderFingerprint, string initiatorFingerprint, ReadOnlySpan<byte> responderNonce) =>
        CryptographicOperations.FixedTimeEquals(commitment, Commit(responderFingerprint, initiatorFingerprint, responderNonce));

    public static string Compute(string initiatorFingerprint, string responderFingerprint, ReadOnlySpan<byte> initiatorNonce, ReadOnlySpan<byte> responderNonce)
    {
        var hash = Hash("ferry-pairing-v2", initiatorFingerprint, responderFingerprint, initiatorNonce, responderNonce);
        var value = BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000;
        return value.ToString("D6", CultureInfo.InvariantCulture);
    }

    static byte[] Hash(string label, string first, string second, ReadOnlySpan<byte> nonceA, ReadOnlySpan<byte> nonceB)
    {
        // Fingerprints are fixed-length hex and nonces fixed-length bytes, so the encoding is unambiguous.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{label}|{first}|{second}|"));
        hash.AppendData(nonceA);
        hash.AppendData("|"u8);
        hash.AppendData(nonceB);
        return hash.GetHashAndReset();
    }

    /// <summary>"482913" → "482 913".</summary>
    public static string Format(string code) => code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;
}
