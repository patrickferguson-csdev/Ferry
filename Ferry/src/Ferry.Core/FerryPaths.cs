using System.Runtime.InteropServices;

namespace Ferry.Core;

/// <summary>Where Ferry keeps its identity, settings, paired devices and transfer state.</summary>
public sealed class FerryPaths
{
    public FerryPaths(string root)
    {
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }

    public string IdentityFile => Path.Combine(Root, "identity.pfx");

    public string SettingsFile => Path.Combine(Root, "settings.json");

    public string DevicesFile => Path.Combine(Root, "devices.json");

    public string TransfersDirectory => Path.Combine(Root, "transfers");

    public string LogsDirectory => Path.Combine(Root, "logs");

    /// <summary>%LOCALAPPDATA%\Ferry, or a separate folder per named profile.</summary>
    public static string GetDefaultRoot(string? profile)
    {
        var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ferry");
        return string.IsNullOrWhiteSpace(profile) ? baseDir : Path.Combine(baseDir, "profiles", profile);
    }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(TransfersDirectory);
    }
}

internal static class KnownFolders
{
    static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid folderId, uint flags, IntPtr token, out string path);

    public static string GetDownloadsFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (SHGetKnownFolderPath(DownloadsFolderId, 0, IntPtr.Zero, out var path) == 0 && !string.IsNullOrEmpty(path))
                    return path;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
}
