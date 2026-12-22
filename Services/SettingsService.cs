using System.Text.Json;
using System.Text.Json.Serialization;
using System.Linq;
using ZScape.Models;
using ZScape.Utilities;

namespace ZScape.Services;

/// <summary>
/// Manages application settings with automatic persistence.
/// </summary>
public class SettingsService
{
    private const int CurrentDomainSettingsSchemaVersion = 2;

    private static readonly Lazy<SettingsService> _instance = new(() => new SettingsService());
    public static SettingsService Instance => _instance.Value;

    private readonly string _settingsPath;
    private readonly string _historyPath;
    private readonly string _domainSettingsPath;
    private AppSettings _settings;
    private ConnectionHistoryData _historyData;
    private DomainSettingsData _domainSettingsData;
    private bool _isLoading;

    public AppSettings Settings => _settings;
    
    /// <summary>Connection history entries.</summary>
    public List<ConnectionHistoryEntry> ConnectionHistory => _historyData.Entries;
    
    /// <summary>Domain-specific thread settings for downloads.</summary>
    internal Dictionary<string, DomainSettings> DomainThreadSettings => _domainSettingsData.Domains;
    
    /// <summary>Returns true if the settings file exists on disk.</summary>
    public bool SettingsFileExists => File.Exists(_settingsPath);

    public event EventHandler? SettingsChanged;

    private SettingsService() : this(AppContext.BaseDirectory) { }

    internal SettingsService(string directory)
    {
        // Save settings in the same directory as the executable (portable mode)
        var exeDirectory = directory;
        _settingsPath = Path.Combine(exeDirectory, "settings.json");
        _historyPath = Path.Combine(exeDirectory, "history.json");
        _domainSettingsPath = Path.Combine(exeDirectory, "domain-settings.json");
        _settings = new AppSettings();
        _historyData = new ConnectionHistoryData();
        _domainSettingsData = new DomainSettingsData();
        
        Load();
        LoadHistory();
        LoadDomainSettings();
    }

