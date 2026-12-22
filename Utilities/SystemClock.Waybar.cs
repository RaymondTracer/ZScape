using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZScape.Utilities;

internal static partial class SystemClock
{
    internal static bool WatchWaybar { get; private set; }
    private static ClockFormat _regionalClock;

    internal static bool ApplyWaybarClock(ClockFormat clock)
    {
        var next = clock == ClockFormat.SystemDefault ? _regionalClock : clock;
        if (Preference == next) return false;
        Preference = next;
        return true;
    }

    internal static ClockFormat RunningWaybarClock()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            return ClockFormat.SystemDefault;

        try
        {
            var bars = Process.GetProcessesByName("waybar");
            if (bars.Length == 0) return ClockFormat.SystemDefault;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var config = ConfigHome();
            try
            {
                var uid = UserId("/proc/self");
                return AgreedClock(bars.Select(bar =>
                {
                    var proc = $"/proc/{bar.Id}";
                    try
                    {
                        if (uid == null || UserId(proc) != uid) return ClockFormat.SystemDefault;
                        // Linux preserves argument boundaries (including spaces) as NULs.
                        var args = File.ReadAllText(proc + "/cmdline").TrimEnd('\0').Split('\0');
                        var cwd = new DirectoryInfo(proc + "/cwd").LinkTarget;
                        return WaybarInstanceClock(args, cwd, home, config, Environment.GetEnvironmentVariable("WAYBAR_CONFIG_DIR"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        return ClockFormat.SystemDefault;
                    }
                }));
            }
            finally { foreach (var bar in bars) bar.Dispose(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // A sandbox can hide the panel process or its configuration.
        }
        return ClockFormat.SystemDefault;
    }

    private static string? UserId(string proc) => File.ReadLines(proc + "/status")
        .FirstOrDefault(line => line.StartsWith("Uid:", StringComparison.Ordinal))?.Split('\t').ElementAtOrDefault(1);

    internal static ClockFormat WaybarInstanceClock(string[] args, string? cwd, string home, string config, string? preferred)
    {
        string? path = null;
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--") break;
            if (arg is "-c" or "--config") path = ++i < args.Length ? args[i] : "";
            else if (arg.StartsWith("--config=")) path = arg[9..];
            else if (arg.StartsWith("-c") && arg.Length > 2) path = arg[2..].TrimStart('=');
        }
        if (path == null) return FindWaybarClock(home, config, preferred, cwd);
        if (string.IsNullOrWhiteSpace(path)) return ClockFormat.SystemDefault;
        if (!Path.IsPathFullyQualified(path))
        {
            if (cwd == null) return ClockFormat.SystemDefault;
            path = Path.GetFullPath(path, cwd);
        }
        return WaybarClock(path, home, config, cwd);
    }

    internal static ClockFormat FindWaybarClock(string home, string config, string? preferred, string? cwd = null)
    {
        string?[] directories = [preferred, Path.Combine(config, "waybar"), Path.Combine(home, ".config", "waybar"),
            Path.Combine(home, "waybar"), "/etc/xdg/waybar", "/usr/local/etc/xdg/waybar"];
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            foreach (var name in new[] { "config", "config.jsonc" })
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path)) return WaybarClock(path, home, config, cwd);
            }
        }
        return ClockFormat.SystemDefault;
    }

    private static string? ExpandPath(string file, string? directory, string home, string config)
    {
        if (file.StartsWith("~/")) file = Path.Combine(home, file[2..]);
        file = file.Replace("$HOME/", home + "/").Replace("${HOME}/", home + "/")
            .Replace("$XDG_CONFIG_HOME/", config + "/").Replace("${XDG_CONFIG_HOME}/", config + "/");
        if (Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime)
            file = file.Replace("$XDG_RUNTIME_DIR/", runtime + "/").Replace("${XDG_RUNTIME_DIR}/", runtime + "/");
        if (file.Contains('$') || file.Contains('`') || string.IsNullOrWhiteSpace(file)) return null;
        if (Path.IsPathFullyQualified(file)) return Path.GetFullPath(file);
        return directory == null ? null : Path.GetFullPath(file, directory);
    }

    private static ClockFormat CustomClock(string command, string? cwd, string home, string config)
    {
        // A final tee can mirror the generator's output without starting a second copy.
        var output = Regex.Match(command, """(?:^\s*(?:/usr/bin/|/bin/)?cat|\|\s*(?:/usr/bin/|/bin/)?tee)\s+(?:--\s+)?(?:"([^"]+)"|'([^']+)'|([^\s;&|<>]+))\s*$""");
        if (!output.Success)
        {
            var dates = Regex.Matches(command, """(?:^|[\s(;/])date\s+['"]?\+['"]?([^"'\r\n);|&]+)""");
            return AgreedClock(dates.Select(m => PosixClock(m.Groups[1].Value)));
        }
        var file = ExpandPath(output.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value, cwd, home, config);
        if (file == null || new FileInfo(file) is not { Exists: true, Length: > 0 and <= 65536 }) return ClockFormat.SystemDefault;
        // Plain text modules reserve subsequent lines for tooltip and class.
        var text = File.ReadLines(file).FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(text)) return ClockFormat.SystemDefault;
        if (text.StartsWith('{'))
        {
            if (output.Value.StartsWith('|'))
                text = File.ReadLines(file).LastOrDefault(line => line.TrimStart().StartsWith('{')) ?? text;
            using var json = JsonDocument.Parse(text);
            if (!json.RootElement.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String)
                return ClockFormat.SystemDefault;
            text = value.GetString()!;
        }
        // 09:30 alone could be either cycle. Only use unambiguous rendered times.
        var time = Regex.Match(text, @"(?<![\d:])([01]?[0-9]|2[0-3]):[0-5]\d(?::[0-5]\d)?\s*([ap]\.?m\.?\b)?", RegexOptions.IgnoreCase);
        if (!time.Success) return ClockFormat.SystemDefault;
        if (time.Groups[2].Success) return ClockFormat.TwelveHour;
        return time.Groups[1].Value is "0" or "00" || int.Parse(time.Groups[1].Value) > 12
            ? ClockFormat.TwentyFourHour : ClockFormat.SystemDefault;
    }

    internal static ClockFormat WaybarClock(string path, string home, string config, string? cwd = null)
    {
        // Resolve only literal configuration paths. Never evaluate shell expressions or module commands.
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        int remaining = 32;
        JsonElement Load(string file)
        {
            var info = new FileInfo(file);
            if (--remaining < 0 || !info.Exists || info.Length is <= 0 or > 1048576) return default;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file), options);
            return doc.RootElement.Clone();
        }

        static IEnumerable<JsonElement> Items(JsonElement item) =>
            item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : [item];

        IEnumerable<ClockFormat> ReadBar(JsonElement bar)
        {
            var sources = new List<JsonElement>();
            var visited = new HashSet<string> { Path.GetFullPath(path) };
            void Add(JsonElement source, string directory)
            {
                if (source.ValueKind != JsonValueKind.Object) return;
                sources.Add(source);
                if (!source.TryGetProperty("include", out var includes)) return;
                foreach (var entry in Items(includes))
                {
                    if (remaining <= 0 || entry.ValueKind != JsonValueKind.String) continue;
                    var full = ExpandPath(entry.GetString()!, directory, home, config);
                    if (full == null) continue;
                    var folder = Path.GetDirectoryName(full);
                    if (folder == null) continue;
                    var pattern = Path.GetFileName(full);
                    IEnumerable<string> files = pattern.IndexOfAny(['*', '?']) >= 0 && Directory.Exists(folder)
                        ? Directory.EnumerateFiles(folder, pattern).Take(remaining).Order(StringComparer.Ordinal)
                        : [full];
                    foreach (var file in files)
                        if (visited.Add(file)) Add(Load(file), folder);
                }
            }
            Add(bar, Path.GetDirectoryName(Path.GetFullPath(path))!);

            // The root wins over includes, then the first included definition wins.
            JsonElement Find(string key, string? child = null)
            {
                foreach (var source in sources)
                {
                    if (!source.TryGetProperty(key, out var value)) continue;
                    if (child == null) return value;
                    if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(child, out var field))
                        return field;
                }
                return default;
            }

            var pending = new Queue<JsonElement>();
            foreach (var section in new[] { "modules-left", "modules-center", "modules-right" })
                pending.Enqueue(Find(section));
            var seen = new HashSet<string>();
            while (pending.TryDequeue(out var modules))
            {
                if (modules.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in modules.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var id = item.GetString()!;
                    if (!seen.Add(id)) continue;
                    if (id.StartsWith("group/")) pending.Enqueue(Find(id, "modules"));
                    if (id.StartsWith("custom/") && Regex.IsMatch(id, @"^custom/(?:clock|time|datetime|date)(?:[#_-]|$)", RegexOptions.IgnoreCase))
                    {
                        var command = Find(id, "exec");
                        if (command.ValueKind == JsonValueKind.String)
                        {
                            ClockFormat custom;
                            try { custom = CustomClock(command.GetString()!, cwd, home, config); }
                            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
                            {
                                // A generator can be between writes. Keep other modules usable.
                                continue;
                            }
                            yield return custom;
                        }
                    }
                    if (id != "clock" && !id.StartsWith("clock#")) continue;
                    var format = Find(id, "format");
                    if (format.ValueKind == JsonValueKind.Undefined) yield return ClockFormat.TwentyFourHour;
                    else if (format.ValueKind == JsonValueKind.String) yield return PosixClock(format.GetString()!);
                }
            }
        }

        try { return AgreedClock(Items(Load(path)).SelectMany(ReadBar)); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ClockFormat.SystemDefault;
        }
    }
}
