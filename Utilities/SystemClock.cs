using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ZScape.Utilities;

/// <summary>Resolve desktop preferences and retain the regional fallback for live Waybar updates.</summary>
internal static partial class SystemClock
{
    internal static ClockFormat Preference { get; private set; }

    internal static void Initialize()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
                Preference = ReadMacClock();
            else if (OperatingSystem.IsLinux())
                Preference = LinuxClock(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")
                    ?? Environment.GetEnvironmentVariable("XDG_SESSION_DESKTOP")
                    ?? (Environment.GetEnvironmentVariable("KDE_FULL_SESSION") == "true" ? "KDE" : null),
                    ReadSetting, ReadDesktopClock, () =>
                    {
                        WatchWaybar = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
                        return ClockFormat.SystemDefault;
                    });
            _regionalClock = Preference;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // The runtime's regional format remains available without Core Foundation.
        }
    }

    internal static ClockFormat LinuxClock(string? desktop, Func<string, string, string?> read,
        Func<string, ClockFormat>? desktopClock = null, Func<ClockFormat>? waybar = null)
    {
        foreach (var name in (desktop ?? "").Split(':'))
        {
            var session = name.ToLowerInvariant();
            if (session is "deepin" or "dde")
            {
                var value = read("gdbus", "call --session --dest org.deepin.dde.Timedate1 " +
                    "--object-path /org/deepin/dde/Timedate1 --method org.freedesktop.DBus.Properties.Get " +
                    "org.deepin.dde.Timedate1 Use24HourFormat");
                if (value == "(<true>,)") return ClockFormat.TwentyFourHour;
                if (value == "(<false>,)") return ClockFormat.TwelveHour;
                break;
            }
            if (session is "xfce" or "xfce4" or "mate" or "kde" or "plasma" or "plasmawayland" or "plasmax11"
                or "lxqt" or "lxde" or "lxde-pi" or "cosmic" or "trinity" or "tde" or "enlightenment")
            {
                var clock = session switch
                {
                    "xfce" or "xfce4" => XfceClock(read("xfconf-query", "-c xfce4-panel -p /plugins -lv")),
                    "mate" => MateClock(read("dconf", "dump /org/mate/panel/")),
                    _ => desktopClock?.Invoke(session) ?? ClockFormat.SystemDefault
                };
                if (clock != ClockFormat.SystemDefault) return clock;
                break;
            }
            var key = session switch
            {
                "gnome" or "unity" or "pantheon" or "budgie" or "budgie-desktop" => "org.gnome.desktop.interface clock-format",
                "x-cinnamon" or "cinnamon" => "org.cinnamon.desktop.interface clock-use-24h",
                "ukui" => "org.ukui.control-center.panel.plugins hoursystem",
                _ => null
            };
            if (key == null) continue;
            switch (read("gsettings", $"get {key}")?.Trim('\'', '"'))
            {
                case "false":
                case "12":
                case "12h": return ClockFormat.TwelveHour;
                case "true":
                case "24":
                case "24h": return ClockFormat.TwentyFourHour;
            }
        }

        var bar = waybar?.Invoke() ?? ClockFormat.SystemDefault;
        if (bar != ClockFormat.SystemDefault) return bar;
        // locale honours LC_ALL, LC_TIME and LANG, including custom regional formats.
        return PosixClock(read("locale", "t_fmt") ?? "");
    }

    private static ClockFormat PosixClock(string pattern)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '%') continue;
            while (++i < pattern.Length && "EO-_0^#".Contains(pattern[i])) { }
            if (i == pattern.Length) break;
            if (pattern[i] is 'I' or 'l' or 'r') return ClockFormat.TwelveHour;
            if (pattern[i] is 'H' or 'k' or 'T' or 'R') return ClockFormat.TwentyFourHour;
        }
        return ClockFormat.SystemDefault;
    }

    private static ClockFormat AgreedClock(IEnumerable<ClockFormat> clocks)
    {
        var formats = clocks.Where(c => c != ClockFormat.SystemDefault).Distinct().Take(2).ToArray();
        return formats.Length == 1 ? formats[0] : ClockFormat.SystemDefault;
    }

    private static ClockFormat XfceClock(string? listing)
    {
        var properties = new Dictionary<string, string>();
        foreach (var line in (listing ?? "").Split('\n'))
        {
            var match = Regex.Match(line, @"^(/plugins/plugin-\d+(?:/[\w-]+)?)\s+(.+)$");
            if (match.Success) properties[match.Groups[1].Value] = match.Groups[2].Value.Trim();
        }

        var clocks = properties.Where(p => p.Value == "clock").Select(p => p.Key);
        return AgreedClock(clocks.Select(path =>
        {
            var mode = properties.GetValueOrDefault(path + "/mode", "2");
            if (mode == "4") // LCD
                return properties.GetValueOrDefault(path + "/show-military") == "false"
                    ? ClockFormat.TwelveHour : ClockFormat.TwentyFourHour;
            if (mode != "2") return ClockFormat.SystemDefault;
            // Digital layout 2 only renders the date pattern.
            if (properties.GetValueOrDefault(path + "/digital-layout") == "2")
                return PosixClock(properties.GetValueOrDefault(path + "/digital-date-format", ""));
            return PosixClock(properties.GetValueOrDefault(path + "/digital-time-format")
                ?? properties.GetValueOrDefault(path + "/digital-format", ""));
        }));
    }

    private static Dictionary<string, string> ReadGroups(IEnumerable<string> lines, params string[] keys)
    {
        var properties = new Dictionary<string, string>();
        var group = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
                group = line[1..^1];
            else
            {
                int i = line.IndexOf('=');
                if (i > 0 && keys.Contains(line[..i]))
                    properties[group + "/" + line[..i]] = line[(i + 1)..].Trim().Trim('"');
            }
        }

        return properties;
    }

    private static ClockFormat MateClock(string? dump)
    {
        var properties = ReadGroups((dump ?? "").Split('\n'), "object-id-list", "applet-iid", "format", "custom-format");
        var active = properties.GetValueOrDefault("general/object-id-list");
        var clocks = properties.Where(p => p.Key.StartsWith("objects/") && p.Key.EndsWith("/applet-iid")
                && p.Value.Trim('\'') == "ClockAppletFactory::ClockApplet")
            .Select(p => p.Key.Split('/')[1])
            .Where(id => active == null || active.Contains($"'{id}'") || active.Contains($"\"{id}\""));
        return AgreedClock(clocks.Select(id =>
        {
            var prefs = $"objects/{id}/prefs/";
            return properties.GetValueOrDefault(prefs + "format")?.Trim('\'') switch
            {
                "12-hour" => ClockFormat.TwelveHour,
                "24-hour" => ClockFormat.TwentyFourHour,
                "custom" => PosixClock(properties.GetValueOrDefault(prefs + "custom-format", "")),
                _ => ClockFormat.SystemDefault
            };
        }));
    }

    private static string ConfigHome()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config) || !Path.IsPathFullyQualified(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return config;
    }

    private static ClockFormat ReadDesktopClock(string session)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (session is "trinity" or "tde")
            return DesktopClock(session, Environment.GetEnvironmentVariable("TDEHOME") ?? Path.Combine(home, ".trinity"), null);
        if (session == "enlightenment")
        {
            var root = Environment.GetEnvironmentVariable("E_HOME_DIR") ??
                Path.Combine(Environment.GetEnvironmentVariable("E_HOME") ?? Path.Combine(home, ".e"), "e");
            return DesktopClock(session, root, Environment.GetEnvironmentVariable("E_CONF_PROFILE"));
        }
        return DesktopClock(session, ConfigHome(), Environment.GetEnvironmentVariable("DESKTOP_SESSION"));
    }

    internal static ClockFormat DesktopClock(string session, string config, string? profile)
    {
        try
        {
            if (session is "trinity" or "tde")
            {
                foreach (var file in new[] { "kdeglobals", "tdeglobals" })
                {
                    var path = Path.Combine(config, "share", "config", file);
                    if (!File.Exists(path)) continue;
                    var groups = ReadGroups(File.ReadLines(path), "TimeFormat");
                    if (groups.TryGetValue("Locale/TimeFormat", out var pattern)) return PosixClock(pattern);
                }
                return ClockFormat.SystemDefault;
            }
            if (session == "enlightenment")
            {
                if (string.IsNullOrEmpty(profile) || !Regex.IsMatch(profile, @"^[\w-]+$"))
                    return ClockFormat.SystemDefault;
                var path = Path.Combine(config, "config", profile, "module.clock.cfg");
                if (!File.Exists(path)) return ClockFormat.SystemDefault;
                var start = new ProcessStartInfo("eet") { ArgumentList = { "-d", path, "config" } };
                return EnlightenmentClock(ReadSetting(start));
            }
            if (session == "lxqt")
                return LxQtClock(File.ReadLines(Path.Combine(config, "lxqt", "panel.conf")));
            if (session is "lxde" or "lxde-pi")
            {
                var root = Path.Combine(config, "lxpanel");
                var names = new[] { profile, session == "lxde-pi" ? "LXDE-pi" : "LXDE", "default" };
                foreach (var name in names)
                {
                    if (name == null || !Regex.IsMatch(name, @"^[\w-]+$")) continue;
                    var directory = Path.Combine(root, name, "panels");
                    if (!Directory.Exists(directory)) continue;
                    var files = Directory.EnumerateFiles(directory).Where(path => !path.EndsWith('~'));
                    return AgreedClock(files.SelectMany(path => LxPanelClocks(File.ReadLines(path))));
                }
                return ClockFormat.SystemDefault;
            }
            if (session == "cosmic")
                return File.ReadAllText(Path.Combine(config, "cosmic", "com.system76.CosmicAppletTime", "v1", "military_time")).Trim() switch
                {
                    "true" => ClockFormat.TwentyFourHour,
                    "false" => ClockFormat.TwelveHour,
                    _ => ClockFormat.SystemDefault
                };
            return PlasmaClock(File.ReadLines(Path.Combine(config, "plasma-org.kde.plasma.desktop-appletsrc")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ClockFormat.SystemDefault;
        }
    }

    private static IEnumerable<ClockFormat> LxPanelClocks(IEnumerable<string> lines)
    {
        bool clock = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("Plugin", StringComparison.OrdinalIgnoreCase)) clock = false;
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2) continue;
            if (pair[0].Equals("type", StringComparison.OrdinalIgnoreCase))
                clock = pair[1].Trim('"') == "dclock";
            if (clock && pair[0].Equals("ClockFmt", StringComparison.OrdinalIgnoreCase))
                yield return PosixClock(pair[1]);
        }
    }

    private static ClockFormat LxQtClock(IEnumerable<string> lines)
    {
        var settings = ReadGroups(lines, "panels", "plugins", "type", "formatType", "timeAMPM",
            "useAdvancedManualFormat", "customFormat");
        var panels = settings.GetValueOrDefault("General/panels") ?? settings.GetValueOrDefault("/panels");
        var plugins = settings.Where(p => p.Key.EndsWith("/plugins") &&
                (panels == null || panels.Split(',', StringSplitOptions.TrimEntries).Contains(p.Key.Split('/')[0])))
            .SelectMany(p => p.Value.Split(',', StringSplitOptions.TrimEntries));
        return AgreedClock(plugins.Where(id => settings.GetValueOrDefault(id + "/type") == "worldclock").Select(id =>
        {
            string? Get(string key) => settings.GetValueOrDefault(id + "/" + key);
            var type = Get("formatType");
            if (type is "short" or "long" or "medium" or "full") return ClockFormat.SystemDefault;
            if (type == "custom" || Get("useAdvancedManualFormat") == "true")
            {
                // Qt's h is 24-hour unless an unquoted AM/PM token is present.
                var pattern = Regex.Replace(Get("customFormat") ?? "", "'[^']*'", "");
                if (pattern.Contains('H')) return ClockFormat.TwentyFourHour;
                if (!pattern.Contains('h')) return ClockFormat.SystemDefault;
                return pattern.IndexOfAny(['A', 'a']) >= 0 ? ClockFormat.TwelveHour : ClockFormat.TwentyFourHour;
            }
            if (type is "short-timeonly" or "long-timeonly") return ClockFormat.SystemDefault;
            return Get("timeAMPM") == "true" ? ClockFormat.TwelveHour : ClockFormat.TwentyFourHour;
        }));
    }

    internal static ClockFormat PlasmaClock(IEnumerable<string> lines)
    {
        // KConfig stores widget identity and its settings in separate, nested groups.
        var panels = new HashSet<string>();
        var clocks = new HashSet<(string Container, string Applet)>();
        var choices = new Dictionary<(string Container, string Applet), ClockFormat>();
        Match? group = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                group = Regex.Match(line, @"^\[Containments\]\[(\d+)\](?:\[Applets\]\[(\d+)\](\[Configuration\]\[General\])?)?$");
                continue;
            }
            if (group?.Success != true) continue;
            var id = (group.Groups[1].Value, group.Groups[2].Value);
            if (group.Groups[3].Success)
            {
                if (line == "use24hFormat=0") choices[id] = ClockFormat.TwelveHour;
                if (line == "use24hFormat=2") choices[id] = ClockFormat.TwentyFourHour;
            }
            else if (id.Item2.Length == 0 && line == "plugin=org.kde.panel")
                panels.Add(id.Item1);
            else if (line == "plugin=org.kde.plasma.digitalclock")
                clocks.Add(id);
        }

        var panelClocks = clocks.Where(id => panels.Contains(id.Container)).ToArray();
        var relevant = panelClocks.Length > 0 ? panelClocks.AsEnumerable() : clocks;
        return AgreedClock(relevant.Where(choices.ContainsKey).Select(id => choices[id]));
    }

    internal static ClockFormat EnlightenmentClock(string? dump)
    {
        var clocks = new List<ClockFormat>();
        bool digital = false;
        var format = ClockFormat.SystemDefault;
        foreach (var line in (dump ?? "").Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('}'))
            {
                if (digital) clocks.Add(format);
                digital = false;
                format = ClockFormat.SystemDefault;
                continue;
            }
            var field = Regex.Match(line, "^value\\s+\"digital_(clock|24h)\"\\s+int:\\s*([01]);");
            if (!field.Success) continue;
            bool on = field.Groups[2].Value == "1";
            if (field.Groups[1].Value == "clock") digital = on;
            else format = on ? ClockFormat.TwentyFourHour : ClockFormat.TwelveHour;
        }
        return AgreedClock(clocks);
    }

    private static string? ReadSetting(string tool, string arguments) => ReadSetting(new ProcessStartInfo(tool, arguments));

    private static string? ReadSetting(ProcessStartInfo start)
    {
        try
        {
            start.UseShellExecute = false;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using var process = Process.Start(start);
            if (process == null) return null;
            // Panel listings can exceed the pipe buffer before the command exits.
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(500))
            {
                process.Kill();
                return null;
            }
            return process.ExitCode == 0 && Task.WaitAll([output, errors], 250)
                ? output.Result.Trim() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static ClockFormat ReadMacClock()
    {
        var locale = CFLocaleCopyCurrent();
        if (locale == 0) return ClockFormat.SystemDefault;
        nint formatter = 0;
        try
        {
            // No date, short time. The native formatter applies the user's hour cycle.
            formatter = CFDateFormatterCreate(0, locale, 0, 1);
            if (formatter == 0) return ClockFormat.SystemDefault;
            var pattern = CFDateFormatterGetFormat(formatter);
            if (pattern == 0) return ClockFormat.SystemDefault;
            var length = checked((int)CFStringGetLength(pattern));
            var chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = (char)CFStringGetCharacterAtIndex(pattern, i);
            return HourCycle(chars);
        }
        finally
        {
            if (formatter != 0) CFRelease(formatter);
            CFRelease(locale);
        }
    }

    internal static ClockFormat HourCycle(ReadOnlySpan<char> pattern)
    {
        bool quoted = false;
        foreach (char c in pattern)
        {
            if (c == '\'') quoted = !quoted;
            if (quoted) continue;
            if (c is 'h' or 'K') return ClockFormat.TwelveHour;
            if (c is 'H' or 'k') return ClockFormat.TwentyFourHour;
        }
        return ClockFormat.SystemDefault;
    }

    private const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(Core)] private static extern nint CFLocaleCopyCurrent();
    [DllImport(Core)] private static extern nint CFDateFormatterCreate(nint allocator, nint locale, nint dateStyle, nint timeStyle);
    [DllImport(Core)] private static extern nint CFDateFormatterGetFormat(nint formatter);
    [DllImport(Core)] private static extern nint CFStringGetLength(nint value);
    [DllImport(Core)] private static extern ushort CFStringGetCharacterAtIndex(nint value, nint index);
    [DllImport(Core)] private static extern void CFRelease(nint value);
}
