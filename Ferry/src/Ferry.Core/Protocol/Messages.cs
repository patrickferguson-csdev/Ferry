using System.Text.Json.Serialization;
using Ferry.Core.Storage;
using Ferry.Core.Transfers;

namespace Ferry.Core.Protocol;

internal static class ProtocolInfo
{
    /// <summary>Bumped on any incompatible wire change. Peers with a different version refuse to talk.</summary>
    /// <remarks>2: pairing codes include committed random nonces.</remarks>
    public const int Version = 2;

    /// <summary>UDP discovery always uses this port so devices find each other even if the TCP port changes.</summary>
    public const int DiscoveryPort = FerrySettings.DefaultPort;

    public static readonly string AppVersion = typeof(ProtocolInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}

internal enum MessageType : byte
{
    Hello = 1,
    HelloAck = 2,
    Ping = 3,
    Pong = 4,
    Info = 5,

    PairConfirm = 10,
    PairCancel = 11,
    PairCommit = 12,
    PairNonce = 13,

    Offer = 20,
    Accept = 21,
    Decline = 22,
    Cancel = 23,
    Pause = 24,
    Resume = 25,
    HaveRequest = 26,
    Have = 27,
    Complete = 28,
    Failed = 29,
    PieceRejected = 30,

    /// <summary>Binary piece frame; only sent on data connections.</summary>
    Piece = 64,
}

internal static class ConnectionKind
{
    public const string Control = "control";
    public const string Data = "data";
    public const string Probe = "probe";
    public const string Pair = "pair";
}

internal static class HelloErrors
{
    public const string NotPaired = "not-paired";
    public const string UnknownSession = "unknown-session";
    public const string Duplicate = "duplicate";
    public const string Busy = "busy";
    public const string Incompatible = "incompatible";
}

internal sealed class HelloMessage
{
    public int Protocol { get; set; }
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public int ListenPort { get; set; }
    public string AppVersion { get; set; } = "";

    /// <summary>Whether the sender has the receiver in its list of paired devices.</summary>
    public bool Trusted { get; set; }

    public Guid SessionId { get; set; }
}

internal sealed class HelloAckMessage
{
    public int Protocol { get; set; }
    public string Name { get; set; } = "";
    public int ListenPort { get; set; }
    public string AppVersion { get; set; } = "";
    public bool Trusted { get; set; }
    public string? Error { get; set; }
}

internal sealed class EmptyMessage
{
    public static readonly EmptyMessage Instance = new();
}

internal sealed class InfoMessage
{
    public string Name { get; set; } = "";
}

/// <summary>Pairing step 1 (responder): a hash that binds the responder to its nonce before it sees the initiator's.</summary>
internal sealed class PairCommitMessage
{
    public string Commitment { get; set; } = "";
}

/// <summary>Pairing steps 2 and 3: each side's random nonce (base64).</summary>
internal sealed class PairNonceMessage
{
    public string Nonce { get; set; } = "";
}

internal sealed class OfferMessage
{
    public TransferManifest Manifest { get; set; } = new();
    public bool Paused { get; set; }
}

internal sealed class AcceptMessage
{
    public Guid TransferId { get; set; }

    /// <summary>Base64 bitfield of pieces the receiver already has (for resuming).</summary>
    public string Have { get; set; } = "";

    public bool Paused { get; set; }
}

internal sealed class HaveMessage
{
    public Guid TransferId { get; set; }
    public string Have { get; set; } = "";
}

internal sealed class TransferEventMessage
{
    public Guid TransferId { get; set; }
    public string? Reason { get; set; }
}

internal sealed class PieceRejectedMessage
{
    public Guid TransferId { get; set; }
    public long Piece { get; set; }
}

internal sealed class BeaconMessage
{
    public string App { get; set; } = "ferry";
    public int Protocol { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Port { get; set; }
    public bool Query { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HelloMessage))]
[JsonSerializable(typeof(HelloAckMessage))]
[JsonSerializable(typeof(EmptyMessage))]
[JsonSerializable(typeof(InfoMessage))]
[JsonSerializable(typeof(PairCommitMessage))]
[JsonSerializable(typeof(PairNonceMessage))]
[JsonSerializable(typeof(OfferMessage))]
[JsonSerializable(typeof(AcceptMessage))]
[JsonSerializable(typeof(HaveMessage))]
[JsonSerializable(typeof(TransferEventMessage))]
[JsonSerializable(typeof(PieceRejectedMessage))]
[JsonSerializable(typeof(BeaconMessage))]
[JsonSerializable(typeof(TransferPayload))]
internal sealed partial class FerryJson : JsonSerializerContext
{
}
