namespace Ferry.Core;

/// <summary>User-adjustable settings, persisted as JSON.</summary>
public sealed class FerrySettings
{
    public const int DefaultPort = 52830;
    public const int MaxParallelStreams = 16;
    public const int MaxDeviceNameLength = 40;

    public string DeviceName { get; set; } = "";

    public string DownloadDirectory { get; set; } = "";

    public int Port { get; set; } = DefaultPort;

    /// <summary>Number of encrypted TCP connections used per device. More connections help saturate fast links.</summary>
    public int ParallelStreams { get; set; } = 4;

    /// <summary>Serve the Ferry installer over HTTP so another PC can download it from this one.</summary>
    public bool ShareInstaller { get; set; } = true;

    public bool MinimizeToTray { get; set; } = true;

    public bool NotifyOnComplete { get; set; } = true;

    /// <summary>
    /// Tag received files the way browsers tag downloads (Mark of the Web), so Windows warns
    /// before running received programs and Office opens received documents in Protected View.
    /// </summary>
    public bool MarkReceivedFiles { get; set; } = true;

    /// <summary>"System", "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";

    public FerrySettings Clone() => (FerrySettings)MemberwiseClone();

    internal void Normalize()
    {
        DeviceName = DeviceNames.Sanitize(DeviceName);
        if (DeviceName.Length == 0) DeviceName = DeviceNames.Sanitize(Environment.MachineName);
        if (DeviceName.Length == 0) DeviceName = "Ferry device";

        if (string.IsNullOrWhiteSpace(DownloadDirectory))
            DownloadDirectory = Path.Combine(KnownFolders.GetDownloadsFolder(), "Ferry");

        if (Port is < 1024 or > 65535) Port = DefaultPort;
        ParallelStreams = Math.Clamp(ParallelStreams, 1, MaxParallelStreams);
        if (Theme is not ("Light" or "Dark")) Theme = "System";
    }
}

internal static class DeviceNames
{
    public static string Sanitize(string? name) => TextSafety.Clean(name, FerrySettings.MaxDeviceNameLength);
}

/// <summary>Cleans text that came from another device before it's shown or logged.</summary>
internal static class TextSafety
{
    /// <summary>
    /// Unicode direction controls can make "photo‮gpj.exe" display as "photoexe.jpg".
    /// They're never needed in file or device names.
    /// </summary>
    public static bool IsBidiControl(char c) =>
        c is '؜' or '‎' or '‏' or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩');

    /// <summary>Drops control and direction characters, trims, and shortens to <paramref name="maxLength"/>.</summary>
    public static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var builder = new System.Text.StringBuilder(Math.Min(text.Length, maxLength + 1));
        foreach (var c in text)
        {
            if (builder.Length > maxLength) break;
            if (!char.IsControl(c) && !IsBidiControl(c)) builder.Append(c);
        }

        var clean = builder.ToString().Trim();
        return clean.Length > maxLength ? clean[..maxLength].TrimEnd() + "…" : clean;
    }
}