    public void Load()
    {
        _isLoading = true;
        var settingsMigrated = false;
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonUtils.DefaultOptions);
                if (loaded != null)
                {
                    using var doc = JsonDocument.Parse(json);
                    settingsMigrated = NormalizeLoadedSettings(loaded, doc.RootElement);
                    _settings = loaded;
                }
            }
        }
        catch (Exception ex)
        {
            LoggingService.Instance.Warning($"Failed to load settings: {ex.Message}");
        }
        finally
        {
            _isLoading = false;
        }

        if (settingsMigrated)
            Save();
    }

    private static bool NormalizeLoadedSettings(AppSettings settings, JsonElement settingsJson)
    {
        ApplyLegacySettingsCompatibility(settings, settingsJson);
        var testingPathMigrated = MigrateLegacyDefaultTestingVersionsPath(settings);
        settings.CurrentFilter ??= new ServerFilter();
        settings.FilterPresets ??= [];
        settings.ColumnWidths ??= [];
        settings.ServerListColumnOrder ??= [];
        settings.ServerListColumnVisibility = new Dictionary<string, bool>(
            settings.ServerListColumnVisibility ?? [],
            StringComparer.OrdinalIgnoreCase);
        settings.ServerListSorts ??= [];
        settings.ServerListSortsConfigured =
            settingsJson.TryGetProperty("serverListSorts", out _);
        settings.FavoriteServers ??= [];
        settings.ManualServers ??= [];
        settings.WadSearchPaths = PathResolver.DistinctDirectoryPaths(settings.WadSearchPaths ?? []);
        settings.DownloadSites ??= [];
        if (!Enum.IsDefined(settings.TimeFormat))
            settings.TimeFormat = ClockFormat.SystemDefault;
        settings.MaxThreadsPerDomain = Math.Clamp(settings.MaxThreadsPerDomain, 1, 1024);
        settings.FavoriteServerNameRules = NormalizeRules(settings.FavoriteServerNameRules);
        settings.HiddenServerNameRules = NormalizeRules(settings.HiddenServerNameRules);
        settings.SavedLaunchGameConfigs ??= [];
        settings.ZandronumConfigSync ??= new ZandronumConfigSyncSettings();
        settings.ZandronumConfigSync.SelectedSections = (settings.ZandronumConfigSync.SelectedSections ?? [])
            .Where(section => !string.IsNullOrWhiteSpace(section))
            .Select(section => section.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        NormalizeLaunchConfig(settings.LastLaunchGameConfig);
        foreach (var savedLaunchConfig in settings.SavedLaunchGameConfigs)
            NormalizeLaunchConfig(savedLaunchConfig.Config);

        NormalizeFilter(settings.CurrentFilter);
        foreach (var preset in settings.FilterPresets)
        {
            NormalizeFilter(preset);
        }

        return testingPathMigrated;
    }

    private static bool MigrateLegacyDefaultTestingVersionsPath(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ZandronumPath)
            || string.IsNullOrWhiteSpace(settings.ZandronumTestingPath))
        {
            return false;
        }

        string? stableDirectory;
        try
        {
            stableDirectory = Path.GetDirectoryName(settings.ZandronumPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(stableDirectory))
            return false;

        var legacyPath = Path.Combine(
            stableDirectory,
            PathResolver.LegacyTestingVersionsFolderName);
        if (!PathResolver.DirectoryPathsEqual(settings.ZandronumTestingPath, legacyPath))
            return false;

        var newPath = Path.Combine(stableDirectory, PathResolver.TestingVersionsFolderName);
        if (Directory.Exists(legacyPath))
        {
            if (Directory.Exists(newPath))
            {
                LoggingService.Instance.Warning(
                    $"Could not migrate the default testing folder because both '{legacyPath}' and '{newPath}' exist. Keeping the configured legacy path.");
                return false;
            }

            try
            {
                Directory.Move(legacyPath, newPath);
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Warning(
                    $"Could not rename the default testing folder from '{legacyPath}' to '{newPath}': {ex.Message}");
                return false;
            }
        }

        settings.ZandronumTestingPath = newPath;
        LoggingService.Instance.Info(
            $"Updated the default testing folder to '{newPath}'.");
        return true;
    }

    private static void NormalizeLaunchConfig(LaunchGameConfig? config)
    {
        if (config == null)
            return;

        config.PwadPaths ??= [];
        config.PwadEntries ??= [];
    }

    private static void ApplyLegacySettingsCompatibility(AppSettings settings, JsonElement settingsJson)
    {
        if (TryGetBooleanProperty(settingsJson, "verboseLogging", out _))
        {
            return;
        }

        if (TryGetBooleanProperty(settingsJson, "verboseMode", out var legacyVerboseMode) && legacyVerboseMode)
        {
            settings.VerboseLogging = true;
        }
    }

    private static bool TryGetBooleanProperty(JsonElement root, string propertyName, out bool value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = property.Value.GetBoolean();
                return true;
            }

            break;
        }

        value = false;
        return false;
    }

    private static List<TextMatchRule> NormalizeRules(List<TextMatchRule>? rules)
    {
        return (rules ?? [])
            .Where(rule => rule != null && !string.IsNullOrWhiteSpace(rule.Pattern))
            .Select(rule => new TextMatchRule
            {
                Pattern = rule.Pattern.Trim(),
                Mode = rule.Mode
            })
            .ToList();
    }

    private static void NormalizeFilter(ServerFilter filter)
    {
        filter.ServerNameFilter ??= string.Empty;
        filter.MapFilter ??= string.Empty;
        filter.RequireVersion ??= string.Empty;
        filter.IncludeGameModes ??= [];
        filter.ExcludeGameModes ??= [];
        filter.RequireWads ??= [];
        filter.IncludeAnyWads ??= [];
        filter.ExcludeWads ??= [];
        filter.IncludeCountries ??= [];
        filter.ExcludeCountries ??= [];
    }
    
    /// <summary>
    /// Loads connection history from history.json.
    /// Migrates from settings.json if history.json doesn't exist.
    /// </summary>
    private void LoadHistory()
    {
        try
        {
            if (File.Exists(_historyPath))
            {
                var json = File.ReadAllText(_historyPath);
                var loaded = JsonSerializer.Deserialize<ConnectionHistoryData>(json, JsonUtils.DefaultOptions);
                if (loaded != null)
                {
                    _historyData = loaded;
                }
            }
            else
            {
                // Migration: check if settings.json has legacy connectionHistory
                MigrateLegacyHistory();
            }
        }
        catch (Exception ex)
        {
            LoggingService.Instance.Warning($"Failed to load history: {ex.Message}");
        }
    }
    
    /// <summary>
    /// Migrates connection history from legacy settings.json format.
    /// </summary>
    private void MigrateLegacyHistory()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            
            var json = File.ReadAllText(_settingsPath);
            using var doc = JsonDocument.Parse(json);
            
            if (doc.RootElement.TryGetProperty("connectionHistory", out var historyElement))
            {
                var entries = JsonSerializer.Deserialize<List<ConnectionHistoryEntry>>(
                    historyElement.GetRawText(), JsonUtils.DefaultOptions);
                
                if (entries != null && entries.Count > 0)
                {
                    _historyData.Entries = entries;
                    SaveHistory();
                    LoggingService.Instance.Info($"Migrated {entries.Count} history entries to history.json");
                }
            }
        }
        catch (Exception ex)
        {
            LoggingService.Instance.Warning($"Failed to migrate legacy history: {ex.Message}");
        }
    }
    
    /// <summary>
    /// Loads domain settings from domain-settings.json.
    /// Migrates from settings.json if domain-settings.json doesn't exist.
    /// </summary>
    private void LoadDomainSettings()
    {
        try
        {
            if (File.Exists(_domainSettingsPath))
            {
                var json = File.ReadAllText(_domainSettingsPath);
                var loaded = JsonSerializer.Deserialize<DomainSettingsData>(json, JsonUtils.DefaultOptions);
                if (loaded != null)
                {
                    _domainSettingsData = loaded;

                    using var doc = JsonDocument.Parse(json);
                    var schemaVersion = doc.RootElement.TryGetProperty("schemaVersion", out var versionElement) &&
                                        versionElement.TryGetInt32(out var parsedVersion)
                        ? parsedVersion
                        : 1;

                    if (schemaVersion < CurrentDomainSettingsSchemaVersion)
                    {
                        var migratedCount = MigrateLegacySegmentSizeDefaults(_domainSettingsData.Domains);
                        _domainSettingsData.SchemaVersion = CurrentDomainSettingsSchemaVersion;
                        SaveDomainSettings();

                        LoggingService.Instance.Info(
                            migratedCount > 0
                                ? $"Migrated {migratedCount} domain Seg KB defaults from 256 to 0 (use global)"
                                : "Updated domain settings format");
                    }
                }
            }
            else
            {
                // Migration: check if settings.json has legacy domainThreadSettings
                MigrateLegacyDomainSettings();
            }
        }
        catch (Exception ex)
        {
            LoggingService.Instance.Warning($"Failed to load domain settings: {ex.Message}");
        }
    }
    
    /// <summary>
    /// Migrates domain settings from legacy settings.json format.
    /// </summary>
    private void MigrateLegacyDomainSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            
            var json = File.ReadAllText(_settingsPath);
            using var doc = JsonDocument.Parse(json);
            
            if (doc.RootElement.TryGetProperty("domainThreadSettings", out var domainElement))
            {
                var domains = JsonSerializer.Deserialize<Dictionary<string, DomainSettings>>(
                    domainElement.GetRawText(), JsonUtils.DefaultOptions);
                
                if (domains != null && domains.Count > 0)
                {
                    var migratedCount = MigrateLegacySegmentSizeDefaults(domains);
                    _domainSettingsData.Domains = domains;
                    _domainSettingsData.SchemaVersion = CurrentDomainSettingsSchemaVersion;
                    SaveDomainSettings();
                    LoggingService.Instance.Info(
                        $"Migrated {domains.Count} domain settings to domain-settings.json" +
                        (migratedCount > 0 ? $"; {migratedCount} Seg KB defaults now use the global value" : string.Empty));
                }
            }
        }
        catch (Exception ex)
        {
            LoggingService.Instance.Warning($"Failed to migrate legacy domain settings: {ex.Message}");
        }
    }

    private static int MigrateLegacySegmentSizeDefaults(Dictionary<string, DomainSettings> domains)
    {
        // Before schema v2, every new domain was persisted with 256 KB. That was
        // effectively the global default rather than an intentional override.
        // Preserve every other value, including genuine custom values such as 1024.
        var migratedCount = 0;
        foreach (var settings in domains.Values)
        {
            if (settings.MinSegmentSizeKb != 256)
                continue;

            settings.MinSegmentSizeKb = 0;
            migratedCount++;
        }

        return migratedCount;
    }

    public void Save()
    {
        if (_isLoading) return;
        AtomicWriteJson(_settingsPath, _settings);
    }
    
    /// <summary>
    /// Saves connection history to history.json.
    /// </summary>
    public void SaveHistory()
    {
        AtomicWriteJson(_historyPath, _historyData);
    }
    
    /// <summary>
    /// Saves domain settings to domain-settings.json.
    /// </summary>
    public void SaveDomainSettings()
    {
        AtomicWriteJson(_domainSettingsPath, _domainSettingsData);
    }

    private static void AtomicWriteJson<T>(string filePath, T data)
    {
        try
        {
            var json = JsonSerializer.Serialize(data, JsonUtils.DefaultOptions);
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var tempPath = filePath + ".tmp";
            var backupPath = filePath + ".bak";

            // Write to temp file first
            File.WriteAllText(tempPath, json);

            // If original exists, make a backup before replacing
            if (File.Exists(filePath))
            {
                if (File.Exists(backupPath))
                    File.Delete(backupPath);
                File.Move(filePath, backupPath);
            }

            // Atomically replace original with temp
            File.Move(tempPath, filePath);
        }
        catch (Exception ex)
        {
            LoggingService.Instance.Warning($"Failed to save {Path.GetFileName(filePath)}: {ex.Message}");
        }
    }

    public void NotifySettingChanged()
    {
        Save();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }
    
    /// <summary>
    /// Records a server connection in the history.
    /// Updates existing entry if found, or adds a new one.
    /// </summary>
    public void RecordConnection(string address, int port, string serverName, string? iwad = null, string? gameMode = null)
    {
        var fullAddress = $"{address}:{port}";
        
        // Find existing entry based on tracking mode
        ConnectionHistoryEntry? existing = _settings.HistoryTrackingMode switch
        {
            HistoryTrackingMode.ByServerName => _historyData.Entries.FirstOrDefault(
                h => h.ServerName.Equals(serverName, StringComparison.OrdinalIgnoreCase)),
            HistoryTrackingMode.Both => _historyData.Entries.FirstOrDefault(
                h => h.FullAddress.Equals(fullAddress, StringComparison.OrdinalIgnoreCase) &&
                     h.ServerName.Equals(serverName, StringComparison.OrdinalIgnoreCase)),
            _ => _historyData.Entries.FirstOrDefault(
                h => h.FullAddress.Equals(fullAddress, StringComparison.OrdinalIgnoreCase))
        };
        
        if (existing != null)
        {
            // Update existing entry
            existing.LastConnected = DateTime.UtcNow;
            existing.ConnectionCount++;
            existing.ServerName = serverName; // Update name in case it changed
            existing.IWAD = iwad;
            existing.GameMode = gameMode;
        }
        else
        {
            // Add new entry
            _historyData.Entries.Insert(0, new ConnectionHistoryEntry
            {
                Address = address,
                Port = port,
                ServerName = serverName,
                LastConnected = DateTime.UtcNow,
                ConnectionCount = 1,
                IWAD = iwad,
                GameMode = gameMode
            });
        }
        
        // Sort by most recent first
        _historyData.Entries = _historyData.Entries
            .OrderByDescending(h => h.LastConnected)
            .Take(_settings.MaxHistoryEntries)
            .ToList();
        
        SaveHistory();
    }
    
    /// <summary>
    /// Clears all connection history.
    /// </summary>
    public void ClearConnectionHistory()
    {
        _historyData.Entries.Clear();
        SaveHistory();
    }
}

