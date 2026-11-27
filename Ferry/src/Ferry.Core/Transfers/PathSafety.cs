namespace Ferry.Core.Transfers;

/// <summary>
/// Validates names and relative paths received from another device so a transfer can never
/// write outside its destination folder or create names Windows can't handle.
/// </summary>
internal static class PathSafety
{
    const string InvalidNameChars = "<>:\"/\\|?*";

    static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255) return false;
        if (name is "." or "..") return false;
        if (name[^1] is ' ' or '.') return false;

        foreach (var c in name)
        {
            if (c < 32 || InvalidNameChars.Contains(c) || TextSafety.IsBidiControl(c)) return false;
        }

        var dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        return !ReservedNames.Contains(stem);
    }

    /// <summary>A '/'-separated relative path whose every segment is a valid name.</summary>
    public static bool IsValidRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4096) return false;
        if (path.Contains('\\')) return false;

        foreach (var segment in path.Split('/'))
        {
            if (!IsValidName(segment)) return false;
        }

        return true;
    }

    public static string FirstSegment(string relativePath)
    {
        var slash = relativePath.IndexOf('/');
        return slash < 0 ? relativePath : relativePath[..slash];
    }

    public static string ToSystemPath(string relativePath) => relativePath.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>Returns "name", "name (2)", "name (3)"… — the first that doesn't exist in <paramref name="directory"/>.</summary>
    public static string GetAvailablePath(string directory, string name, bool isDirectory)
    {
        var candidate = Path.Combine(directory, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;

        var stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        var extension = isDirectory ? "" : Path.GetExtension(name);
        for (int i = 2; ; i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }
}
