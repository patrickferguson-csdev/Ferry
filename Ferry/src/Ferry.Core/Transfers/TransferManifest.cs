using System.Text.Json.Serialization;

namespace Ferry.Core.Transfers;

/// <summary>
/// Describes everything in a transfer. Like a torrent, all files are laid end to end in one
/// virtual byte range that is cut into fixed-size pieces; a piece may span several small files.
/// </summary>
public sealed class TransferManifest
{
    public Guid Id { get; init; }

    /// <summary>
    /// The sender's display name. Receivers ignore it and use <see cref="DescribeRoots"/>, so a
    /// sender can't label "virus.exe" as "photos.zip".
    /// </summary>
    public string Name { get; init; } = "";

    /// <summary>The single item's name, or "N items".</summary>
    public static string DescribeRoots(IReadOnlyList<string> roots) => roots.Count == 1 ? roots[0] : $"{roots.Count} items";

    public long TotalSize { get; init; }

    public int PieceSize { get; init; }

    /// <summary>Top-level names as the receiver will see them.</summary>
    public List<string> Roots { get; init; } = new();

    /// <summary>Every directory, including empty ones, as '/'-separated relative paths.</summary>
    public List<string> Directories { get; init; } = new();

    public List<ManifestFile> Files { get; init; } = new();

    [JsonIgnore]
    public long PieceCount => TotalSize == 0 ? 0 : (TotalSize + PieceSize - 1) / PieceSize;

    [JsonIgnore]
    public bool IsFolder => Roots.Count == 1 && Directories.Contains(Roots[0], StringComparer.OrdinalIgnoreCase);
}

public sealed class ManifestFile
{
    /// <summary>'/'-separated path relative to the destination folder. The first segment is a root.</summary>
    public string Path { get; init; } = "";

    public long Size { get; init; }

    /// <summary>Last write time in UTC ticks.</summary>
    public long Modified { get; init; }
}