/// <summary>
/// Application settings that are persisted to disk.
/// </summary>
public class AppSettings
{
    // Window state
    public int WindowX { get; set; } = 100;
    public int WindowY { get; set; } = 100;
    public int WindowWidth { get; set; } = 1200;
    public int WindowHeight { get; set; } = 800;
    public bool WindowMaximized { get; set; }

    // Column widths
    public Dictionary<string, int> ColumnWidths { get; set; } = new();

    /// <summary>
    /// Per-column visibility keyed by the stable server-list column key.
    /// Missing keys use the column's declared default.
    /// </summary>
    public Dictionary<string, bool> ServerListColumnVisibility { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Ordered server-list column keys. Empty means use the declared default
    /// order, which keeps older settings files compatible.
    /// </summary>
    public List<string> ServerListColumnOrder { get; set; } = [];

    // Sorting
    public int SortColumnIndex { get; set; } = 3; // Default: sort by Players (column 3)
    public bool SortAscending { get; set; } = false; // Default descending (most players first)

    /// <summary>
    /// Ordered server-list sort chain. Empty means migrate the legacy single
    /// SortColumnIndex/SortAscending settings.
    /// </summary>
    public List<ListSortSetting> ServerListSorts { get; set; } = [];

    /// <summary>
    /// Runtime-only marker distinguishing an intentionally empty sort chain from
    /// settings written before ordered server-list sorting was introduced.
    /// </summary>
    [JsonIgnore]
    public bool ServerListSortsConfigured { get; set; }

    // Filters
    public bool HideEmpty { get; set; }
    public bool TreatBotOnlyAsEmpty { get; set; }
    public bool HideFull { get; set; }
    public bool HidePassworded { get; set; }
    public int GameModeFilterIndex { get; set; }
    public string SearchText { get; set; } = string.Empty;

    // View options
    public bool ShowLogPanel { get; set; }
    public bool VerboseLogging { get; set; }
    public bool ColorizePlayerNames { get; set; } = true;
    public PlayerColumnDetails PlayerColumnDetails { get; set; } = new();

    // Behavior options
    public bool RefreshOnLaunch { get; set; } = true;
    public bool AutoRefresh { get; set; }
    public int AutoRefreshIntervalMinutes { get; set; } = 5;
    public int AutoRefreshFavoritesIntervalMinutes { get; set; } = 5;
    public bool AutoRefreshFavoritesUseFullRefreshTimer { get; set; } = true;
    public bool AutoRefreshFavoritesOnly { get; set; }

    // Panel sizes (splitter positions)
    public int MainSplitterDistance { get; set; } = 400;
    public int DetailsSplitterDistance { get; set; } = 200;
    public int LogSplitterDistance { get; set; } = 120;
    public int PanelLayoutVersion { get; set; }
    public int ServerDetailsColumnWidth { get; set; }
    public int WadsColumnWidth { get; set; }
    public int PlayersColumnWidth { get; set; }

    // Advanced filter
    public ServerFilter CurrentFilter { get; set; } = new();
    public List<ServerFilter> FilterPresets { get; set; } = [];

    // WAD settings
    public List<string> WadSearchPaths { get; set; } = [];
    public string WadDownloadPath { get; set; } = string.Empty;
    public List<string> DownloadSites { get; set; } = [];
    
    /// <summary>
    /// Number of concurrent hash verifications when joining a server.
    /// 0 = unlimited (all files at once), 1 = sequential, N = max N concurrent.
    /// </summary>
    public int HashVerificationConcurrency { get; set; } = 0; // Default: unlimited

    /// <summary>
    /// Controls whether ZScape performs local WAD MD5 verification before
    /// connecting to a server. Disabling this skips ZScape's preflight check;
    /// the game or server may still reject mismatched content.
    /// </summary>
    public bool EnableWadHashVerification { get; set; } = true;

    /// <summary>
    /// Reuses completed local WAD MD5 calculations when the file still has the
    /// same path, identity, size, and timestamps. The cached MD5 is always
    /// compared to the server's full expected hash before joining.
    /// </summary>
    public bool EnableWadHashCache { get; set; } = true;
    
    // Download concurrency settings
    /// <summary>Maximum concurrent file downloads in total. 0 = unlimited.</summary>
    public int MaxConcurrentDownloads { get; set; } = 0;
    
    /// <summary>Maximum domains to download from simultaneously. 0 = unlimited.</summary>
    public int MaxConcurrentDomains { get; set; } = 8;
    
    /// <summary>Global maximum threads per file. 0 = no global limit (use per-domain settings).</summary>
    public int MaxThreadsPerFile { get; set; } = 0;

    /// <summary>
    /// Hard ceiling for aggregate download connections to one server. Adaptive
    /// domains may test above their last known budget, but never above this cap.
    /// </summary>
    public int MaxThreadsPerDomain { get; set; } = 32;
    
    /// <summary>Default minimum segment size in KB for new domains.</summary>
    public int DefaultMinSegmentSizeKb { get; set; } = 256;
    
    // Zandronum executable paths
    public string ZandronumPath { get; set; } = string.Empty;
    public string ZandronumTestingPath { get; set; } = string.Empty;

    /// <summary>
    /// Controls the optional, post-exit synchronization of
    /// zandronum-{current-user}.ini files between configured Zandronum
    /// versions. It is disabled by default and never watches arbitrary
    /// Zandronum processes.
    /// </summary>
    public ZandronumConfigSyncSettings ZandronumConfigSync { get; set; } = new();
    
    // Server query settings
    /// <summary>Interval in milliseconds between sending server queries. Lower = faster but more aggressive.</summary>
    public int QueryIntervalMs { get; set; } = 5;
    
    /// <summary>Maximum concurrent server queries. 0 = unlimited.</summary>
    public int MaxConcurrentQueries { get; set; } = 50;
    
    /// <summary>Number of retry attempts for failed server queries.</summary>
    public int QueryRetryAttempts { get; set; } = 2;
    
    /// <summary>Delay in milliseconds between retry attempts.</summary>
    public int QueryRetryDelayMs { get; set; } = 2000;
    
    /// <summary>Number of retry attempts for master server queries.</summary>
    public int MasterServerRetryCount { get; set; } = 3;
    
    /// <summary>Number of consecutive failures before marking a server as offline.</summary>
    public int ConsecutiveFailuresBeforeOffline { get; set; } = 3;
    
    // Favorites system
    /// <summary>Set of favorite server addresses (IP:Port format).</summary>
    public HashSet<string> FavoriteServers { get; set; } = [];

    /// <summary>Server-name rules that mark servers as favorites without pinning them by address.</summary>
    public List<TextMatchRule> FavoriteServerNameRules { get; set; } = [];

    /// <summary>Server-name rules that hide matching servers from the main list.</summary>
    public List<TextMatchRule> HiddenServerNameRules { get; set; } = [];
    
    /// <summary>Manually added server addresses for servers not from master list.</summary>
    public List<ManualServerEntry> ManualServers { get; set; } = [];
    
    /// <summary>Whether to show the favorites column in the server list.</summary>
    public bool ShowFavoritesColumn { get; set; } = true;
    
    /// <summary>Whether to show only favorite servers.</summary>
    public bool ShowFavoritesOnly { get; set; }

    // Appearance
    /// <summary>Clock used for local times in the interface.</summary>
    public ClockFormat TimeFormat { get; set; } = ClockFormat.SystemDefault;

    /// <summary>Application theme (Dark or Light).</summary>
    public AppTheme Theme { get; set; } = AppTheme.Dark;

    /// <summary>Identifies which theme to load (built-in "Dark"/"Light" or user theme filename).</summary>
    public string? ThemeId { get; set; }

    /// <summary>Accent color name (e.g., "Blue", "Green", "Orange").</summary>
    public string Accent { get; set; } = "Blue";

    /// <summary>UI mode: Standard or BigUI (HTPC-style fullscreen layout for d-pad / controller input).</summary>
    public UIMode UIMode { get; set; } = UIMode.Standard;

    /// <summary>How clicking the favorite star in the server list should behave for non-favorited servers.</summary>
    public FavoriteStarClickBehavior FavoriteStarClickBehavior { get; set; } = FavoriteStarClickBehavior.AskEveryTime;
    
    /// <summary>Row height in pixels for the server list. Range: 18-60.</summary>
    public int ServerListRowHeight { get; set; } = 26;
    
    // Server Alerts
    /// <summary>Enable alerts when favorite servers come online with players.</summary>
    public bool EnableFavoriteServerAlerts { get; set; }
    
    /// <summary>Enable alerts when manually added servers come online with players.</summary>
    public bool EnableManualServerAlerts { get; set; }
    
    /// <summary>Minimum number of players to trigger an alert (0 = any players).</summary>
    public int AlertMinPlayers { get; set; } = 1;

    /// <summary>Preferred notification presentation. Native uses OS notifications when available, then falls back to custom popups.</summary>
    public NotificationDisplayMode AlertNotificationMode { get; set; } = NotificationDisplayMode.Native;

    /// <summary>Screen corner used for custom in-app alert popups.</summary>
    public CustomNotificationCorner CustomNotificationCorner { get; set; } = CustomNotificationCorner.BottomRight;

    /// <summary>How long custom in-app alert popups stay visible in seconds. 0 means until dismissed.</summary>
    public int CustomNotificationDurationSeconds { get; set; } = 15;
    
    /// <summary>Interval in seconds between alert checks when window is not focused.</summary>
    public int AlertCheckIntervalSeconds { get; set; } = 60;
    
    // Connection History (settings only - actual history is in history.json)
    /// <summary>Maximum number of history entries to keep.</summary>
    public int MaxHistoryEntries { get; set; } = 50;
    
    /// <summary>How to identify unique servers in history: by address or server name.</summary>
    public HistoryTrackingMode HistoryTrackingMode { get; set; } = HistoryTrackingMode.ByAddress;
    
    // Download Dialog
    /// <summary>
    /// Behavior for missing WAD downloads when joining a server.
    /// Most values control when the download dialog closes after a successful join download.
    /// </summary>
    public DownloadDialogBehavior DownloadDialogBehavior { get; set; } = DownloadDialogBehavior.CloseOnSuccess;

    /// <summary>
    /// How optional PWADs should be handled when joining a server.
    /// </summary>
    public OptionalPwadDownloadMode OptionalPwadDownloadMode { get; set; } = OptionalPwadDownloadMode.AskEachTime;

    /// <summary>
    /// Optional PWAD file names that should default to skipped when prompting,
    /// and should be excluded from auto-download mode.
    /// </summary>
    public List<string> SkippedOptionalPwads { get; set; } = [];
    
    // Screenshot consolidation
    /// <summary>Enable automatic screenshot consolidation from testing versions.</summary>
    public bool EnableScreenshotMonitoring { get; set; }
    
    /// <summary>
    /// Path where screenshots should be consolidated.
    /// If empty, defaults to "Screenshots" folder in the Zandronum root directory.
    /// </summary>
    public string ScreenshotConsolidationPath { get; set; } = string.Empty;
    
    // Update settings
    /// <summary>Update behavior mode.</summary>
    public UpdateBehavior UpdateBehavior { get; set; } = UpdateBehavior.CheckAndDownload;
    
    /// <summary>Automatically restart to install updates (only when safe).</summary>
    public bool AutoRestartForUpdates { get; set; } = false;
    
    /// <summary>Update check interval value.</summary>
    public int UpdateCheckIntervalValue { get; set; } = 1;
    
    /// <summary>Unit for update check interval.</summary>
    public UpdateIntervalUnit UpdateCheckIntervalUnit { get; set; } = UpdateIntervalUnit.Days;
    
    /// <summary>Gets the update check interval in hours.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int UpdateCheckIntervalHours => UpdateCheckIntervalUnit switch
    {
        UpdateIntervalUnit.Hours => UpdateCheckIntervalValue,
        UpdateIntervalUnit.Days => UpdateCheckIntervalValue * 24,
        UpdateIntervalUnit.Weeks => UpdateCheckIntervalValue * 24 * 7,
        _ => 24
    };
    
    /// <summary>Last time an update check was performed.</summary>
    public DateTime LastUpdateCheck { get; set; } = DateTime.MinValue;
    
    /// <summary>GitHub repository owner for update checks.</summary>
    public string GitHubOwner { get; set; } = "RaymondTracer";
    
    /// <summary>GitHub repository name for update checks.</summary>
    public string GitHubRepo { get; set; } = "ZScape";

    /// <summary>Last-used settings from the Launch Game dialog. Persisted across sessions.</summary>
    public LaunchGameConfig? LastLaunchGameConfig { get; set; }

    /// <summary>Named saved launch-game configurations.</summary>
    public List<NamedLaunchGameConfig> SavedLaunchGameConfigs { get; set; } = [];
}

/// <summary>
/// Unit for update check intervals.
/// </summary>
public enum UpdateIntervalUnit
{
    Hours = 0,
    Days = 1,
    Weeks = 2
}

/// <summary>
/// Defines how the application handles updates.
/// </summary>
public enum UpdateBehavior
{
    /// <summary>Never check for updates.</summary>
    Disabled = 0,
    
