using System.Globalization;

namespace Ferry.Core;

/// <summary>Human-friendly sizes, speeds and durations.</summary>
public static class Formatting
{
    static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Bytes(long bytes)
    {
        if (bytes < 1024) return $"{Math.Max(bytes, 0)} B";
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var format = value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00";
        return value.ToString(format, CultureInfo.CurrentCulture) + " " + Units[unit];
    }

    public static string Speed(double bytesPerSecond) => Bytes((long)Math.Max(0, bytesPerSecond)) + "/s";

    public static string Duration(TimeSpan duration)
    {
        if (duration.TotalSeconds < 1) return "less than a second";
        if (duration.TotalSeconds < 60) return $"{(int)Math.Ceiling(duration.TotalSeconds)} s";
        if (duration.TotalMinutes < 60) return $"{(int)duration.TotalMinutes} min {duration.Seconds:00} s";
        if (duration.TotalHours < 48) return $"{(int)duration.TotalHours} h {duration.Minutes:00} min";
        return $"{(int)duration.TotalDays} days";
    }
}
