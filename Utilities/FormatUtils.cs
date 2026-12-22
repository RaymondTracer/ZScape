using System;
using System.Globalization;

namespace ZScape.Utilities;

public enum ClockFormat
{
    SystemDefault,
    TwelveHour,
    TwentyFourHour
}

/// <summary>
/// Centralized formatting utilities to ensure consistency across the codebase.
/// </summary>
public static class FormatUtils
{
    public static string FormatTime(DateTime time, ClockFormat format, bool seconds = true) =>
        FormatTime(time, format, seconds, SystemClock.Preference);

    internal static string FormatTime(DateTime time, ClockFormat format, bool seconds, ClockFormat system)
    {
        if (format == ClockFormat.SystemDefault && system != ClockFormat.SystemDefault)
        {
            var info = CultureInfo.CurrentCulture.DateTimeFormat;
            var pattern = seconds ? info.LongTimePattern : info.ShortTimePattern;
            // Preserve local separators, spacing and day periods when the hour cycle agrees.
            if (SystemClock.HourCycle(pattern) != system)
                format = system;
        }
        return format switch
        {
            ClockFormat.TwelveHour => time.ToString(seconds ? "h:mm:ss tt" : "h:mm tt", CultureInfo.InvariantCulture),
            ClockFormat.TwentyFourHour => time.ToString(seconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture),
            _ => time.ToString(seconds ? "T" : "t", CultureInfo.CurrentCulture)
        };

    }

    private static readonly string[] ByteSizeUnits = ["B", "KB", "MB", "GB", "TB"];
    
    /// <summary>
    /// Formats a byte count into a human-readable string (e.g., "1.50 MB").
    /// </summary>
    /// <param name="bytes">The number of bytes to format.</param>
    /// <returns>A formatted string with appropriate units.</returns>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
            return "0 B";
            
        int order = 0;
        double size = bytes;
        
        while (size >= 1024 && order < ByteSizeUnits.Length - 1)
        {
            order++;
            size /= 1024;
        }
        
        return $"{size:F2} {ByteSizeUnits[order]}";
    }
    
    /// <summary>
    /// Formats a byte count into a human-readable string with optional decimal places.
    /// </summary>
    /// <param name="bytes">The number of bytes to format.</param>
    /// <param name="decimalPlaces">Number of decimal places to show.</param>
    /// <returns>A formatted string with appropriate units.</returns>
    public static string FormatBytes(long bytes, int decimalPlaces)
    {
        if (bytes < 0)
            return "0 B";
            
        int order = 0;
        double size = bytes;
        
        while (size >= 1024 && order < ByteSizeUnits.Length - 1)
        {
            order++;
            size /= 1024;
        }
        
        return $"{size.ToString($"F{decimalPlaces}")} {ByteSizeUnits[order]}";
    }
    
    /// <summary>
    /// Formats a speed value (bytes per second) into a human-readable string (e.g., "1.50 MB/s").
    /// </summary>
    /// <param name="bytesPerSecond">The speed in bytes per second.</param>
    /// <returns>A formatted string with appropriate units and "/s" suffix.</returns>
    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
            return string.Empty;
            
        return $"{FormatBytes((long)bytesPerSecond)}/s";
    }

    /// <summary>
    /// Formats an estimated remaining duration consistently across progress displays.
    /// </summary>
    public static string FormatEta(TimeSpan eta)
    {
        if (eta < TimeSpan.Zero)
        {
            eta = TimeSpan.Zero;
        }

        if (eta.TotalHours >= 1)
        {
            return $"{(int)eta.TotalHours}:{eta.Minutes:D2}:{eta.Seconds:D2}";
        }

        if (eta.TotalMinutes >= 1)
        {
            return $"{(int)eta.TotalMinutes}:{eta.Seconds:D2}";
        }

        return $"{(int)Math.Ceiling(eta.TotalSeconds)}s";
    }
}