    /// <summary>Check for updates and notify, but don't download automatically.</summary>
    CheckOnly = 1,
    
    /// <summary>Check and download updates, prompt user to install.</summary>
    CheckAndDownload = 2
}

/// <summary>
/// Represents a manually added server entry.
/// </summary>
public class ManualServerEntry
{
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; } = 10666;
    public string? CustomName { get; set; }
    public bool IsFavorite { get; set; } = true;
    
    public string FullAddress => $"{Address}:{Port}";
}

/// <summary>
/// Represents a server connection history entry.
/// </summary>
public class ConnectionHistoryEntry
{
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; } = 10666;
    public string ServerName { get; set; } = string.Empty;
    public DateTime LastConnected { get; set; } = DateTime.UtcNow;
    public int ConnectionCount { get; set; } = 1;
    public string? IWAD { get; set; }
    public string? GameMode { get; set; }
    
    public string FullAddress => $"{Address}:{Port}";
}

/// <summary>
/// Container for connection history stored in history.json.
/// </summary>
public class ConnectionHistoryData
{
    public List<ConnectionHistoryEntry> Entries { get; set; } = [];
}

/// <summary>
/// Container for domain settings stored in domain-settings.json.
/// </summary>
public class DomainSettingsData
{
    public int SchemaVersion { get; set; } = 2;
    public Dictionary<string, DomainSettings> Domains { get; set; } = new();
}

/// <summary>Persisted list-view sort descriptor.</summary>
public sealed class ListSortSetting
{
    public string ColumnKey { get; set; } = string.Empty;
    public bool Ascending { get; set; }
}

/// <summary>
/// Defines how connection history identifies unique servers.
/// </summary>
public enum HistoryTrackingMode
{
    /// <summary>Track by server IP:Port address. Different addresses = different entries.</summary>
    ByAddress = 0,
    
    /// <summary>Track by server name. Same name = same entry even if address changes.</summary>
    ByServerName = 1,
    
    /// <summary>Track by both address and name. Records exact entries without merging.</summary>
    Both = 2
}

/// <summary>
/// Defines how clicking the favorite star should add new favorites.
/// </summary>
public enum FavoriteStarClickBehavior
{
    /// <summary>Prompt the user to choose address or server name favorite behavior.</summary>
    AskEveryTime = 0,

    /// <summary>Add explicit IP:Port favorites directly from the star button.</summary>
    Address = 1,

    /// <summary>Add exact server-name favorites directly from the star button.</summary>
    ServerName = 2
}

/// <summary>
/// Defines how missing WAD downloads behave during server join.
/// Most values control when the download dialog closes after a successful join download.
/// </summary>
public enum DownloadDialogBehavior
{
    /// <summary>Always stay open until user closes manually.</summary>
    StayOpen = 0,
    
    /// <summary>Auto-close only if all downloads succeed.</summary>
    CloseOnSuccess = 1,
    
    /// <summary>Auto-close on success only if the application window is focused.</summary>
    CloseOnSuccessIfFocused = 2,
    
    /// <summary>Auto-close on success after a brief delay to show results.</summary>
    CloseOnSuccessAfterDelay = 3,

    /// <summary>
    /// Skip the review prompt for required WADs and begin downloading them immediately.
    /// Optional PWADs still follow the separate optional PWAD policy.
    /// </summary>
    AutoDownloadRequiredWads = 4,
    
    /// <summary>Legacy value retained for settings compatibility; treated as CloseOnSuccess.</summary>
    AlwaysClose = 5
}

/// <summary>
/// Defines how optional PWADs should be handled during server join.
/// </summary>
public enum OptionalPwadDownloadMode
{
    /// <summary>Ask which optional PWADs to download each time.</summary>
    AskEachTime = 0,

    /// <summary>Automatically download optional PWADs unless they are in the skipped list.</summary>
    AlwaysDownload = 1,

    /// <summary>Never download optional PWADs during server join.</summary>
    NeverDownload = 2
}
