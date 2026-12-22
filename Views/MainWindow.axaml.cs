using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ZScape.Controls;
using ZScape.Models;
using ZScape.Services;
using ZScape.Utilities;

namespace ZScape.Views;

/// <summary>
/// Main application window for ZScape - Zandronum Server Browser.
/// </summary>
public partial class MainWindow : Window
{
    private const int CurrentPanelLayoutVersion = 1;
    private const int DefaultDetailsPanelHeight = 200;
    private const int DefaultLogPanelHeight = 120;

    private const string FavoriteColumnKey = "favorite";
    private const string NameColumnKey = "name";
    private const string PlayersColumnKey = "players";
    private const string PingColumnKey = "ping";
    private const string MapColumnKey = "map";
    private const string ModeColumnKey = "mode";
    private const string IwadColumnKey = "iwad";
    private const string AddressColumnKey = "address";
    private const string CountryColumnKey = "country";
    private const string WadsColumnKey = "wads";
    private const string VersionColumnKey = "version";
    private const string BotsColumnKey = "bots";
    private const string SpectatorsColumnKey = "spectators";

    private readonly ServerBrowserService _browserService = new();
    private readonly LoggingService _logger = LoggingService.Instance;
    private readonly SettingsService _settings = SettingsService.Instance;
    private readonly ServerRowHeightPresentation _rowHeightPresentation =
        new(() => SettingsService.Instance.Settings.ServerListRowHeight);
    private readonly WadManager _wadManager = WadManager.Instance;
    private readonly NotificationService _notificationService = NotificationService.Instance;
    private readonly ScreenshotMonitorService _screenshotMonitor = ScreenshotMonitorService.Instance;
    private readonly ZandronumStableReleaseService _stableReleaseService = ZandronumStableReleaseService.Instance;
    private readonly GameControllerService _controller = GameControllerService.Instance;
    private readonly DispatcherTimer _autoRefreshTimer = new();
    private readonly DispatcherTimer _favoritesRefreshTimer = new();
    private readonly DispatcherTimer _countdownTimer = new();
    private readonly DispatcherTimer _alertTimer = new();
    private readonly DispatcherTimer _logFlushTimer = new();
    private readonly DispatcherTimer _waybarTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool _readingWaybar;
    private readonly DispatcherTimer _serverListUpdateTimer = new();
    private DateTime? _nextAutoRefreshTime;
    private DateTime? _nextFavoritesRefreshTime;
    private DateTime? _lastRefreshTime;

    private ServerInfo? _selectedServer;
    private bool _isCalculatingWadHash;
    private bool _isJoiningServer;
    private bool _isUpdatingWadHashCacheExclusion;
    private readonly List<ListViewSortDescriptor> _sortDescriptors =
    [
        new(2, PlayersColumnKey, false),
        new(1, NameColumnKey, true)
    ];
    private bool _isInitializing = true;
    private bool _synchronizingListPreferences;
    private BigUIShell? _bigUIShell;

    // Server alert state tracking
    private readonly Dictionary<string, ServerAlertState> _serverAlertStates = new();

    // Update notification panel
    private Border? _updateNotificationPanel;
    private bool _isInstallingUpdate;

    // Throttle for server updates
    private bool _serverListNeedsUpdate = false;
    private readonly ServerUpdateBatch _pendingServerUpdates = new();
    private string? _wadListServerAddress;
    private string? _playerListServerAddress;
    private List<WadListRequirement>? _displayedWadRequirements;
    private CancellationTokenSource? _wadListLookupCancellation;
    private readonly SemaphoreSlim _wadListLookupGate = new(1, 1);

    // Throttle for log updates
    private readonly List<LogEntry> _pendingLogEntries = [];
    private readonly object _logLock = new();

    // Custom control references (initialized after InitializeComponent)
    private LogPanelControl? _logControl;
    private MenuItem? ToggleAddressFavoriteMenuItem;
    private MenuItem? ToggleNameFavoriteMenuItem;
    private MenuItem? OpenServerUrlMenuItem;
    private MenuItem? CopyServerUrlMenuItem;
    private MenuItem? LocateWadFileMenuItem;
    private MenuItem? CalculateWadHashMenuItem;
    private MenuItem? ToggleWadHashCachingMenuItem;

    // Observable collections for data binding
    public ObservableCollection<ServerViewModel> Servers { get; private set; } = [];
    public ObservableCollection<PlayerViewModel> Players { get; } = [];
    public ObservableCollection<WadViewModel> Wads { get; } = [];
    public ObservableCollection<string> GameModes { get; } = [];
    public ObservableCollection<LogEntryViewModel> LogEntries { get; } = [];

    public MainWindow()
    {
        // Start with a fresh log on each launch
        var debugPath = Path.Combine(AppContext.BaseDirectory, "debug.log");
        if (File.Exists(debugPath))
        {
            File.Delete(debugPath);
        }

        // Set DataContext BEFORE InitializeComponent so bindings work
        DataContext = this;

        InitializeComponent();

        // Set ItemsSource for controls (backup in case XAML binding didn't work)
        SetupItemsSources();

        // Initialize game mode filter
        GameModes.Add("All Modes");
        foreach (GameModeType mode in Enum.GetValues<GameModeType>())
        {
            if (mode != GameModeType.Unknown)
            {
                var gm = GameMode.FromType(mode);
                GameModes.Add(gm.Name);
            }
        }

        SubscribeToEvents();
        SetupControllerInput();
        _notificationService.AttachWindow(this);

        // Apply dark title bar on Windows
        if (OperatingSystem.IsWindows())
        {
            Opened += (_, _) =>
            {
                var handle = TryGetPlatformHandle();
                if (handle is not null)
                    DarkModeHelper.ApplyDarkTitleBar(handle.Handle);
            };
        }

        // Load settings after UI is ready
        Dispatcher.UIThread.Post(async () =>
        {
            UpdateServerState? setupPrefetchedServerState = null;

            // Check for first-time setup
            if (!_settings.SettingsFileExists)
            {
                setupPrefetchedServerState = await ShowFirstTimeSetupAsync();
            }

            // Auto-detect paths if not configured
            AutoDetectPaths();

            LoadSettings();
            await Task.Run(() => LoadWadSettings(_settings.Settings));
            ApplyUIMode();
            _controller.StartPolling();
            _isInitializing = false;

            // Start screenshot monitoring
            _screenshotMonitor.StartMonitoring();

            if (setupPrefetchedServerState != null)
            {
                _logger.Info("Using server list prefetched during first-time setup...");
                await _browserService.ResumeFromStateAsync(setupPrefetchedServerState);
                UpdateAutoRefreshStatus();
                UpdateServerList();
                UpdateStatusBar();
            }
            else if (_settings.Settings.RefreshOnLaunch)
            {
                _ = RefreshServersAsync();
            }

            // Check for updates in the background
            _ = CheckForUpdatesAsync();
        }, DispatcherPriority.Background);
    }

    // NOTE: InitializeComponent is auto-generated by Avalonia source generator
    // Do not define a custom one - it will conflict with the generated code

    private void SetupItemsSources()
    {
        // Initialize the server list view with columns
        SetupServerListView();
        SetupPlayerListView();
        SetupWadListView();

        _logControl = this.FindControl<LogPanelControl>("LogControl");
        var gameModeCombo = this.FindControl<PersistentComboBox>("GameModeComboBox");

        PlayersListControl.ItemsSource = Players;
        WadsListControl.ItemsSource = Wads;
        WadsListControl.RowsUpdated += (_, _) =>
        {
            if (_wadListLookupCancellation == null)
                WadsLabel.Text = $"WADs ({Wads.Count})";
        };

        if (_logControl != null)
        {
            _logControl.ItemsSource = LogEntries;
        }
        else
        {
            _logger.Warning("LogControl not found during setup");
        }

        if (gameModeCombo != null)
        {
            gameModeCombo.ItemsSource = GameModes;
            gameModeCombo.SelectedIndex = 0;
        }
    }

    private void SetupWadListView()
    {
        WadsListControl.SelectionMode = ListViewSelectionMode.Single;
        WadsListControl.RowHeight = 22;
        WadsListControl.SuppressHandCursor = true;
        WadsListControl.FillLastVisibleColumn = true;

        WadsListControl.AddColumn(new ListViewColumn
        {
            Key = "status",
            Header = "Status",
            HeaderToolTip = "[FOUND] means the WAD is available locally. [CACHED] means a valid cached local MD5 also matches this server's expected hash. MISMATCH means they differ.",
            Width = 76,
            MinWidth = 60,
            IsFixedWidth = true,
            CanUserHide = false,
            CellContentFactory = CreateWadStatusCell
        });
        WadsListControl.AddColumn(new ListViewColumn
        {
            Key = "name",
            Header = "File",
            Width = 180,
            MinWidth = 10,
            CanUserHide = false,
            BindingPath = nameof(WadViewModel.Name),
            TextTrimming = TextTrimming.CharacterEllipsis,
            AutoSizeTextPath = nameof(WadViewModel.Name)
        });

        WadsListControl.Build(ListViewOverflowMode.Fill);

        var contextMenu = new ContextMenu();
        WadsListControl.RowContextMenuOpening += WadsListContextMenu_Opening;

        LocateWadFileMenuItem = new MenuItem { Header = "_Locate File" };
        LocateWadFileMenuItem.Click += LocateWadFileMenuItem_Click;
        contextMenu.Items.Add(LocateWadFileMenuItem);

        var copyFileNameMenuItem = new MenuItem { Header = "Copy File _Name" };
        copyFileNameMenuItem.Click += CopyWadFileNameMenuItem_Click;
        contextMenu.Items.Add(copyFileNameMenuItem);

        contextMenu.Items.Add(new Separator());

        // This action deliberately distinguishes an initial cache calculation
        // from a forced refresh, so the menu tells the user whether the file
        // already has a valid cached MD5.
        CalculateWadHashMenuItem = new MenuItem
        {
            Header = WadHashActions.NoSelection.CalculateHeader,
            IsEnabled = false
        };
        CalculateWadHashMenuItem.Click += CalculateWadHashMenuItem_Click;
        contextMenu.Items.Add(CalculateWadHashMenuItem);

        // The shared list control prepares this dynamic label immediately
        // before opening the row menu. Keep a readable disabled default so a
        // future preparation failure never creates a blank menu item.
        ToggleWadHashCachingMenuItem = new MenuItem
        {
            Header = WadHashActions.NoSelection.ToggleExclusionHeader,
            IsEnabled = false
        };
        ToggleWadHashCachingMenuItem.Click += ToggleWadHashCachingMenuItem_Click;
        contextMenu.Items.Add(ToggleWadHashCachingMenuItem);

        WadsListControl.ContextMenu = contextMenu;
    }

    private static Control CreateWadStatusCell()
    {
        var text = new TextBlock
        {
            Padding = new Thickness(6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        text.Bind(TextBlock.TextProperty, new Binding(nameof(WadViewModel.Status)));
        text.Bind(TextBlock.ForegroundProperty, new Binding(nameof(WadViewModel.StatusColor)));
        return text;
    }

    private void WadsListContextMenu_Opening(
        object? sender,
        System.ComponentModel.CancelEventArgs e)
    {
        var target = GetWadContextMenuTarget();
        if (target == null || !Wads.Contains(target))
        {
            e.Cancel = true;
            return;
        }

        var localPath = target.LocalPath;
        var hasLocalFile = !string.IsNullOrWhiteSpace(localPath);
        // LocalPath is published only after the background lookup has initialized
        // the cache; missing/queued rows must not initialize it from menu opening.
        var actions = hasLocalFile
            ? WadHashCacheService.Instance.GetActionsForFiles([localPath!],
                _isCalculatingWadHash || _isUpdatingWadHashCacheExclusion)
            : WadHashActions.NoSelection;
        if (LocateWadFileMenuItem != null)
            LocateWadFileMenuItem.IsEnabled = hasLocalFile;
        if (CalculateWadHashMenuItem != null)
        {
            CalculateWadHashMenuItem.IsEnabled = actions.CanCalculate;
            CalculateWadHashMenuItem.Header = actions.CalculateHeader;
            ToolTip.SetTip(CalculateWadHashMenuItem, actions.CalculateToolTip);
        }
        if (ToggleWadHashCachingMenuItem != null)
        {
            ToggleWadHashCachingMenuItem.IsEnabled = actions.CanToggleExclusion;
            ToggleWadHashCachingMenuItem.Header = actions.ToggleExclusionHeader;
            ToolTip.SetTip(ToggleWadHashCachingMenuItem, actions.ToggleExclusionToolTip);
        }
    }

    private WadViewModel? GetWadContextMenuTarget()
    {
        var selectedWads = WadsListControl.SelectedItems.OfType<WadViewModel>().ToList();
        return selectedWads.Count == 1 ? selectedWads[0] : null;
    }

    private async void LocateWadFileMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var wad = GetWadContextMenuTarget();
        if (wad == null)
            return;

        var filePath = wad.LocalPath;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            StatusLabel.Text = $"{wad.Name} is not available locally.";
            _logger.Warning($"Could not locate server WAD because it is unavailable: {wad.Name}");
            return;
        }

        var result = await FileManagerService.LocateFileAsync(filePath);
        StatusLabel.Text = result.Succeeded
            ? $"Located {Path.GetFileName(filePath)}."
            : $"Could not locate {Path.GetFileName(filePath)}: {result.ErrorMessage ?? "unknown error"}";

        if (result.Succeeded)
            _logger.Info($"Located server WAD in file manager: {filePath}");
        else
            _logger.Warning($"Could not locate server WAD {filePath}: {result.ErrorMessage ?? "unknown error"}");
    }

    private async void CopyWadFileNameMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var wad = GetWadContextMenuTarget();
        if (wad == null)
            return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
            return;

        await clipboard.SetTextAsync(wad.Name);
        _logger.Info($"Copied server WAD file name to clipboard: {wad.Name}");
    }

    private async void ToggleWadHashCachingMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var wad = GetWadContextMenuTarget();
        if (wad == null || _isCalculatingWadHash || _isUpdatingWadHashCacheExclusion)
            return;

        var filePath = wad.LocalPath;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            StatusLabel.Text = $"{wad.Name} is not available locally.";
            return;
        }

        var hashCache = WadHashCacheService.Instance;
        var actions = hashCache.GetActionsForFiles([filePath]);
        if (!actions.CanToggleExclusion) return;
        var shouldExclude = actions.ShouldExclude;
        _isUpdatingWadHashCacheExclusion = true;
        StatusLabel.Text = shouldExclude
            ? $"Excluding {wad.Name} from hash caching..."
            : $"Allowing {wad.Name} to be hash-cached...";

        try
        {
            await hashCache.SetHashCachingExcludedAsync([filePath], shouldExclude);

            // Rebuild the short status list from the current server so a
            // previously [CACHED] row immediately becomes [FOUND] when its
            // cached MD5 is excluded.
            if (_selectedServer != null)
                DisplayWadList(_selectedServer, forceRefresh: true);

            StatusLabel.Text = shouldExclude
                ? $"{wad.Name} will not be hash-cached. Server hash verification remains enabled."
                : $"{wad.Name} can be hash-cached again on the next verification or cache pass.";
            _logger.Info(
                $"{(shouldExclude ? "Excluded" : "Allowed")} server WAD {wad.Name} "
                + $"{(shouldExclude ? "from" : "for")} hash caching.");
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Could not update WAD hash-cache preference: {ex.Message}";
            _logger.Warning($"Could not update WAD hash-cache preference for {wad.Name}: {ex.Message}");
        }
        finally
        {
            _isUpdatingWadHashCacheExclusion = false;
        }
    }

    private async void CalculateWadHashMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var wad = GetWadContextMenuTarget();
        if (wad == null || _isCalculatingWadHash || _isUpdatingWadHashCacheExclusion)
            return;

        var filePath = wad.LocalPath;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            StatusLabel.Text = $"{wad.Name} is not available locally.";
            return;
        }

        var hashCache = WadHashCacheService.Instance;
        var actions = hashCache.GetActionsForFiles([filePath]);
        if (!actions.CanCalculate)
        {
            StatusLabel.Text = actions.CalculateToolTip;
            return;
        }

        _isCalculatingWadHash = true;
        StatusLabel.Text = actions.IsRecalculation
            ? $"Recalculating cached MD5 for {wad.Name}..."
            : $"Calculating MD5 for {wad.Name}...";

        try
        {
            var completed = await hashCache.CalculateAndCacheHashAsync(filePath, CancellationToken.None);
            var result = completed.HashResult;
            var cachedHash = completed.CachedHash;

            if (!result.IsSuccess)
            {
                StatusLabel.Text = $"Could not calculate {wad.Name}: "
                    + (result.ErrorMessage ?? "unknown read error");
                return;
            }

            // Rebuild from the selected server so [FOUND], [CACHED], and
            // MISMATCH reflect the new cache result immediately.
            if (_selectedServer != null)
                DisplayWadList(_selectedServer, forceRefresh: true);

            StatusLabel.Text = cachedHash == null
                ? $"{wad.Name} changed while its MD5 was calculated; no cache entry was saved."
                : completed.WasRecalculation
                    ? $"Recalculated cached MD5 for {wad.Name}."
                    : $"Calculated and cached MD5 for {wad.Name}.";
            _logger.Info(
                $"{(completed.WasRecalculation ? "Recalculated" : "Calculated")} cached MD5 for server WAD {wad.Name}.");
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Could not calculate {wad.Name}: {ex.Message}";
            _logger.Warning($"Could not calculate cached MD5 for server WAD {wad.Name}: {ex.Message}");
        }
        finally
        {
            _isCalculatingWadHash = false;
        }
    }

    private void SetupServerListView()
    {
        ConfigureServerListColumns(ServerListView, bigUi: false);
        ServerListView.ItemsSource = Servers;

        // Set up row-specific context menu actions.
        var contextMenu = new ContextMenu();
        ServerListView.RowContextMenuOpening += ServerContextMenu_Opening;

        var connectItem = new MenuItem { Header = "_Connect", FontWeight = FontWeight.Bold };
        connectItem.Click += ConnectMenuItem_Click;
        contextMenu.Items.Add(connectItem);

        var downloadItem = new MenuItem { Header = "_Download WADs..." };
        downloadItem.Click += DownloadWadsMenuItem_Click;
        contextMenu.Items.Add(downloadItem);

        contextMenu.Items.Add(new Separator());

        OpenServerUrlMenuItem = new MenuItem { Header = "_Open URL" };
        OpenServerUrlMenuItem.Click += OpenServerUrlMenuItem_Click;
        contextMenu.Items.Add(OpenServerUrlMenuItem);

        CopyServerUrlMenuItem = new MenuItem { Header = "Copy _URL" };
        CopyServerUrlMenuItem.Click += CopyServerUrlMenuItem_Click;
        contextMenu.Items.Add(CopyServerUrlMenuItem);

        contextMenu.Items.Add(new Separator());

        var copyConnectItem = new MenuItem { Header = "Copy Connect C_ommand" };
        copyConnectItem.Click += CopyConnectMenuItem_Click;
        contextMenu.Items.Add(copyConnectItem);

        var copyAddressItem = new MenuItem { Header = "Copy _Address" };
        copyAddressItem.Click += CopyAddressMenuItem_Click;
        contextMenu.Items.Add(copyAddressItem);

        contextMenu.Items.Add(new Separator());

        var refreshItem = new MenuItem { Header = "_Refresh Server" };
        refreshItem.Click += RefreshServerMenuItem_Click;
        contextMenu.Items.Add(refreshItem);

        ToggleAddressFavoriteMenuItem = new MenuItem { Header = "Add _Address to Favorites" };
        ToggleAddressFavoriteMenuItem.Click += ToggleFavoriteAddressMenuItem_Click;
        contextMenu.Items.Add(ToggleAddressFavoriteMenuItem);

        ToggleNameFavoriteMenuItem = new MenuItem { Header = "Add Server _Name to Favorites" };
        ToggleNameFavoriteMenuItem.Click += ToggleFavoriteNameMenuItem_Click;
        contextMenu.Items.Add(ToggleNameFavoriteMenuItem);

        contextMenu.Items.Add(new Separator());

        var addServerItem = new MenuItem { Header = "_Add Server..." };
        addServerItem.Click += AddServerMenuItem_Click;
        contextMenu.Items.Add(addServerItem);

        ServerListView.ContextMenu = contextMenu;

        // Wire up row events
        ServerListView.RowPressed += OnServerRowPressed;
        ServerListView.RowDoubleTapped += OnServerRowDoubleTapped;
        ServerListView.SelectionChanged += OnServerSelectionChanged;
    }

    private void SetupPlayerListView()
    {
        PlayersListControl.SelectionMode = ListViewSelectionMode.None;
        PlayersListControl.RowHeight = 22;
        PlayersListControl.SuppressHandCursor = true;
        // Let the long, variable-width names yield space when the vertical
        // scrollbar takes its gutter, keeping score, ping and status visible.
        PlayersListControl.FillLastVisibleColumn = false;

        PlayersListControl.AddColumn(new ListViewColumn
        {
            Key = "name",
            Header = "Name",
            Width = 220,
            IsStar = true,
            MinWidth = 10,
            CanUserHide = false,
            AutoSizeTextPath = nameof(PlayerViewModel.DisplayName),
            CellContentFactory = CreatePlayerNameCell
        });
        PlayersListControl.AddColumn(new ListViewColumn
        {
            Key = "score",
            Header = "Score",
            Width = 55,
            MinWidth = 10,
            CanUserHide = false,
            BindingPath = nameof(PlayerViewModel.Score)
        });
        PlayersListControl.AddColumn(new ListViewColumn
        {
            Key = "ping",
            Header = "Ping",
            Width = 50,
            MinWidth = 10,
            CanUserHide = false,
            BindingPath = nameof(PlayerViewModel.Ping)
        });
        PlayersListControl.AddColumn(new ListViewColumn
        {
            Key = "team",
            Header = "Team",
            Width = 85,
            MinWidth = 10,
            CanUserHide = false,
            AutoSizeTextPath = nameof(PlayerViewModel.Team),
            CellContentFactory = CreatePlayerTeamCell
        });

        PlayersListControl.Build(ListViewOverflowMode.AutoScroll);
    }

    private static Control CreatePlayerNameCell()
    {
        var parts = new ItemsControl
        {
            ItemsPanel = new FuncTemplate<Panel?>(() =>
                new StackPanel { Orientation = Orientation.Horizontal }),
            ItemTemplate = new FuncDataTemplate<ColoredSegmentViewModel>(
                (_, _) =>
                {
                    var text = new TextBlock
                    {
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    text.Bind(
                        TextBlock.TextProperty,
                        new Binding(nameof(ColoredSegmentViewModel.Text)));
                    text.Bind(
                        TextBlock.ForegroundProperty,
                        new Binding(nameof(ColoredSegmentViewModel.Color)));
                    return text;
                })
        };
        parts.Bind(
            ItemsControl.ItemsSourceProperty,
            new Binding(nameof(PlayerViewModel.ColoredNameParts)));
        return parts;
    }

    private static Control CreatePlayerTeamCell()
    {
        var text = new TextBlock
        {
            Padding = new Thickness(4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        text.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(PlayerViewModel.Team)));
        text.Bind(
            TextBlock.ForegroundProperty,
            new Binding(nameof(PlayerViewModel.TeamColor)));
        return text;
    }

    private void ConfigureServerListColumns(ResizableListView list, bool bigUi)
    {
        list.RowBaseBackgroundPath = "RowBackground";
        list.RowHeightPath = bigUi ? null : "RowHeight";
        if (bigUi)
            list.RowHeight = 48;

        list.AddColumn(new ListViewColumn
        {
            Key = FavoriteColumnKey,
            Header = "",
            Width = bigUi ? 36 : 30,
            MinWidth = bigUi ? 36 : 30,
            IsFixedWidth = true,
            CanUserHide = false,
            CellContentFactory = () => CreateFavoriteCell(bigUi ? 36 : 30)
        });

        list.AddColumn(new ListViewColumn
        {
            Key = NameColumnKey,
            Header = "Server Name",
            Width = bigUi ? 420 : 300,
            IsStar = true,
            MinWidth = 10,
            CanSort = true,
            CanUserHide = false,
            AutoSizeTextPath = nameof(ServerViewModel.Name),
            AutoSizeExtraWidth = 26,
            CellContentFactory = CreateServerNameCell
        });

        list.AddColumn(new ListViewColumn
        {
            Key = PlayersColumnKey,
            Header = "Players",
            HeaderToolTip = "Shows occupied client slots / maximum client slots (for example, 4/32). Optional p, c, b, and s details can be enabled in Settings > General > Player Column Details without changing the familiar p (c) layout.",
            Width = bigUi ? 140 : 115,
            MinWidth = 10,
            BindingPath = "PlayersDisplay",
            CanSort = true,
            DefaultSortDescending = true
        });

        list.AddColumn(new ListViewColumn
        {
            Key = PingColumnKey,
            Header = "Ping",
            Width = bigUi ? 80 : 60,
            MinWidth = 10,
            BindingPath = "Ping",
            CanSort = true
        });

        list.AddColumn(new ListViewColumn
        {
            Key = MapColumnKey,
            Header = "Map",
            Width = bigUi ? 120 : 100,
            MinWidth = 10,
            CanSort = true,
            AutoSizeTextPath = nameof(ServerViewModel.Map),
            CellContentFactory = () => CreateSearchCell("Map")
        });

        list.AddColumn(new ListViewColumn
        {
            Key = ModeColumnKey,
            Header = "Mode",
            Width = bigUi ? 100 : 80,
            MinWidth = 10,
            CanSort = true,
            AutoSizeTextPath = nameof(ServerViewModel.GameModeDisplay),
            CellContentFactory = () => CreateSearchCell("GameModeDisplay")
        });

        list.AddColumn(new ListViewColumn
        {
            Key = IwadColumnKey,
            Header = "IWAD",
            Width = bigUi ? 120 : 100,
            MinWidth = 10,
            CanSort = true,
            AutoSizeTextPath = nameof(ServerViewModel.IWAD),
            CellContentFactory = () => CreateSearchCell("IWAD")
        });

        list.AddColumn(new ListViewColumn
        {
            Key = AddressColumnKey,
            Header = "Address",
            Width = bigUi ? 180 : 140,
            MinWidth = 10,
            CanSort = true,
            AutoSizeTextPath = nameof(ServerViewModel.AddressDisplay),
            CellContentFactory = () => CreateSearchCell("AddressDisplay")
        });

        list.AddColumn(new ListViewColumn
        {
            Key = CountryColumnKey,
            Header = "Country",
            Width = 100,
            MinWidth = 10,
            IsVisibleByDefault = false,
            CanSort = true,
            AutoSizeTextPath = nameof(ServerViewModel.Country),
            CellContentFactory = () => CreateSearchCell("Country")
        });

        list.AddColumn(new ListViewColumn
        {
            Key = WadsColumnKey,
            Header = "WADs",
            Width = 260,
            MinWidth = 10,
            IsVisibleByDefault = false,
            CanSort = true,
            AutoSizeTextPath = nameof(ServerViewModel.WadsDisplay),
            CellContentFactory = () => CreateSearchCell("WadsDisplay")
        });

        list.AddColumn(new ListViewColumn
        {
            Key = VersionColumnKey,
            Header = "Version",
            Width = 220,
            MinWidth = 10,
            IsVisibleByDefault = false,
            CanSort = true,
            AutoSizeTextPath = nameof(ServerViewModel.GameVersion),
            CellContentFactory = () => CreateSearchCell("GameVersion")
        });

        list.AddColumn(new ListViewColumn
        {
            Key = BotsColumnKey,
            Header = "Bots",
            Width = 60,
            MinWidth = 10,
            IsVisibleByDefault = false,
            BindingPath = "BotCount",
            CanSort = true,
            DefaultSortDescending = true
        });

        list.AddColumn(new ListViewColumn
        {
            Key = SpectatorsColumnKey,
            Header = "Spectators",
            Width = 85,
            MinWidth = 10,
            IsVisibleByDefault = false,
            BindingPath = "SpectatorCount",
            CanSort = true,
            DefaultSortDescending = true
        });

        // Keep the reset order explicit and keyed. Changing this one list
        // changes the default for both the standard and Big UI server lists;
        // a user's dragged order is persisted separately.
        list.SetDefaultColumnOrder([
            FavoriteColumnKey,
            NameColumnKey,
            PlayersColumnKey,
            PingColumnKey,
            MapColumnKey,
            ModeColumnKey,
            IwadColumnKey,
            AddressColumnKey,
            CountryColumnKey,
            WadsColumnKey,
            VersionColumnKey,
            BotsColumnKey,
            SpectatorsColumnKey
        ]);

        list.Build(ListViewOverflowMode.AutoScroll);
        list.SetSortDescriptors(_sortDescriptors);
        list.SortRequested += ServerListView_SortRequested;
        list.ColumnVisibilityChanged += ServerListView_ColumnVisibilityChanged;
        list.ColumnOrderChanged += ServerListView_ColumnOrderChanged;
        if (ReferenceEquals(list, ServerListView))
            PopulateServerListColumnsMenu();
    }

    private Control CreateFavoriteCell(double width)
    {
        var button = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Width = width
        };
        button.Bind(Button.IsVisibleProperty, new Avalonia.Data.Binding("ShowFavoritesColumn"));
        var icon = new TextBlock { FontSize = width > 30 ? 16 : 14 };
        icon.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding("FavoriteIcon"));
        icon.Bind(TextBlock.ForegroundProperty, new Avalonia.Data.Binding("FavoriteColor"));
        button.Content = icon;
        button.Click += FavoriteButton_Click;
        return button;
    }

    private static Control CreateServerNameCell()
    {
        var panel = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(4, 0)
        };

        var viewbox = new Viewbox
        {
            Width = 14,
            Height = 14,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        viewbox.Bind(Viewbox.IsVisibleProperty, new Avalonia.Data.Binding("IsPassworded"));
        viewbox.Child = new Avalonia.Controls.Shapes.Path
        {
            Fill = ThemeService.GetBrush("PasswordLockBrush", "#FFCC00"),
            Data = Avalonia.Media.Geometry.Parse(
                "M 12 2 C 9.79 2 8 3.79 8 6 L 8 8 L 6 8 C 4.9 8 4 8.9 4 10 L 4 20 C 4 21.1 4.9 22 6 22 L 18 22 C 19.1 22 20 21.1 20 20 L 20 10 C 20 8.9 19.1 8 18 8 L 16 8 L 16 6 C 16 3.79 14.21 2 12 2 Z M 10 6 C 10 4.9 10.9 4 12 4 C 13.1 4 14 4.9 14 6 L 14 8 L 10 8 Z M 12 17 C 10.9 17 10 16.1 10 15 C 10 13.9 10.9 13 12 13 C 13.1 13 14 13.9 14 15 C 14 16.1 13.1 17 12 17 Z")
        };

        var textBlock = new SearchHighlightTextBlock
        {
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        textBlock.Bind(
            SearchHighlightTextBlock.SourceTextProperty,
            new Avalonia.Data.Binding("Name"));
        textBlock.Bind(
            SearchHighlightTextBlock.SearchTextProperty,
            new Avalonia.Data.Binding("SearchText"));
        Grid.SetColumn(textBlock, 1);

        panel.Children.Add(viewbox);
        panel.Children.Add(textBlock);
        return panel;
    }

    private static Control CreateSearchCell(string bindingPath)
    {
        var textBlock = new SearchHighlightTextBlock
        {
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Padding = new Thickness(4, 0)
        };
        textBlock.Bind(
            SearchHighlightTextBlock.SourceTextProperty,
            new Avalonia.Data.Binding(bindingPath));
        textBlock.Bind(
            SearchHighlightTextBlock.SearchTextProperty,
            new Avalonia.Data.Binding("SearchText"));
        return textBlock;
    }

    private void PopulateServerListColumnsMenu()
    {
        if (ServerListColumnsMenuItem == null)
            return;

        ServerListColumnsMenuItem.Items.Clear();
        for (var i = 0; i < ServerListView.Columns.Count; i++)
        {
            var column = ServerListView.Columns[i];
            if (!column.CanUserHide || string.IsNullOrWhiteSpace(column.Header))
                continue;

            var columnIndex = i;
            var item = new MenuItem
            {
                Header = column.Header,
                Icon = ServerListView.IsColumnVisible(i)
                    ? new TextBlock { Text = "\u2713" }
                    : null
            };
            item.Click += (_, _) => ServerListView.SetColumnVisible(
                columnIndex,
                !ServerListView.IsColumnVisible(columnIndex));
            ServerListColumnsMenuItem.Items.Add(item);
        }
    }

    #region Event Subscriptions

    private void SubscribeToEvents()
    {
        _browserService.RefreshStarted += BrowserService_RefreshStarted;
        _browserService.RefreshProgress += BrowserService_RefreshProgress;
        _browserService.RefreshCompleted += BrowserService_RefreshCompleted;
        _browserService.ServerUpdated += BrowserService_ServerUpdated;
        _browserService.ServerListChanged += BrowserService_ServerListChanged;
        _logger.LogAdded += Logger_LogAdded;

        // Log flush timer - uses DispatcherTimer to integrate with UI event loop
        _logFlushTimer.Interval = TimeSpan.FromMilliseconds(150);
        _logFlushTimer.Tick += (_, _) => ProcessPendingLogEntries();
        _logFlushTimer.Start();
        if (SystemClock.WatchWaybar)
        {
            _waybarTimer.Tick += RefreshWaybarClock;
            Opened += (_, _) =>
            {
                _waybarTimer.Start();
                RefreshWaybarClock(null, EventArgs.Empty);
            };
        }

        // Server list update timer - batches updates to avoid blocking UI
        _serverListUpdateTimer.Interval = TimeSpan.FromMilliseconds(300);
        _serverListUpdateTimer.Tick += ServerListUpdateTimer_Tick;
        _serverListUpdateTimer.Start();

        // Auto-refresh timers
        _autoRefreshTimer.Tick += AutoRefreshTimer_Tick;
        _favoritesRefreshTimer.Tick += FavoritesRefreshTimer_Tick;

        // Countdown display timer (1-second tick)
        _countdownTimer.Interval = TimeSpan.FromSeconds(1);
        _countdownTimer.Tick += CountdownTimer_Tick;

        // Alert timer for background server monitoring
        _alertTimer.Tick += AlertTimer_Tick;
        UpdateAlertTimerSettings();

        // Alert notification click handler
        _notificationService.AlertClicked += NotificationService_AlertClicked;

        // Update service events
        var updateService = UpdateService.Instance;
        updateService.UpdateAvailable += UpdateService_UpdateAvailable;
        updateService.UpdateReady += UpdateService_UpdateReady;
        updateService.InstallRequested += UpdateService_InstallRequested;
        updateService.IsApplicationBusy = () => _browserService.IsRefreshing;
        updateService.GetServerState = _browserService.GetServerState;
        updateService.SaveStateWithProgress = updateService.SaveServerStateAsync;

        MainSplitter.DragCompleted += (_, _) => PersistPanelLayoutAfterDrag();
        LogSplitter.DragCompleted += (_, _) => PersistPanelLayoutAfterDrag();
        DetailsSplitter1.DragCompleted += (_, _) => PersistPanelLayoutAfterDrag();
        DetailsSplitter2.DragCompleted += (_, _) => PersistPanelLayoutAfterDrag();
    }

    private void AutoRefreshTimer_Tick(object? sender, EventArgs e)
    {
        if (!_settings.Settings.AutoRefresh)
        {
            return;
        }

        _nextAutoRefreshTime = DateTime.UtcNow.Add(_autoRefreshTimer.Interval);
        if (FavoritesUseFullRefreshTimer() && _nextAutoRefreshTime.HasValue)
        {
            _nextFavoritesRefreshTime = _nextAutoRefreshTime.Value;
        }

        UpdateAutoRefreshStatus();
        if (_browserService.IsRefreshing)
        {
            return;
        }

        _ = RefreshServersAsync();
    }

    private void FavoritesRefreshTimer_Tick(object? sender, EventArgs e)
    {
        if (!_settings.Settings.AutoRefreshFavoritesOnly)
        {
            return;
        }

        _nextFavoritesRefreshTime = DateTime.UtcNow.Add(_favoritesRefreshTimer.Interval);
        UpdateAutoRefreshStatus();
        if (_browserService.IsRefreshing)
        {
            return;
        }

        _ = RefreshFavoriteServersAsync();
    }

    private void CountdownTimer_Tick(object? sender, EventArgs e)
    {
        if (_browserService.IsRefreshing)
            return;

        UpdateAutoRefreshStatus();
    }

    private void UpdateAutoRefreshTimers()
    {
        _autoRefreshTimer.Stop();
        _favoritesRefreshTimer.Stop();
        _countdownTimer.Stop();
        _nextAutoRefreshTime = null;
        _nextFavoritesRefreshTime = null;

        var fullEnabled = _settings.Settings.AutoRefresh;
        var favoritesEnabled = _settings.Settings.AutoRefreshFavoritesOnly;
        var fullIntervalMinutes = NormalizeRefreshIntervalMinutes(_settings.Settings.AutoRefreshIntervalMinutes);
        var favoritesIntervalMinutes = GetEffectiveFavoritesRefreshIntervalMinutes();

        if (fullEnabled)
        {
            _autoRefreshTimer.Interval = TimeSpan.FromMinutes(fullIntervalMinutes);
            _autoRefreshTimer.Start();
            _nextAutoRefreshTime = DateTime.UtcNow.AddMinutes(fullIntervalMinutes);
            _logger.Info($"Auto-refresh enabled: every {fullIntervalMinutes} minutes");
        }
        else
        {
            _logger.Info("Auto-refresh disabled");
        }

        if (favoritesEnabled)
        {
            if (FavoritesUseFullRefreshTimer() && _nextAutoRefreshTime.HasValue)
            {
                _nextFavoritesRefreshTime = _nextAutoRefreshTime.Value;
                _logger.Info($"Favorites auto-refresh enabled: using the full refresh timer ({fullIntervalMinutes} minutes)");
            }
            else
            {
                _favoritesRefreshTimer.Interval = TimeSpan.FromMinutes(favoritesIntervalMinutes);
                _favoritesRefreshTimer.Start();
                _nextFavoritesRefreshTime = DateTime.UtcNow.AddMinutes(favoritesIntervalMinutes);
                _logger.Info($"Favorites auto-refresh enabled: every {favoritesIntervalMinutes} minutes");
            }
        }
        else
        {
            _logger.Info("Favorites auto-refresh disabled");
        }

        if (fullEnabled || favoritesEnabled)
        {
            _countdownTimer.Start();
        }

        UpdateAutoRefreshStatus();
    }

    private static int NormalizeRefreshIntervalMinutes(int intervalMinutes)
    {
        return intervalMinutes < 1 ? 5 : intervalMinutes;
    }

    private int GetEffectiveFavoritesRefreshIntervalMinutes()
    {
        if (_settings.Settings.AutoRefreshFavoritesUseFullRefreshTimer)
        {
            return NormalizeRefreshIntervalMinutes(_settings.Settings.AutoRefreshIntervalMinutes);
        }

        return NormalizeRefreshIntervalMinutes(_settings.Settings.AutoRefreshFavoritesIntervalMinutes);
    }

    private bool FavoritesUseFullRefreshTimer()
    {
        return _settings.Settings.AutoRefreshFavoritesOnly
            && _settings.Settings.AutoRefreshFavoritesUseFullRefreshTimer
            && _settings.Settings.AutoRefresh;
    }

    private void UpdateAutoRefreshStatus()
    {
        if (StatusLabel == null)
        {
            return;
        }

        if (_browserService.IsRefreshing)
        {
            return;
        }

        if (_settings.Settings.AutoRefresh && _settings.Settings.AutoRefreshFavoritesOnly && FavoritesUseFullRefreshTimer() && _nextAutoRefreshTime.HasValue)
        {
            StatusLabel.Text = $"Ready (next full/favorites refresh in {FormatRefreshCountdown(_nextAutoRefreshTime.Value)})";
            return;
        }

        if (_settings.Settings.AutoRefresh && _nextAutoRefreshTime.HasValue && _settings.Settings.AutoRefreshFavoritesOnly && _nextFavoritesRefreshTime.HasValue)
        {
            StatusLabel.Text = $"Ready (next full refresh in {FormatRefreshCountdown(_nextAutoRefreshTime.Value)} | favorites in {FormatRefreshCountdown(_nextFavoritesRefreshTime.Value)})";
            return;
        }

        if (_settings.Settings.AutoRefresh && _nextAutoRefreshTime.HasValue)
        {
            StatusLabel.Text = $"Ready (next full refresh in {FormatRefreshCountdown(_nextAutoRefreshTime.Value)})";
            return;
        }

        if (_settings.Settings.AutoRefreshFavoritesOnly && _nextFavoritesRefreshTime.HasValue)
        {
            StatusLabel.Text = $"Ready (next favorites refresh in {FormatRefreshCountdown(_nextFavoritesRefreshTime.Value)})";
            return;
        }

        if (StatusLabel.Text?.StartsWith("Ready") == true)
        {
            StatusLabel.Text = "Ready";
        }
    }

    private static string FormatRefreshCountdown(DateTime nextRefreshTime)
    {
        var remaining = nextRefreshTime - DateTime.UtcNow;
        if (remaining.TotalSeconds < 0)
        {
            remaining = TimeSpan.Zero;
        }

        return $"{(int)remaining.TotalMinutes}:{remaining.Seconds:D2}";
    }

    #endregion

    #region Settings

    /// <summary>
    /// Loads settings and applies them to UI controls.
    /// When restoreWindowLayout is false (e.g. after Preferences dialog), skips
    /// window position/size, sorting, filters, search text, and splitter positions
    /// since those reflect the user's current session state, not Preferences changes.
    /// </summary>
    private void LoadSettings(bool restoreWindowLayout = true)
    {
        var settings = _settings.Settings;

        if (restoreWindowLayout)
        {
            // Window position and size - only on initial load
            if (settings.WindowX >= 0 && settings.WindowY >= 0)
            {
                Position = new PixelPoint(settings.WindowX, settings.WindowY);
            }
            if (settings.WindowWidth > 0 && settings.WindowHeight > 0)
            {
                Width = settings.WindowWidth;
                Height = settings.WindowHeight;
            }
            if (settings.WindowMaximized)
            {
                WindowState = WindowState.Maximized;
            }

            // Sorting - restore the ordered chain, migrating older single-sort settings.
            RestoreServerListSorts(settings);

            // Restore the keyed column order before widths and visibility. This
            // keeps every preference attached to the column itself, not an old
            // numeric index.
            if (settings.ServerListColumnOrder.Count > 0)
                ServerListView.SetColumnOrder(settings.ServerListColumnOrder);

            // Restore user-sized pixel columns. The Server Name column remains
            // a dynamic rightmost fill column so it consumes unused viewport space.
            if (settings.ColumnWidths.Count > 0)
            {
                for (int i = 0; i < ServerListView.Columns.Count; i++)
                {
                    var col = ServerListView.Columns[i];
                    if (col.IsFixedWidth
                        || ServerListView.IsColumnFillColumn(i)
                        || string.IsNullOrEmpty(col.Header))
                    {
                        continue;
                    }
                    if ((settings.ColumnWidths.TryGetValue(col.Key, out int savedWidth)
                         || settings.ColumnWidths.TryGetValue(col.Header, out savedWidth))
                        && savedWidth > 0)
                    {
                        ServerListView.SetColumnWidth(i, new GridLength(savedWidth));
                    }
                }
            }

            RestoreServerListColumnVisibility(settings);

            // Filters - only on initial load (user changes these live during session)
            if (HideEmptyCheckBox != null) HideEmptyCheckBox.IsChecked = settings.HideEmpty;
            if (HideBotOnlyCheckBox != null) HideBotOnlyCheckBox.IsChecked = settings.TreatBotOnlyAsEmpty;
            if (HideFullCheckBox != null) HideFullCheckBox.IsChecked = settings.HideFull;
            if (HidePasswordedCheckBox != null) HidePasswordedCheckBox.IsChecked = settings.HidePassworded;
            if (FavoritesOnlyCheckBox != null) FavoritesOnlyCheckBox.IsChecked = settings.ShowFavoritesOnly;
            if (GameModeComboBox != null && settings.GameModeFilterIndex >= 0 && settings.GameModeFilterIndex < GameModes.Count)
            {
                GameModeComboBox.SelectedIndex = settings.GameModeFilterIndex;
            }
            if (SearchBox != null) SearchBox.Text = settings.SearchText ?? "";

            RestorePanelLayout(settings);
        }

        // View menu check states - always refresh these
        UpdateMenuCheckMark(ShowLogPanelMenuItem, settings.ShowLogPanel);
        UpdateMenuCheckMark(VerboseLoggingMenuItem, settings.VerboseLogging);
        UpdateMenuCheckMark(ShowFavoritesColumnMenuItem, settings.ShowFavoritesColumn);
        UpdateMenuCheckMark(RefreshOnLaunchMenuItem, settings.RefreshOnLaunch);
        UpdateMenuCheckMark(AutoRefreshMenuItem, settings.AutoRefresh);
        UpdateMenuCheckMark(AutoRefreshFavoritesOnlyMenuItem, settings.AutoRefreshFavoritesOnly);

        // Apply visible state for favorites column
        UpdateFavoritesColumnVisibility(settings.ShowFavoritesColumn);

        // Apply verbose logging to logger
        _logger.VerboseMode = settings.VerboseLogging;
        UpdateRowHeights();

        // Auto-refresh timers
        UpdateAutoRefreshTimers();

        UpdateAlertTimerSettings();

    }

    private void LoadWadSettings(AppSettings settings, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // WAD settings
        var searchPaths = settings.WadSearchPaths ?? [];
        _wadManager.SetSearchPaths(searchPaths);
        _wadManager.DownloadPath = !string.IsNullOrEmpty(settings.WadDownloadPath)
            ? settings.WadDownloadPath
            : System.IO.Path.Combine(AppContext.BaseDirectory, "WADs");

        // Set executable folders for WAD discovery
        var exePaths = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrEmpty(settings.ZandronumPath))
            exePaths.Add(settings.ZandronumPath);
        _wadManager.SetExecutableFolders(exePaths);
        _wadManager.RefreshCache(cancellationToken);
    }

    private void RestoreServerListSorts(AppSettings settings)
    {
        var restored = new List<ListViewSortDescriptor>();
        var savedSorts = settings.ServerListSorts ?? [];
        foreach (var setting in savedSorts)
        {
            var index = GetServerColumnIndex(setting.ColumnKey);
            if (index >= 0 && restored.All(item => item.ColumnIndex != index))
            {
                restored.Add(new ListViewSortDescriptor(
                    index,
                    ServerListView.Columns[index].Key,
                    setting.Ascending));
            }
        }

        var shouldUseDefaultSort =
            restored.Count == 0
            && (!settings.ServerListSortsConfigured
                || savedSorts.Count > 0);
        if (shouldUseDefaultSort)
        {
            var legacyKey = settings.SortColumnIndex switch
            {
                2 => NameColumnKey,
                3 => PlayersColumnKey,
                4 => PingColumnKey,
                5 => MapColumnKey,
                6 => ModeColumnKey,
                7 => IwadColumnKey,
                8 => AddressColumnKey,
                _ => PlayersColumnKey
            };
            var legacyIndex = GetServerColumnIndex(legacyKey);
            restored.Add(new ListViewSortDescriptor(
                legacyIndex,
                legacyKey,
                settings.SortColumnIndex is >= 2 and <= 8
                    ? settings.SortAscending
                    : false));

            if (!legacyKey.Equals(NameColumnKey, StringComparison.OrdinalIgnoreCase))
            {
                restored.Add(new ListViewSortDescriptor(
                    GetServerColumnIndex(NameColumnKey),
                    NameColumnKey,
                    true));
            }
        }

        _sortDescriptors.Clear();
        _sortDescriptors.AddRange(restored);
        ServerListView.SetSortDescriptors(_sortDescriptors);
        _bigUIShell?.ServerListView.SetSortDescriptors(_sortDescriptors);
    }

    private void RestoreServerListColumnVisibility(AppSettings settings)
    {
        for (var i = 0; i < ServerListView.Columns.Count; i++)
        {
            var column = ServerListView.Columns[i];
            var visible = column.Key == FavoriteColumnKey
                ? settings.ShowFavoritesColumn
                : settings.ServerListColumnVisibility.TryGetValue(
                    column.Key,
                    out var savedVisibility)
                    ? savedVisibility
                    : column.IsVisibleByDefault;
            ServerListView.SetColumnVisible(i, visible);
            _bigUIShell?.ServerListView.SetColumnVisible(column.Key, visible);
        }
    }

    private int GetServerColumnIndex(string columnKey)
    {
        for (var i = 0; i < ServerListView.Columns.Count; i++)
        {
            if (ServerListView.Columns[i].Key.Equals(
                    columnKey,
                    StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static int GetLegacySortIndex(string columnKey)
    {
        return columnKey switch
        {
            NameColumnKey => 2,
            PlayersColumnKey => 3,
            PingColumnKey => 4,
            MapColumnKey => 5,
            ModeColumnKey => 6,
            IwadColumnKey => 7,
            AddressColumnKey => 8,
            _ => 3
        };
    }

    private void UpdateMenuCheckMark(MenuItem? menuItem, bool isChecked)
    {
        if (menuItem == null) return;
        menuItem.Icon = isChecked ? new TextBlock { Text = "\u2713" } : null;
    }

    private void SetLogPanelVisible(bool visible)
    {
        if (LogPanel != null) LogPanel.IsVisible = visible;
        if (LogSplitter != null) LogSplitter.IsVisible = visible;

        var grid = MainContentGrid;
        if (grid != null && grid.RowDefinitions.Count >= 5)
        {
            // The server list is the only flexible row. Details and log retain
            // their saved pixel heights, so toggling the log cannot redistribute
            // space into the details/WADs/players panel.
            grid.RowDefinitions[0].Height = GridLength.Star;
            grid.RowDefinitions[2].Height = new GridLength(
                GetSavedPanelHeight(
                    _settings.Settings.DetailsSplitterDistance,
                    DefaultDetailsPanelHeight,
                    grid.RowDefinitions[2].MinHeight));
            grid.RowDefinitions[3].Height = visible ? new GridLength(5) : new GridLength(0);
            grid.RowDefinitions[3].MinHeight = 0;
            grid.RowDefinitions[4].Height = visible
                ? new GridLength(
                    GetSavedPanelHeight(
                        _settings.Settings.LogSplitterDistance,
                        DefaultLogPanelHeight,
                        50))
                : new GridLength(0);
            grid.RowDefinitions[4].MinHeight = visible ? 50 : 0;
        }
    }

    private void RestorePanelLayout(AppSettings settings)
    {
        // Older builds saved whichever star redistribution happened to be on
        // screen, including a zero log height when the log was hidden. Reset
        // that unreliable state once, then persist the user's adjustments.
        if (settings.PanelLayoutVersion < CurrentPanelLayoutVersion)
        {
            settings.DetailsSplitterDistance = DefaultDetailsPanelHeight;
            settings.LogSplitterDistance = DefaultLogPanelHeight;
            settings.PanelLayoutVersion = CurrentPanelLayoutVersion;
        }

        RestoreDetailsPanelColumns(settings);
        SetLogPanelVisible(settings.ShowLogPanel);
    }

    private static double GetSavedPanelHeight(
        int savedHeight,
        int fallbackHeight,
        double minimumHeight) =>
        Math.Max(
            minimumHeight,
            savedHeight > 0 ? savedHeight : fallbackHeight);

    private void RestoreDetailsPanelColumns(AppSettings settings)
    {
        var columns = DetailsPanelGrid?.ColumnDefinitions;
        if (columns == null
            || columns.Count < 5
            || settings.ServerDetailsColumnWidth <= 0
            || settings.WadsColumnWidth <= 0
            || settings.PlayersColumnWidth <= 0)
        {
            return;
        }

        // Saved pixel widths are used as star weights. This recreates the same
        // proportions at the saved window size and scales cleanly if the window
        // or monitor size changes.
        columns[0].Width = new GridLength(
            settings.ServerDetailsColumnWidth,
            GridUnitType.Star);
        columns[2].Width = new GridLength(
            settings.WadsColumnWidth,
            GridUnitType.Star);
        columns[4].Width = new GridLength(
            settings.PlayersColumnWidth,
            GridUnitType.Star);
    }

    private void CapturePanelLayout()
    {
        var settings = _settings.Settings;
        var mainGrid = MainContentGrid;
        if (mainGrid != null && mainGrid.RowDefinitions.Count >= 5)
        {
            var serverHeight = mainGrid.RowDefinitions[0].ActualHeight;
            var detailsHeight = mainGrid.RowDefinitions[2].ActualHeight;
            var logHeight = mainGrid.RowDefinitions[4].ActualHeight;

            if (serverHeight > 0)
                settings.MainSplitterDistance = (int)Math.Round(serverHeight);
            if (detailsHeight > 0)
                settings.DetailsSplitterDistance = (int)Math.Round(detailsHeight);
            if (LogPanel?.IsVisible == true && logHeight > 0)
                settings.LogSplitterDistance = (int)Math.Round(logHeight);
        }

        var columns = DetailsPanelGrid?.ColumnDefinitions;
        if (columns != null && columns.Count >= 5)
        {
            var serverDetailsWidth = columns[0].ActualWidth;
            var wadsWidth = columns[2].ActualWidth;
            var playersWidth = columns[4].ActualWidth;
            if (serverDetailsWidth > 0
                && wadsWidth > 0
                && playersWidth > 0)
            {
                settings.ServerDetailsColumnWidth =
                    (int)Math.Round(serverDetailsWidth);
                settings.WadsColumnWidth = (int)Math.Round(wadsWidth);
                settings.PlayersColumnWidth =
                    (int)Math.Round(playersWidth);
            }
        }

        settings.PanelLayoutVersion = CurrentPanelLayoutVersion;
    }

    private void PersistPanelLayoutAfterDrag()
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_isInitializing)
                    return;

                CapturePanelLayout();
                RestoreDetailsPanelColumns(_settings.Settings);
                SetLogPanelVisible(_settings.Settings.ShowLogPanel);
                _settings.Save();
            },
            DispatcherPriority.Background);
    }

    private void SaveSettings()
    {
        if (_isInitializing) return;

        var settings = _settings.Settings;

        // Window state
        if (WindowState == WindowState.Normal)
        {
            settings.WindowX = Position.X;
            settings.WindowY = Position.Y;
            settings.WindowWidth = (int)Width;
            settings.WindowHeight = (int)Height;
        }
        settings.WindowMaximized = WindowState == WindowState.Maximized;

        // Sorting
        settings.ServerListSorts = _sortDescriptors
            .Select(descriptor => new ListSortSetting
            {
                ColumnKey = descriptor.ColumnKey,
                Ascending = descriptor.Ascending
            })
            .ToList();
        settings.ServerListSortsConfigured = true;
        if (_sortDescriptors.Count > 0)
        {
            settings.SortColumnIndex = GetLegacySortIndex(_sortDescriptors[0].ColumnKey);
            settings.SortAscending = _sortDescriptors[0].Ascending;
        }

        // Column widths
        settings.ColumnWidths.Clear();
        for (int i = 0; i < ServerListView.Columns.Count; i++)
        {
            var col = ServerListView.Columns[i];
            if (col.IsFixedWidth
                || ServerListView.IsColumnFillColumn(i)
                || string.IsNullOrEmpty(col.Header))
            {
                continue;
            }
            var actualWidth = (int)ServerListView.GetColumnWidth(i);
            if (actualWidth > 0)
                settings.ColumnWidths[col.Key] = actualWidth;
        }

        settings.ServerListColumnOrder = ServerListView.ColumnOrder.ToList();

        settings.ServerListColumnVisibility.Clear();
        for (var i = 0; i < ServerListView.Columns.Count; i++)
        {
            var column = ServerListView.Columns[i];
            settings.ServerListColumnVisibility[column.Key] =
                ServerListView.IsColumnVisible(i);
        }

        // Filters
        settings.HideEmpty = HideEmptyCheckBox?.IsChecked ?? false;
        settings.TreatBotOnlyAsEmpty = HideBotOnlyCheckBox?.IsChecked ?? false;
        settings.HideFull = HideFullCheckBox?.IsChecked ?? false;
        settings.HidePassworded = HidePasswordedCheckBox?.IsChecked ?? false;
        settings.ShowFavoritesOnly = FavoritesOnlyCheckBox?.IsChecked ?? false;
        settings.GameModeFilterIndex = GameModeComboBox?.SelectedIndex ?? 0;
        settings.SearchText = SearchBox?.Text ?? "";

        // WAD configuration is owned by settings editors, not the runtime
        // discovery snapshot (which can contain defaults or unavailable roots).
        CapturePanelLayout();

        _settings.Save();
    }

    #endregion

    #region Server Refresh

    private async Task RefreshServersAsync()
    {
        try
        {
            await _browserService.RefreshAsync();
        }
        catch (Exception ex)
        {
            _logger.Error($"Refresh failed: {ex.Message}");
        }
    }

    private async Task RefreshFavoriteServersAsync()
    {
        try
        {
            await _browserService.RefreshFavoritesAsync();
        }
        catch (Exception ex)
        {
            _logger.Error($"Favorites refresh failed: {ex.Message}");
        }
    }

    private void UpdateServerList(ISet<string>? changedAddresses = null)
    {
        var allServers = _browserService.Servers.ToList();
        var filtered = ApplyFilters(allServers);
        filtered = SortServers(filtered);
        var searchText = GetCurrentSearchText();
        var manualAddresses = _settings.Settings.ManualServers
            .Select(m => m.FullAddress)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Build map of new server data by address for efficient lookup
        var newServerMap = new Dictionary<string, (ServerInfo Server, FavoriteMatchResult FavoriteMatch, bool IsManual)>();
        for (int i = 0; i < filtered.Count; i++)
        {
            var server = filtered[i];
            var address = ServerRuleUtility.GetServerAddress(server);
            var favoriteMatch = GetFavoriteMatch(server);
            var isManual = manualAddresses.Contains(address);
            newServerMap[address] = (server, favoriteMatch, isManual);
        }

        // Build expected order of addresses
        var expectedOrder = filtered.Select(s => $"{s.Address}:{s.Port}").ToList();
        var expectedPositions = new Dictionary<string, int>();
        for (int i = 0; i < expectedOrder.Count; i++)
        {
            expectedPositions[expectedOrder[i]] = i;
        }

        // Update existing items in-place, track which addresses are handled
        var existingAddresses = new HashSet<string>();
        for (int i = Servers.Count - 1; i >= 0; i--)
        {
            var vm = Servers[i];
            if (newServerMap.TryGetValue(vm.AddressDisplay, out var data))
            {
                // Update existing item in-place
                if (changedAddresses == null || changedAddresses.Contains(vm.AddressDisplay))
                    vm.UpdateFrom(data.Server, data.FavoriteMatch, data.IsManual, searchText);
                existingAddresses.Add(vm.AddressDisplay);
            }
            else
            {
                // Remove items no longer in the filtered list
                Servers.RemoveAt(i);
            }
        }

        // Add new items that weren't in the existing list
        foreach (var address in expectedOrder)
        {
            if (!existingAddresses.Contains(address))
            {
                var data = newServerMap[address];
                var vm = new ServerViewModel(
                    data.Server,
                    data.FavoriteMatch,
                    data.IsManual,
                    searchText,
                    () => _rowHeightPresentation.RowHeight);
                Servers.Add(vm);
            }
        }

        // Reorder in-place using Move() to preserve selection and context menus.
        // Unlike Clear()+re-add which fires a Reset event, Move() fires individual
        // Move events that the UI handles without losing selection state.
        for (int targetIndex = 0; targetIndex < expectedOrder.Count; targetIndex++)
        {
            var address = expectedOrder[targetIndex];
            if (targetIndex < Servers.Count && Servers[targetIndex].AddressDisplay == address)
                continue; // Already in correct position

            // Find the item and move it
            for (int currentIndex = targetIndex + 1; currentIndex < Servers.Count; currentIndex++)
            {
                if (Servers[currentIndex].AddressDisplay == address)
                {
                    Servers.Move(currentIndex, targetIndex);
                    break;
                }
            }
        }

        // ResizableListView deliberately keeps its selection state while its
        // ItemsSource changes.  If filtering or a refresh removed the selected
        // view model, however, there is no longer a highlighted row to which
        // the detail panes can belong.  Clear both sides together instead of
        // leaving the previous server's information visible.
        if (ServerListView.SelectedItem is not ServerViewModel selectedVm
            || !Servers.Contains(selectedVm))
        {
            ClearServerSelectionAndDetails();
        }

        UpdateStatusBar();
    }

    private System.Collections.Generic.List<ServerInfo> ApplyFilters(System.Collections.Generic.List<ServerInfo> servers)
    {
        var hideEmpty = HideEmptyCheckBox?.IsChecked ?? false;
        var hideBotOnly = HideBotOnlyCheckBox?.IsChecked ?? false;
        var hideFull = HideFullCheckBox?.IsChecked ?? false;
        var hidePassworded = HidePasswordedCheckBox?.IsChecked ?? false;
        var favoritesOnly = FavoritesOnlyCheckBox?.IsChecked ?? false;
        var searchText = GetCurrentSearchText();
        var gameModeIndex = GameModeComboBox?.SelectedIndex ?? 0;

        return servers.Where(s =>
        {
            // Hide offline servers
            if (!s.IsOnline) return false;

            // Endpoint discovery completes before individual server queries.
            // At this stage we only know the address, so show the temporary
            // <Refreshing> row instead of treating its default values as real
            // empty/full/passworded server data. Favorites and an address
            // search can still be evaluated accurately.
            if (s.IsRefreshPending)
            {
                if (favoritesOnly && !GetFavoriteMatch(s).IsFavorite)
                    return false;

                return ServerFilter.MatchesLooseSearch(s, searchText);
            }

            // Hidden name rules apply globally before other filters.
            if (IsServerHiddenByRule(s)) return false;

            if (!ServerFilter.MatchesBasicVisibility(s, hideEmpty, hideBotOnly, hideFull,
                    hidePassworded ? FilterMode.Hide : FilterMode.DontCare,
                    ServerFilter.BotOnlyScope.ConnectedClients)) return false;

            // Favorites only
            if (favoritesOnly)
            {
                if (!GetFavoriteMatch(s).IsFavorite)
                    return false;
            }

            // Game mode filter
            if (gameModeIndex > 0)
            {
                var selectedMode = GameModes[gameModeIndex];
                if (!s.GameMode.Name.Equals(selectedMode, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (!ServerFilter.MatchesLooseSearch(s, searchText)) return false;

            // Apply advanced filter (WAD filters, country filters, player counts, etc.)
            if (!_settings.Settings.CurrentFilter.Matches(s))
                return false;

            return true;
        }).ToList();
    }

    private System.Collections.Generic.List<ServerInfo> SortServers(System.Collections.Generic.List<ServerInfo> servers)
    {
        // First, separate pinned (favorites/manual) from regular servers
        var manualAddresses = _settings.Settings.ManualServers
            .Select(m => m.FullAddress)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pinnedAddresses = servers
            .Where(s => GetFavoriteMatch(s).IsFavorite || manualAddresses.Contains(ServerRuleUtility.GetServerAddress(s)))
            .Select(ServerRuleUtility.GetServerAddress)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pinned = servers.Where(s => pinnedAddresses.Contains($"{s.Address}:{s.Port}")).ToList();
        var regular = servers.Where(s => !pinnedAddresses.Contains($"{s.Address}:{s.Port}")).ToList();

        // Sort each group separately
        pinned = SortServerGroup(pinned);
        regular = SortServerGroup(regular);

        // Pinned servers always come first
        pinned.AddRange(regular);
        return pinned;
    }

    private System.Collections.Generic.List<ServerInfo> SortServerGroup(System.Collections.Generic.List<ServerInfo> servers)
    {
        IOrderedEnumerable<ServerInfo>? ordered = null;
        foreach (var descriptor in _sortDescriptors)
        {
            ordered = descriptor.ColumnKey switch
            {
                NameColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => DoomColorCodes.StripColorCodes(server.Name),
                    descriptor.Ascending,
                    StringComparer.OrdinalIgnoreCase),
                PlayersColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => (
                        server.HumanPlayerCount,
                        server.SpectatorCount,
                        server.CurrentPlayers),
                    descriptor.Ascending),
                PingColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => server.Ping,
                    descriptor.Ascending),
                MapColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => server.Map,
                    descriptor.Ascending,
                    StringComparer.OrdinalIgnoreCase),
                ModeColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => server.GameMode.Name,
                    descriptor.Ascending,
                    StringComparer.OrdinalIgnoreCase),
                IwadColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => server.IWAD,
                    descriptor.Ascending,
                    StringComparer.OrdinalIgnoreCase),
                AddressColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => $"{server.Address}:{server.Port}",
                    descriptor.Ascending,
                    StringComparer.OrdinalIgnoreCase),
                CountryColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => server.Country,
                    descriptor.Ascending,
                    StringComparer.OrdinalIgnoreCase),
                WadsColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => string.Join(
                        ", ",
                        server.PWADs.Select(wad => wad.Name)),
                    descriptor.Ascending,
                    StringComparer.OrdinalIgnoreCase),
                VersionColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => server.GameVersion,
                    descriptor.Ascending,
                    StringComparer.OrdinalIgnoreCase),
                BotsColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => server.BotCount,
                    descriptor.Ascending),
                SpectatorsColumnKey => ApplyServerSort(
                    servers,
                    ordered,
                    server => server.SpectatorCount,
                    descriptor.Ascending),
                _ => ordered
            };
        }

        return (ordered ?? servers.OrderBy(_ => 0)).ToList();
    }

    private static IOrderedEnumerable<ServerInfo> ApplyServerSort<TKey>(
        IEnumerable<ServerInfo> source,
        IOrderedEnumerable<ServerInfo>? ordered,
        Func<ServerInfo, TKey> selector,
        bool ascending,
        IComparer<TKey>? comparer = null)
    {
        if (ordered == null)
        {
            return ascending
                ? source.OrderBy(selector, comparer)
                : source.OrderByDescending(selector, comparer);
        }

        return ascending
            ? ordered.ThenBy(selector, comparer)
            : ordered.ThenByDescending(selector, comparer);
    }

    private FavoriteMatchResult GetFavoriteMatch(ServerInfo server)
    {
        return ServerRuleUtility.GetFavoriteMatch(_settings.Settings, server);
    }

    private bool IsServerHiddenByRule(ServerInfo server)
    {
        return ServerRuleUtility.IsHiddenByRule(_settings.Settings, server);
    }

    private void ToggleExplicitFavorite(string address)
    {
        if (_settings.Settings.FavoriteServers.Contains(address))
        {
            RemoveExplicitFavorite(address);
        }
        else
        {
            AddExplicitFavorite(address);
        }
    }

    private void AddExplicitFavorite(string address)
    {
        if (!_settings.Settings.FavoriteServers.Add(address))
        {
            return;
        }

        _logger.Info($"Added explicit favorite: {address}");
        _settings.Save();
        UpdateServerList();
    }

    private void RemoveExplicitFavorite(string address)
    {
        if (!_settings.Settings.FavoriteServers.Remove(address))
        {
            return;
        }

        _logger.Info($"Removed explicit favorite: {address}");
        _settings.Save();
        UpdateServerList();
    }

    private bool HasExactFavoriteNameRule(ServerInfo server)
    {
        return HasExactFavoriteNameRule(ServerRuleUtility.GetComparableServerName(server));
    }

    private bool HasExactFavoriteNameRule(string comparableName)
    {
        if (string.IsNullOrWhiteSpace(comparableName))
        {
            return false;
        }

        return _settings.Settings.FavoriteServerNameRules.Any(rule =>
            rule.Mode == TextMatchMode.Exact &&
            rule.Pattern.Equals(comparableName, StringComparison.OrdinalIgnoreCase));
    }

    private void AddExactFavoriteNameRule(ServerInfo server, bool rememberChoice = false)
    {
        var comparableName = ServerRuleUtility.GetComparableServerName(server);
        if (string.IsNullOrWhiteSpace(comparableName))
        {
            return;
        }

        var changed = false;
        if (!HasExactFavoriteNameRule(comparableName))
        {
            _settings.Settings.FavoriteServerNameRules.Add(new TextMatchRule
            {
                Pattern = comparableName,
                Mode = TextMatchMode.Exact
            });
            _logger.Info($"Added favorite name rule: {comparableName}");
            changed = true;
        }

        if (rememberChoice && _settings.Settings.FavoriteStarClickBehavior != FavoriteStarClickBehavior.ServerName)
        {
            _settings.Settings.FavoriteStarClickBehavior = FavoriteStarClickBehavior.ServerName;
            _logger.Info("Favorite star clicks will now use server name favorites by default");
            changed = true;
        }

        if (changed)
        {
            _settings.Save();
            UpdateServerList();
        }
    }

    private void RemoveExactFavoriteNameRule(ServerInfo server)
    {
        RemoveExactFavoriteNameRule(ServerRuleUtility.GetComparableServerName(server));
    }

    private void RemoveExactFavoriteNameRule(string comparableName)
    {
        if (string.IsNullOrWhiteSpace(comparableName))
        {
            return;
        }

        var removed = _settings.Settings.FavoriteServerNameRules.RemoveAll(rule =>
            rule.Mode == TextMatchMode.Exact &&
            rule.Pattern.Equals(comparableName, StringComparison.OrdinalIgnoreCase));

        if (removed <= 0)
        {
            return;
        }

        _logger.Info($"Removed favorite name rule: {comparableName}");
        _settings.Save();
        UpdateServerList();
    }

    private void FavoriteByAddress(ServerInfo server, bool rememberChoice = false)
    {
        var address = ServerRuleUtility.GetServerAddress(server);
        var changed = false;

        if (_settings.Settings.FavoriteServers.Add(address))
        {
            _logger.Info($"Added explicit favorite: {address}");
            changed = true;
        }

        if (rememberChoice && _settings.Settings.FavoriteStarClickBehavior != FavoriteStarClickBehavior.Address)
        {
            _settings.Settings.FavoriteStarClickBehavior = FavoriteStarClickBehavior.Address;
            _logger.Info("Favorite star clicks will now use address favorites by default");
            changed = true;
        }

        if (changed)
        {
            _settings.Save();
            UpdateServerList();
        }
    }

    private void ShowFavoriteChoiceMenu(Button button, ServerInfo server)
    {
        var comparableName = ServerRuleUtility.GetComparableServerName(server);
        var contextMenu = new ContextMenu();

        var favoriteAddressItem = new MenuItem { Header = "Favorite This _Address" };
        favoriteAddressItem.Click += (_, _) => FavoriteByAddress(server);
        contextMenu.Items.Add(favoriteAddressItem);

        var favoriteNameItem = new MenuItem
        {
            Header = "Favorite This Server _Name",
            IsEnabled = !string.IsNullOrWhiteSpace(comparableName)
        };
        favoriteNameItem.Click += (_, _) => AddExactFavoriteNameRule(server);
        contextMenu.Items.Add(favoriteNameItem);

        contextMenu.Items.Add(new Separator());

        var favoriteAddressAlwaysItem = new MenuItem { Header = "Favorite Address and _Don't Ask Again" };
        favoriteAddressAlwaysItem.Click += (_, _) => FavoriteByAddress(server, rememberChoice: true);
        contextMenu.Items.Add(favoriteAddressAlwaysItem);

        var favoriteNameAlwaysItem = new MenuItem
        {
            Header = "Favorite Server Name and D_on't Ask Again",
            IsEnabled = !string.IsNullOrWhiteSpace(comparableName)
        };
        favoriteNameAlwaysItem.Click += (_, _) => AddExactFavoriteNameRule(server, rememberChoice: true);
        contextMenu.Items.Add(favoriteNameAlwaysItem);

        contextMenu.Closed += (_, _) =>
        {
            if (ReferenceEquals(button.ContextMenu, contextMenu))
            {
                button.ContextMenu = null;
            }
        };

        button.ContextMenu = contextMenu;
        contextMenu.Open(button);
    }


    private void UpdateStatusBar()
    {
        if (ServerCountLabel != null)
            ServerCountLabel.Text = $"Servers: {Servers.Count}";

        if (PlayerCountLabel != null)
        {
            var totalPlayers = Servers.Sum(s => s.CurrentPlayers);
            // Display cells are intentionally blank while an endpoint is
            // pending. Totals must continue to use the underlying numeric
            // server data rather than the presentation string.
            var totalBots = Servers.Sum(s => s.Server.BotCount);
            var totalHumans = totalPlayers - totalBots;

            if (totalBots > 0)
            {
                PlayerCountLabel.Text = $"Players: {totalPlayers} ({totalHumans} humans / {totalBots} bots)";
            }
            else
            {
                PlayerCountLabel.Text = $"Players: {totalPlayers}";
            }
        }
    }

    #endregion

    #region Server Details

    private void DisplayServerDetails(ServerInfo server)
    {
        if (ServerDetailsText == null
            || ServerWebsiteRow == null
            || ServerWebsiteLinkButton == null
            || ServerWebsiteLinkText == null)
        {
            return;
        }

        if (server.IsRefreshPending)
        {
            ServerDetailsText.Text =
                $"Server: <Refreshing>\nAddress: {server.Address}:{server.Port}\nStatus: Waiting for server response...";
            ServerWebsiteLinkText.Text = string.Empty;
            ServerWebsiteRow.IsVisible = false;
            return;
        }

        var sb = new System.Text.StringBuilder();
        var version = string.IsNullOrWhiteSpace(server.GameVersion) ? "Unknown" : server.GameVersion;
        sb.AppendLine($"Server: {DoomColorCodes.StripColorCodes(server.Name)}");
        sb.AppendLine($"Address: {server.Address}:{server.Port}");
        sb.AppendLine($"Map: {server.Map}");
        sb.AppendLine($"Mode: {server.GameMode.Name}");
        if (server.HasSeparateClientLimit)
        {
            sb.AppendLine($"Playing: {server.PlayingCount}/{server.MaxPlayers}");
            sb.AppendLine($"Connected: {server.CurrentPlayers}/{server.MaxClients} (includes spectators)");
        }
        else
        {
            sb.AppendLine($"Players: {server.PlayerCountDisplay}");
        }
        sb.AppendLine($"Ping: {server.Ping}ms");
        sb.AppendLine($"Version: {version}");
        sb.AppendLine($"IWAD: {server.IWAD}");

        if (server.IsPassworded) sb.AppendLine("Password Protected: Yes");

        // AppendLine leaves a terminal line break after the final detail. Trim
        // it so the URL row begins immediately below the preceding value.
        ServerDetailsText.Text = sb.ToString().TrimEnd('\r', '\n');
        if (TryGetServerWebsiteUri(server, out var websiteUri))
        {
            ServerWebsiteLinkText.Text = websiteUri.AbsoluteUri;
            ServerWebsiteRow.IsVisible = true;
        }
        else
        {
            ServerWebsiteLinkText.Text = string.Empty;
            ServerWebsiteRow.IsVisible = false;
        }
    }

    /// <summary>
    /// Clears every panel that is derived from a selected server.  These panes
    /// must never retain content once the corresponding list row is gone.
    /// </summary>
    private void ClearSelectedServerDetails()
    {
        _selectedServer = null;

        if (ServerDetailsText != null)
            ServerDetailsText.Text = string.Empty;

        if (ServerWebsiteLinkText != null)
            ServerWebsiteLinkText.Text = string.Empty;

        if (ServerWebsiteRow != null)
            ServerWebsiteRow.IsVisible = false;

        CancelWadListLookup();
        _displayedWadRequirements = null;
        WadsListControl.ResetRows(Wads);
        _wadListServerAddress = null;
        _playerListServerAddress = null;
        PlayersListControl.ResetRows(Players);

        if (WadsLabel != null)
            WadsLabel.Text = "WADs";

        if (PlayersLabel != null)
            PlayersLabel.Text = "Players";

        // "Status" is selected dynamically for a non-team game.  Restore the
        // neutral default when there is no server selected so the empty pane
        // does not retain presentation state from the previous server.
        PlayersListControl.SetColumnHeader("team", "Team");
    }

    /// <summary>
    /// Clears the list selection and its dependent panes as one user-visible
    /// action.  The selection change normally clears the panes through its
    /// event, but the explicit fallback also covers an already-empty list.
    /// </summary>
    private void ClearServerSelectionAndDetails()
    {
        if (ServerListView.SelectedItem != null || ServerListView.SelectedItems.Count > 0)
            ServerListView.ClearSelection();
        else
            ClearSelectedServerDetails();
    }

    private void DisplayWadList(ServerInfo server, bool forceRefresh = false)
    {
        var address = $"{server.Address}:{server.Port}";
        var sameServer = _wadListServerAddress == address;
        if (!sameServer)
        {
            CancelWadListLookup();
            _displayedWadRequirements = null;
            WadsListControl.ResetRows(Wads);
        }
        _wadListServerAddress = address;

        if (server.IsRefreshPending)
        {
            CancelWadListLookup();
            _displayedWadRequirements = null;
            WadsListControl.ResetRows(Wads);
            if (WadsLabel != null)
                WadsLabel.Text = "WADs";
            return;
        }

        // Snapshot the server's required filenames before handing any filesystem
        // work to a worker. ServerInfo itself may be updated while a lookup runs.
        var requirements = new List<WadListRequirement>();
        if (!string.IsNullOrEmpty(server.IWAD))
        {
            requirements.Add(new WadListRequirement(
                server.IWAD,
                IsIwad: true,
                IsForbiddenIwad: WadManager.IsForbiddenWad(server.IWAD),
                ExpectedHash: null));
        }

        foreach (var pwad in server.PWADs)
            requirements.Add(new WadListRequirement(
                pwad.Name,
                IsIwad: false,
                IsForbiddenIwad: false,
                ExpectedHash: pwad.Hash));

        if (!forceRefresh && sameServer
            && _displayedWadRequirements?.SequenceEqual(requirements) == true)
        {
            return;
        }

        _displayedWadRequirements = requirements;
        CancelWadListLookup();

        if (requirements.Count == 0)
        {
            WadsListControl.UpdateRows(Wads, Array.Empty<WadViewModel>(),
                wad => (wad.Name.ToUpperInvariant(), wad.IsIwad));
            if (WadsLabel != null)
                WadsLabel.Text = "WADs (0)";
            return;
        }

        var checkingWads = requirements
            .Select(requirement => WadViewModel.CreateChecking(
                requirement.Name,
                requirement.IsIwad,
                isChecking: false))
            .ToList();
        var cancellation = new CancellationTokenSource();
        _wadListLookupCancellation = cancellation;

        // Publish filenames and per-row queued/checking states before probing
        // the filesystem so the pane never appears empty during a slow lookup.
        WadsListControl.UpdateRows(Wads, checkingWads,
            wad => (wad.Name.ToUpperInvariant(), wad.IsIwad));
        if (WadsLabel != null)
            WadsLabel.Text = $"WADs (queued 0/{requirements.Count})";

        _ = ResolveWadListAsync(address, requirements, checkingWads, cancellation);
    }

    private void CancelWadListLookup()
    {
        var cancellation = _wadListLookupCancellation;
        _wadListLookupCancellation = null;
        cancellation?.Cancel();
    }

    private async Task ResolveWadListAsync(
        string address,
        IReadOnlyList<WadListRequirement> requirements,
        IReadOnlyList<WadViewModel> checkingWads,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var gateEntered = false;
        try
        {
            // A slow filesystem call cannot be interrupted once in the OS, so
            // serialize lookups and cancel obsolete queued selections.
            await _wadListLookupGate.WaitAsync(token);
            gateEntered = true;

            var firstCheckStarted = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentWadListLookup(address, cancellation))
                    return false;

                checkingWads[0].SetCheckStatus(isChecking: true);
                if (WadsLabel != null)
                    WadsLabel.Text = $"WADs (checking 1/{requirements.Count})";
                return true;
            });
            if (!firstCheckStarted)
                return;

            for (var index = 0; index < requirements.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                if (index > 0)
                {
                    var checkStarted = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!IsCurrentWadListLookup(address, cancellation))
                            return false;

                        checkingWads[index].SetCheckStatus(isChecking: true);
                        if (WadsLabel != null)
                            WadsLabel.Text = $"WADs (checking {index + 1}/{requirements.Count})";
                        return true;
                    });
                    if (!checkStarted)
                        return;
                }

                var requirement = requirements[index];
                var resolved = await _wadManager.ResolveWadAsync(
                    requirement.Name, requirement.ExpectedHash, WadHashLookupMode.CachedOnly, token);

                var resultApplied = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!IsCurrentWadListLookup(address, cancellation))
                        return false;

                    var result = WadViewModel.Create(
                        requirement.Name,
                        resolved.LocalPath != null,
                        requirement.IsIwad,
                        isForbiddenIwad: requirement.IsForbiddenIwad && resolved.LocalPath == null,
                        cachedHash: resolved.LocalHash,
                        expectedHash: requirement.ExpectedHash,
                        localPath: resolved.LocalPath);
                    checkingWads[index].UpdateFrom(result);
                    if (resolved.Status == WadResolutionStatus.Unavailable)
                        checkingWads[index].SetCheckStatus(isChecking: false, failed: true);
                    return true;
                });
                if (!resultApplied)
                    return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (IsCurrentWadListLookup(address, cancellation) && WadsLabel != null)
                    WadsLabel.Text = $"WADs ({requirements.Count})";
            });
        }
        catch (OperationCanceledException)
        {
            // A different selected server superseded this filesystem lookup.
        }
        catch (Exception ex)
        {
            _logger.Warning($"Could not resolve local WADs for {address}: {ex.Message}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentWadListLookup(address, cancellation))
                    return;

                foreach (var wad in checkingWads)
                {
                    if (wad.Status is "[CHECKING]" or "[QUEUED]")
                        wad.SetCheckStatus(isChecking: false, failed: true);
                }

                if (WadsLabel != null)
                    WadsLabel.Text = "WADs (check failed)";
            });
        }
        finally
        {
            if (gateEntered)
                _wadListLookupGate.Release();
            if (ReferenceEquals(_wadListLookupCancellation, cancellation))
                _wadListLookupCancellation = null;
            cancellation.Dispose();
        }
    }

    private bool IsCurrentWadListLookup(string address, CancellationTokenSource cancellation) =>
        !cancellation.IsCancellationRequested
        && ReferenceEquals(_wadListLookupCancellation, cancellation)
        && _wadListServerAddress == address
        && _selectedServer != null
        && ServerRuleUtility.GetServerAddress(_selectedServer) == address;

    private sealed record WadListRequirement(
        string Name,
        bool IsIwad,
        bool IsForbiddenIwad,
        string? ExpectedHash);

    private void DisplayPlayerList(ServerInfo server)
    {
        var address = ServerRuleUtility.GetServerAddress(server);
        if (_playerListServerAddress != address)
            PlayersListControl.ResetRows(Players);
        _playerListServerAddress = address;
        var updatedPlayers = new List<PlayerViewModel>();

        if (server.IsRefreshPending)
        {
            PlayersListControl.ResetRows(Players);
            PlayersListControl.SetColumnHeader("team", "Team");
            if (PlayersLabel != null)
                PlayersLabel.Text = "Players";
            return;
        }

        // Determine if this game mode uses teams
        bool isTeamGame = server.GameMode.IsTeamGame;
        bool colorizeNames = _settings.Settings.ColorizePlayerNames;

        PlayersListControl.SetColumnHeader(
            "team",
            isTeamGame ? "Team" : "Status");

        // Group by team and spectators
        var spectators = server.Players.Where(p => p.IsSpectator).ToList();
        var players = server.Players.Where(p => !p.IsSpectator).ToList();

        // Add team players first, sorted by team
        foreach (var player in players.OrderBy(p => p.Team))
        {
            // Use team color only for team game modes, otherwise white
            var teamColor = isTeamGame ? GetTeamColor(player.Team, server.Teams) : Brushes.White;
            // Use custom team names from server if available
            string teamName = player.Team >= 0 && player.Team < server.Teams.Count
                ? server.Teams[player.Team].Name
                : player.TeamName;

            // Get the default color hex for non-colorized fallback
            string defaultColorHex = isTeamGame && teamColor is SolidColorBrush scb
                ? $"#{scb.Color.R:X2}{scb.Color.G:X2}{scb.Color.B:X2}"
                : "#FFFFFF";

            var nameSegments = colorizeNames
                ? DoomColorCodes.ParseColorCodes(player.Name ?? "Unknown", defaultColorHex)
                : [new ColoredTextSegment { Text = DoomColorCodes.StripColorCodes(player.Name ?? "Unknown"), ColorHex = defaultColorHex }];

            // Add [BOT] indicator for bots
            if (player.IsBot)
            {
                nameSegments = [.. nameSegments, new ColoredTextSegment { Text = " [BOT]", ColorHex = "#FFA500" }];
            }

            updatedPlayers.Add(new PlayerViewModel
            {
                Name = DoomColorCodes.StripColorCodes(player.Name ?? "Unknown"),
                NameSegments = nameSegments,
                UseColorizedName = colorizeNames,
                Score = player.Score.ToString(),
                Ping = player.Ping.ToString(),
                Team = isTeamGame ? teamName : "Playing",
                TeamColor = isTeamGame ? teamColor : Brushes.LightGreen,
                IsSpectator = false,
                ShowTeamColumn = true
            });
        }

        // Add spectators
        foreach (var player in spectators)
        {
            var nameSegments = colorizeNames
                ? DoomColorCodes.ParseColorCodes(player.Name ?? "Unknown", "#808080")
                : [new ColoredTextSegment { Text = DoomColorCodes.StripColorCodes(player.Name ?? "Unknown"), ColorHex = "#808080" }];

            // Add [BOT] indicator for bots
            if (player.IsBot)
            {
                nameSegments = [.. nameSegments, new ColoredTextSegment { Text = " [BOT]", ColorHex = "#FFA500" }];
            }

            updatedPlayers.Add(new PlayerViewModel
            {
                Name = DoomColorCodes.StripColorCodes(player.Name ?? "Unknown"),
                NameSegments = nameSegments,
                UseColorizedName = colorizeNames,
                Score = "-",
                Ping = player.Ping.ToString(),
                Team = "Spectating",
                TeamColor = Brushes.Gray,
                IsSpectator = true,
                ShowTeamColumn = true
            });
        }

        // The protocol has no persistent player ID. Names plus occurrence distinguish
        // duplicate names; a rename is intentionally treated as a different row.
        PlayersListControl.UpdateRows(Players, updatedPlayers, player => player.Name,
            (existing, incoming) => existing.HasSamePresentation(incoming) ? existing : incoming);

        if (PlayersLabel != null)
            PlayersLabel.Text = $"Players ({server.Players.Count})";
    }

    private static IBrush GetTeamColor(int team, List<TeamInfo> teams)
    {
        // Use custom team color from server if available
        if (team >= 0 && team < teams.Count)
        {
            var teamInfo = teams[team];
            if (!string.IsNullOrEmpty(teamInfo.ColorHex) && teamInfo.ColorHex.StartsWith('#'))
            {
                try
                {
                    var color = Color.Parse(teamInfo.ColorHex);
                    return new SolidColorBrush(color);
                }
                catch
                {
                    // Fall through to default colors
                }
            }
        }

        // Default team colors
        return team switch
        {
            0 => new SolidColorBrush(Color.FromRgb(100, 149, 237)), // Blue
            1 => new SolidColorBrush(Color.FromRgb(220, 20, 60)),   // Red
            2 => new SolidColorBrush(Color.FromRgb(50, 205, 50)),   // Green
            3 => new SolidColorBrush(Color.FromRgb(255, 215, 0)),   // Gold
            _ => Brushes.White
        };
    }

    #endregion

    #region Event Handlers - Menu

    private void RefreshMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        _ = RefreshServersAsync();
    }

    private void StopMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        _browserService.CancelRefresh();
    }

    private void ExitMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void FetchWadsMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new FetchWadsDialog();
        await dialog.ShowDialog(this);

        if (!dialog.Confirmed || dialog.WadNames.Count == 0)
            return;

        var settings = _settings.Settings;
        var downloadPath = settings.WadDownloadPath;

        if (string.IsNullOrEmpty(downloadPath))
        {
            downloadPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ZScape", "Downloads");
            Directory.CreateDirectory(downloadPath);
        }

        // Create WadInfo objects for each WAD name
        var wadsToDownload = dialog.WadNames.Select(name => new WadInfo(name)).ToList();

        // Create downloader with configured sources
        var downloader = new WadDownloader(
            dialog.UseWadHostingSites ? settings.DownloadSites : []);
        downloader.IdgamesEnabled = dialog.UseIdgames;
        downloader.WebSearchEnabled = dialog.UseWebSearch;

        // Show download dialog
        var downloadDialog = new WadDownloadDialog(wadsToDownload, downloadPath, downloader);
        await downloadDialog.ShowDialog(this);

        // Refresh WAD cache and update display after downloads complete
        await Task.Run(() => _wadManager.RefreshCache());
        RefreshSelectedServerDetails();

        _logger.Info($"Fetch WADs completed");
    }

    private void ShowLogPanelMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        CapturePanelLayout();
        _settings.Settings.ShowLogPanel = !_settings.Settings.ShowLogPanel;
        UpdateMenuCheckMark(ShowLogPanelMenuItem, _settings.Settings.ShowLogPanel);
        SetLogPanelVisible(_settings.Settings.ShowLogPanel);
        _settings.Save();
    }

    private void VerboseLoggingMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        _settings.Settings.VerboseLogging = !_settings.Settings.VerboseLogging;
        UpdateMenuCheckMark(VerboseLoggingMenuItem, _settings.Settings.VerboseLogging);
        _logger.VerboseMode = _settings.Settings.VerboseLogging;
        _settings.Save();
    }

    private void ShowFavoritesColumnMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        _settings.Settings.ShowFavoritesColumn = !_settings.Settings.ShowFavoritesColumn;
        UpdateMenuCheckMark(ShowFavoritesColumnMenuItem, _settings.Settings.ShowFavoritesColumn);
        UpdateFavoritesColumnVisibility(_settings.Settings.ShowFavoritesColumn);
        _settings.Save();
    }

    private void TouchModeMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var settings = _settings.Settings;
        CapturePanelLayout();
        settings.UIMode = settings.UIMode == UIMode.BigUI ? UIMode.Standard : UIMode.BigUI;
        _settings.Save();
        ApplyUIMode();
    }

    private void ApplyUIMode()
    {
        var isBigUI = _settings.Settings.UIMode == UIMode.BigUI;

        if (isBigUI)
            EnterBigUIMode();
        else
            ExitBigUIMode();

        if (TouchModeMenuItem != null)
            TouchModeMenuItem.Header = isBigUI ? "Exit Big UI Mode" : "Big UI Mode";
    }

    private void EnterBigUIMode()
    {
        if (_bigUIShell != null) return;

        _bigUIShell = new BigUIShell();

        var dockPanel = (DockPanel)Content!;
        var idx = dockPanel.Children.IndexOf(MainContentGrid);
        if (idx >= 0)
            dockPanel.Children[idx] = _bigUIShell;

        SetupBigUIServerListView();

        _bigUIShell.ExitBigUIRequested += () => Dispatcher.UIThread.Post(() =>
        {
            _settings.Settings.UIMode = UIMode.Standard;
            _settings.Save();
            ApplyUIMode();
        });

        _bigUIShell.ExitZScapeRequested += () => Dispatcher.UIThread.Post(() =>
        {
            Close();
        });

        _bigUIShell.RefreshRequested += () => _ = RefreshServersAsync();
        _bigUIShell.LaunchRequested += () => _ = ShowLaunchGameDialogAsync();
        _bigUIShell.SearchTextChanged += text =>
        {
            _settings.Settings.SearchText = text;
            if (SearchBox != null
                && !string.Equals(SearchBox.Text, text, StringComparison.Ordinal))
            {
                SearchBox.Text = text;
            }
            else
            {
                UpdateServerList();
            }
        };

        if (ToolbarBorder != null) ToolbarBorder.IsVisible = false;
        var menu = ((DockPanel)Content!).Children.OfType<Menu>().FirstOrDefault();
        if (menu != null) menu.IsVisible = false;
        SetLogPanelVisible(false);

        // Also hide the standard status bar
        var statusBar = ((DockPanel)Content!).Children.OfType<Border>()
            .FirstOrDefault(b => b.Child is Grid g
                && g.Children.OfType<TextBlock>().Any(t => t.Name == "ServerCountLabel"));
        if (statusBar != null) statusBar.IsVisible = false;
    }

    private void ExitBigUIMode()
    {
        if (_bigUIShell == null) return;

        ServerListView.ItemsSource = Servers;

        var dockPanel = (DockPanel)Content!;
        var idx = dockPanel.Children.IndexOf(_bigUIShell);
        if (idx >= 0)
            dockPanel.Children[idx] = MainContentGrid;

        _bigUIShell = null;

        if (ToolbarBorder != null) ToolbarBorder.IsVisible = true;
        var menu = ((DockPanel)Content!).Children.OfType<Menu>().FirstOrDefault();
        if (menu != null) menu.IsVisible = true;
        SetLogPanelVisible(_settings.Settings.ShowLogPanel);

        var statusBar = ((DockPanel)Content!).Children.OfType<Border>()
            .FirstOrDefault(b => b.Child is Grid g
                && g.Children.OfType<TextBlock>().Any(t => t.Name == "ServerCountLabel"));
        if (statusBar != null) statusBar.IsVisible = true;
    }

    private void SetupBigUIServerListView()
    {
        if (_bigUIShell == null) return;
        var list = _bigUIShell.ServerListView;

        ConfigureServerListColumns(list, bigUi: true);
        if (_settings.Settings.ServerListColumnOrder.Count > 0)
            list.SetColumnOrder(_settings.Settings.ServerListColumnOrder);
        foreach (var column in list.Columns)
        {
            var visible = column.Key == FavoriteColumnKey
                ? _settings.Settings.ShowFavoritesColumn
                : _settings.Settings.ServerListColumnVisibility.TryGetValue(
                    column.Key,
                    out var savedVisibility)
                    ? savedVisibility
                    : column.IsVisibleByDefault;
            list.SetColumnVisible(column.Key, visible);
        }
        list.ItemsSource = Servers;
        _bigUIShell.SetSearchText(
            SearchBox?.Text
            ?? _settings.Settings.SearchText
            ?? string.Empty);
        list.KeyDown += (_, e) => {
            if (e.Key == Key.Enter) { _ = ShowLaunchGameDialogAsync(); e.Handled = true; }
        };
    }

    private string GetCurrentSearchText()
    {
        return (_bigUIShell?.GetSearchText()
                ?? SearchBox?.Text
                ?? _settings.Settings.SearchText
                ?? string.Empty)
            .Trim();
    }

    private void SetupControllerInput()
    {
        _controller.DirectionPressed += dir =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                var items = Servers;
                if (items.Count == 0) return;

                int current = GetSelectedServerIndex();
                int next = current;

                switch (dir)
                {
                    case ControllerDirection.Up:
                        next = current > 0 ? current - 1 : 0;
                        break;
                    case ControllerDirection.Down:
                        next = current < items.Count - 1 ? current + 1 : items.Count - 1;
                        break;
                    case ControllerDirection.Left:
                    case ControllerDirection.Right:
                        (_bigUIShell?.ServerListView ?? (Control)ServerListView).Focus();
                        return;
                }

                var targetList = _bigUIShell?.ServerListView ?? ServerListView;
                if (next != current && next >= 0 && next < items.Count)
                    targetList.SelectItem(Servers[next]);
            });
        };

        _controller.ActionPressed += act =>
        {
            Dispatcher.UIThread.Post(async () =>
            {
                if (act == ControllerAction.Accept)
                    await ShowLaunchGameDialogAsync();
            });
        };
    }

    private int GetSelectedServerIndex()
    {
        var selItem = ServerListView.SelectedItem;
        if (selItem == null) return -1;
        for (int i = 0; i < Servers.Count; i++)
            if (Servers[i] == selItem) return i;
        return -1;
    }

    private void UpdateRowHeights()
    {
        _rowHeightPresentation.Apply(ServerListView, Servers);
    }

    private async Task ShowSettingsDialogAsync(UnifiedSettingsDialog dialog)
    {
        var previousFormat = _settings.Settings.TimeFormat;
        using (_rowHeightPresentation.Bind(dialog, UpdateRowHeights))
            await dialog.ShowDialog(this);

        var format = _settings.Settings.TimeFormat;
        if (previousFormat == format) return;

        RefreshClockDisplays(previousFormat, SystemClock.Preference);
        if (format == ClockFormat.SystemDefault && _waybarTimer.IsEnabled)
            RefreshWaybarClock(null, EventArgs.Empty);
    }

    private async void RefreshWaybarClock(object? sender, EventArgs args)
    {
        if (_readingWaybar || _settings.Settings.TimeFormat != ClockFormat.SystemDefault) return;
        _readingWaybar = true;
        try
        {
            var detected = await Task.Run(SystemClock.RunningWaybarClock);
            if (!_waybarTimer.IsEnabled || _settings.Settings.TimeFormat != ClockFormat.SystemDefault) return;
            var previous = SystemClock.Preference;
            if (SystemClock.ApplyWaybarClock(detected))
                RefreshClockDisplays(ClockFormat.SystemDefault, previous);
        }
        finally { _readingWaybar = false; }
    }

    private void RefreshClockDisplays(ClockFormat previousFormat, ClockFormat previousSystem)
    {
        var format = _settings.Settings.TimeFormat;
        if (_lastRefreshTime is DateTime last && StatusLabel.Text == RefreshSummary(last, previousFormat, previousSystem))
            StatusLabel.Text = RefreshSummary(last, format);
        foreach (var entry in LogEntries)
            entry.UpdateTimeFormat(format);
        _logControl?.RefreshText();
    }

    private static string RefreshSummary(DateTime time, ClockFormat format, ClockFormat? system = null) =>
        $"Finished - {FormatUtils.FormatTime(time, format, true, system ?? SystemClock.Preference)}";

    private void UpdateFavoritesColumnVisibility(bool visible)
    {
        ServerListView.SetColumnVisible(FavoriteColumnKey, visible);
        _bigUIShell?.ServerListView.SetColumnVisible(FavoriteColumnKey, visible);
        _settings.Settings.ServerListColumnVisibility[FavoriteColumnKey] = visible;

        // Notify all server view models that the column visibility changed
        foreach (var serverVm in Servers)
        {
            serverVm.NotifyFavoritesColumnChanged();
        }
    }

    private void RefreshOnLaunchMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        _settings.Settings.RefreshOnLaunch = !_settings.Settings.RefreshOnLaunch;
        UpdateMenuCheckMark(RefreshOnLaunchMenuItem, _settings.Settings.RefreshOnLaunch);
        _settings.Save();
    }

    private void AutoRefreshMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        _settings.Settings.AutoRefresh = !_settings.Settings.AutoRefresh;
        UpdateMenuCheckMark(AutoRefreshMenuItem, _settings.Settings.AutoRefresh);
        UpdateAutoRefreshTimers();
        _settings.Save();
    }

    private void AutoRefreshFavoritesOnlyMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        _settings.Settings.AutoRefreshFavoritesOnly = !_settings.Settings.AutoRefreshFavoritesOnly;
        UpdateMenuCheckMark(AutoRefreshFavoritesOnlyMenuItem, _settings.Settings.AutoRefreshFavoritesOnly);
        UpdateAutoRefreshTimers();
        _settings.Save();
    }

    private async void WadBrowserMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new WadBrowserDialog();
        await dialog.ShowDialog(this);

        if (_selectedServer != null)
            DisplayWadList(_selectedServer, forceRefresh: true);
    }

    private async void TestingVersionsMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new TestingVersionManagerDialog();
        await dialog.ShowDialog(this);
    }

    private async void ZandronumConfigurationManagerMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new ZandronumConfigurationManagerDialog();
        await dialog.ShowDialog(this);
    }

    private async void ThemeEditorMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new ThemeEditorDialog();
        await dialog.ShowDialog(this);
    }

    private async void PreferencesMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new UnifiedSettingsDialog();
        await ShowSettingsDialogAsync(dialog);

        // Reload settings after dialog closes (skip window layout restoration)
        if (dialog.SettingsChanged)
        {
            LoadSettings(restoreWindowLayout: false);
            await Task.Run(() => LoadWadSettings(_settings.Settings));
            UpdateServerList();
        }
    }

    private async void AboutMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "Unknown";
        var aboutWindow = new Window
        {
            Title = "About ZScape",
            Width = 400,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "ZScape", FontSize = 24, FontWeight = Avalonia.Media.FontWeight.Bold, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center },
                    new TextBlock { Text = $"Version {version}", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center },
                    new TextBlock { Text = "Zandronum Server Browser and Launcher", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center },
                    new TextBlock { Text = "https://github.com/RaymondTracer/ZScape", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, Foreground = Avalonia.Media.Brushes.CornflowerBlue },
                    new Button { Content = "OK", Width = 80, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, Margin = new Thickness(0, 15, 0, 0) }
                }
            }
        };

        // Wire up OK button
        if (aboutWindow.Content is StackPanel panel && panel.Children.LastOrDefault() is Button okButton)
        {
            okButton.Click += (_, _) => aboutWindow.Close();
        }

        await aboutWindow.ShowDialog(this);
    }

    #endregion

    #region Event Handlers - Toolbar

    private void RefreshButton_Click(object? sender, RoutedEventArgs e)
    {
        _ = RefreshServersAsync();
    }

    private void StopButton_Click(object? sender, RoutedEventArgs e)
    {
        _browserService.CancelRefresh();
    }

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        var text = SearchBox?.Text ?? string.Empty;
        if (_bigUIShell != null
            && !string.Equals(
                _bigUIShell.GetSearchText(),
                text,
                StringComparison.Ordinal))
        {
            _bigUIShell.SetSearchText(text);
            return;
        }
        UpdateServerList();
    }

    private void FilterCheckBox_Changed(object? sender, RoutedEventArgs e)
    {
        if (!_isInitializing)
        {
            UpdateServerList();
            SaveSettings();
        }
    }

    private void GameModeComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializing)
        {
            UpdateServerList();
            SaveSettings();
        }
    }

    private async void AdvancedFilterButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ServerFilterDialog(_settings.Settings.CurrentFilter, _settings.Settings.FilterPresets);
            await dialog.ShowDialog(this);

            if (dialog.Confirmed)
            {
                _settings.Settings.CurrentFilter = dialog.Filter;
                _settings.Settings.FilterPresets = dialog.Presets;
                _settings.Save();
                UpdateServerList();
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"AdvancedFilterButton_Click failed: {ex}");
        }
    }

    private async void HistoryButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ConnectionHistoryDialog();
            dialog.SetServerBrowserService(_browserService);
            dialog.ReconnectRequested += async (_, entry) =>
            {
                dialog.Close();
                // Find the server in the browser list or connect directly
                var server = _browserService.Servers.FirstOrDefault(s =>
                    $"{s.Address}:{s.Port}" == entry.FullAddress);
                if (server != null)
                {
                    _selectedServer = server;
                    UpdateServerList();
                    _ = LaunchServerAsync(server);
                }
                else
                {
                    // Server not in list - try to parse and connect
                    _logger.Info($"Reconnecting to: {entry.ServerName} ({entry.FullAddress})");
                }
            };
            await dialog.ShowDialog(this);
        }
        catch (Exception ex)
        {
            _logger.Error($"HistoryButton_Click failed: {ex}");
        }
    }

    #endregion

    #region Event Handlers - Context Menu

    private void ConnectMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedServer != null)
        {
            _ = LaunchServerAsync(_selectedServer);
        }
    }

    private async void LaunchGameMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        await ShowLaunchGameDialogAsync();
    }

    /// <summary>
    /// Shows the Launch Game dialog for playing offline or hosting a server.
    /// </summary>
    private async Task ShowLaunchGameDialogAsync()
    {
        var dialog = new LaunchGameDialog();
        await dialog.ShowDialog(this);

        if (!dialog.Confirmed || string.IsNullOrEmpty(dialog.SelectedIwadPath))
            return;

        var launcher = GameLauncher.Instance;
        var pwadPaths = dialog.IsHostMode
            ? dialog.SelectedRequiredPwadPaths
            : dialog.SelectedPwadPaths;

        if (dialog.IsHostMode)
        {
            launcher.LaunchHost(
                exePath: dialog.SelectedExePath,
                iwadPath: dialog.SelectedIwadPath,
                pwadPaths: pwadPaths,
                skill: dialog.GetSkill(),
                maxPlayers: dialog.GetMaxPlayers(),
                maxClients: dialog.GetMaxClients(),
                isDedicated: dialog.IsDedicated,
                map: dialog.GetMap(),
                serverName: dialog.GetServerName(),
                password: dialog.GetServerPassword(),
                joinPassword: dialog.GetJoinPassword(),
                optionalPwadPaths: dialog.SelectedOptionalPwadPaths);
        }
        else
        {
            launcher.LaunchOffline(
                exePath: dialog.SelectedExePath,
                iwadPath: dialog.SelectedIwadPath,
                pwadPaths: pwadPaths,
                skill: dialog.GetSkill(),
                map: dialog.GetMap());
        }
    }

    private async void DownloadWadsMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedServer == null) return;

        // Use the shared missing-WAD policy so this action can fetch free
        // IWADs (including the Freedoom family), while commercial IWADs
        // remain intentionally excluded from automatic download.
        var server = _selectedServer;
        var wadInfos = await Task.Run(() => _wadManager.GetMissingWadsForServer(server));

        if (wadInfos.Count == 0)
        {
            _logger.Info("All downloadable WADs are already available");
            return;
        }

        var downloader = new WadDownloader(
            _settings.Settings.DownloadSites.Count > 0 ? _settings.Settings.DownloadSites : null,
            _browserService.Servers);

        var dialog = new WadDownloadDialog(wadInfos, _wadManager.DownloadPath, downloader);

        await dialog.ShowDialog(this);

        // Refresh WAD cache and update display after downloads complete
        await Task.Run(() => _wadManager.RefreshCache());
        RefreshSelectedServerDetails();
    }

    private async void CopyConnectMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedServer == null) return;

        var fullCommand = GameLauncher.Instance.GetFullConnectCommand(_selectedServer);
        string connectCommand;
        if (!string.IsNullOrEmpty(fullCommand))
        {
            connectCommand = fullCommand;
        }
        else
        {
            connectCommand = $"+connect {_selectedServer.Address}:{_selectedServer.Port}";
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await clipboard.SetTextAsync(connectCommand);
            _logger.Info($"Copied connect command to clipboard ({connectCommand.Length} chars)");
        }
    }

    private async void CopyAddressMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedServer == null) return;

        var address = $"{_selectedServer.Address}:{_selectedServer.Port}";
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await clipboard.SetTextAsync(address);
            _logger.Info($"Copied server address to clipboard: {address}");
        }
    }

    private void OpenServerUrlMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        OpenSelectedServerWebsite();
    }

    private async void CopyServerUrlMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (!TryGetSelectedServerWebsiteUri(out var websiteUri))
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return;
        }

        var websiteUrl = websiteUri.AbsoluteUri;
        await clipboard.SetTextAsync(websiteUrl);
        _logger.Info($"Copied server URL to clipboard: {websiteUrl}");
    }

    private void ServerWebsiteLinkButton_Click(object? sender, RoutedEventArgs e)
    {
        OpenSelectedServerWebsite();
    }

    private void OpenSelectedServerWebsite()
    {
        if (!TryGetSelectedServerWebsiteUri(out var websiteUri))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = websiteUri.AbsoluteUri,
                UseShellExecute = true
            });
            _logger.Info($"Opened server URL: {websiteUri.AbsoluteUri}");
        }
        catch (Exception ex)
        {
            _logger.Warning(
                $"Failed to open server URL {websiteUri.AbsoluteUri}: {ex.Message}");
        }
    }

    private bool TryGetSelectedServerWebsiteUri(out Uri websiteUri)
    {
        if (_selectedServer != null)
        {
            return TryGetServerWebsiteUri(_selectedServer, out websiteUri);
        }

        websiteUri = null!;
        return false;
    }

    private static bool TryGetServerWebsiteUri(ServerInfo server, out Uri websiteUri)
    {
        if (Uri.TryCreate(server.Website?.Trim(), UriKind.Absolute, out var parsedUri)
            && (parsedUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || parsedUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            websiteUri = parsedUri;
            return true;
        }

        websiteUri = null!;
        return false;
    }

    private async void RefreshServerMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedServer == null) return;

        await RefreshOneServerAsync(_selectedServer, "Refreshing server");
    }

    private void ToggleFavoriteAddressMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedServer == null) return;

        ToggleExplicitFavorite(ServerRuleUtility.GetServerAddress(_selectedServer));
    }

    private void ToggleFavoriteNameMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedServer == null) return;

        if (HasExactFavoriteNameRule(_selectedServer))
        {
            RemoveExactFavoriteNameRule(_selectedServer);
        }
        else
        {
            AddExactFavoriteNameRule(_selectedServer);
        }
    }

    private void FavoriteButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not ServerViewModel vm)
        {
            return;
        }

        var server = vm.Server;
        var address = ServerRuleUtility.GetServerAddress(server);

        if (_settings.Settings.FavoriteServers.Contains(address))
        {
            RemoveExplicitFavorite(address);
            e.Handled = true;
            return;
        }

        if (HasExactFavoriteNameRule(server))
        {
            RemoveExactFavoriteNameRule(server);
            e.Handled = true;
            return;
        }

        if (GetFavoriteMatch(server).IsRuleFavorite)
        {
            ShowFavoriteChoiceMenu(button, server);
            e.Handled = true;
            return;
        }

        switch (_settings.Settings.FavoriteStarClickBehavior)
        {
            case FavoriteStarClickBehavior.Address:
                FavoriteByAddress(server);
                break;
            case FavoriteStarClickBehavior.ServerName:
                AddExactFavoriteNameRule(server);
                break;
            default:
                ShowFavoriteChoiceMenu(button, server);
                break;
        }

        e.Handled = true;
    }

    private async void AddServerMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new AddServerDialog();
        await dialog.ShowDialog(this);

        if (dialog.Confirmed)
        {
            var entry = new ManualServerEntry
            {
                Address = dialog.ServerAddress,
                Port = dialog.ServerPort,
                IsFavorite = dialog.AddAsFavorite
            };
            _settings.Settings.ManualServers.Add(entry);

            if (dialog.AddAsFavorite)
            {
                _settings.Settings.FavoriteServers.Add($"{dialog.ServerAddress}:{dialog.ServerPort}");
            }

            _settings.Save();
            _logger.Info($"Added manual server: {dialog.ServerAddress}:{dialog.ServerPort}");

            // Refresh to query the new server
            _ = RefreshServersAsync();
        }
    }

    #endregion

    #region Event Handlers - Server List

    /// <summary>
    /// Handles row-specific pointer actions. The custom list view supplies the
    /// actual row data context here, rather than requiring visual-tree guesses
    /// from a nested cell control.
    /// </summary>
    private void OnServerRowPressed(object? sender, ListViewRowPointerEventArgs e)
    {
        if (!e.PointerArgs.GetCurrentPoint(e.RowBorder).Properties.IsMiddleButtonPressed)
            return;

        // A row-level middle click is consumed here so the scroll viewer does
        // not apply its own pointer behavior after the refresh is requested.
        e.PointerArgs.Handled = true;

        if (e.DataContext is not ServerViewModel vm)
            return;

        var server = _browserService.Servers.FirstOrDefault(candidate =>
            $"{candidate.Address}:{candidate.Port}" == vm.AddressDisplay);
        if (server == null)
            return;

        _ = RefreshOneServerAsync(server, "Middle-click refresh");
    }

    /// <summary>
    /// Fired when the built-in selection changes. Updates the backing _selectedServer
    /// and refreshes detail panels.
    /// </summary>
    private void OnServerSelectionChanged(object? sender, EventArgs e)
    {
        if (ServerListView.SelectedItem is ServerViewModel vm)
        {
            _selectedServer = _browserService.Servers.FirstOrDefault(s =>
                $"{s.Address}:{s.Port}" == vm.AddressDisplay);

            if (_selectedServer != null)
            {
                DisplayServerDetails(_selectedServer);
                DisplayWadList(_selectedServer);
                DisplayPlayerList(_selectedServer);
            }
            else
            {
                ClearSelectedServerDetails();
            }
        }
        else
        {
            ClearSelectedServerDetails();
        }
    }

    /// <summary>
    /// Handle row double-click - launch the server.
    /// </summary>
    private void OnServerRowDoubleTapped(object? sender, ListViewRowEventArgs e)
    {
        if (e.DataContext is ServerViewModel vm)
        {
            var server = _browserService.Servers.FirstOrDefault(s =>
                $"{s.Address}:{s.Port}" == vm.AddressDisplay);

            if (server != null)
            {
                if (server.IsRefreshPending)
                {
                    _logger.Info($"Server {server.Address}:{server.Port} is still refreshing");
                    return;
                }

                _ = LaunchServerAsync(server);
            }
        }
    }

    private async Task RefreshOneServerAsync(ServerInfo server, string action)
    {
        if (server.IsRefreshPending)
        {
            _logger.Info($"Server {server.Address}:{server.Port} is already refreshing");
            return;
        }

        _logger.Info($"{action}: {server.Address}:{server.Port}");
        try
        {
            await _browserService.RefreshServerAsync(server);
        }
        catch (Exception ex)
        {
            _logger.Error($"Could not refresh {server.Address}:{server.Port}: {ex.Message}");
        }
        finally
        {
            // Let the batched UI path apply the result. It deliberately waits
            // for any open list context menu so a WAD action is not removed
            // from beneath the pointer while this one server refreshes.
            _serverListNeedsUpdate = true;
        }
    }

    private void ServerListView_SortRequested(
        object? sender,
        ListViewSortEventArgs e)
    {
        _sortDescriptors.Clear();
        _sortDescriptors.AddRange(e.SortDescriptors);
        if (!ReferenceEquals(sender, ServerListView))
            ServerListView.SetSortDescriptors(_sortDescriptors);
        if (_bigUIShell != null
            && !ReferenceEquals(sender, _bigUIShell.ServerListView))
        {
            _bigUIShell.ServerListView.SetSortDescriptors(_sortDescriptors);
        }

        UpdateServerList();
        SaveSettings();
    }

    private void ServerListView_ColumnVisibilityChanged(
        object? sender,
        ListViewColumnVisibilityChangedEventArgs e)
    {
        if (_synchronizingListPreferences)
            return;

        _synchronizingListPreferences = true;
        try
        {
            _settings.Settings.ServerListColumnVisibility[e.ColumnKey] = e.IsVisible;

            if (!ReferenceEquals(sender, ServerListView))
                ServerListView.SetColumnVisible(e.ColumnKey, e.IsVisible);
            if (_bigUIShell != null
                && !ReferenceEquals(sender, _bigUIShell.ServerListView))
            {
                _bigUIShell.ServerListView.SetColumnVisible(
                    e.ColumnKey,
                    e.IsVisible);
            }

            if (e.ColumnKey == FavoriteColumnKey)
            {
                _settings.Settings.ShowFavoritesColumn = e.IsVisible;
                UpdateMenuCheckMark(
                    ShowFavoritesColumnMenuItem,
                    e.IsVisible);
                foreach (var serverVm in Servers)
                    serverVm.NotifyFavoritesColumnChanged();
            }

            PopulateServerListColumnsMenu();
        }
        finally
        {
            _synchronizingListPreferences = false;
        }

        SaveSettings();
    }

    private void ServerListView_ColumnOrderChanged(
        object? sender,
        ListViewColumnOrderChangedEventArgs e)
    {
        if (_synchronizingListPreferences)
            return;

        _synchronizingListPreferences = true;
        try
        {
            // Sort descriptors carry both a display index and a stable key.
            // Re-key the window-level descriptors before the next refresh so a
            // dragged column never makes the data sort by the wrong field.
            var reorderedSorts = new List<ListViewSortDescriptor>();
            foreach (var descriptor in _sortDescriptors)
            {
                var newIndex = -1;
                for (var i = 0; i < e.ColumnKeys.Count; i++)
                {
                    if (e.ColumnKeys[i].Equals(
                            descriptor.ColumnKey,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        newIndex = i;
                        break;
                    }
                }

                if (newIndex >= 0)
                {
                    reorderedSorts.Add(new ListViewSortDescriptor(
                        newIndex,
                        descriptor.ColumnKey,
                        descriptor.Ascending));
                }
            }
            _sortDescriptors.Clear();
            _sortDescriptors.AddRange(reorderedSorts);

            _settings.Settings.ServerListColumnOrder = e.ColumnKeys.ToList();

            if (!ReferenceEquals(sender, ServerListView))
                ServerListView.SetColumnOrder(e.ColumnKeys);
            if (_bigUIShell != null
                && !ReferenceEquals(sender, _bigUIShell.ServerListView))
            {
                _bigUIShell.ServerListView.SetColumnOrder(e.ColumnKeys);
            }
        }
        finally
        {
            _synchronizingListPreferences = false;
        }

        SaveSettings();
    }

    private void ServerContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_selectedServer == null
            || _selectedServer.IsRefreshPending
            || ServerListView.SelectedItem is not ServerViewModel)
        {
            e.Cancel = true;
            return;
        }

        var hasServerWebsite = TryGetSelectedServerWebsiteUri(out _);
        if (OpenServerUrlMenuItem != null)
        {
            OpenServerUrlMenuItem.IsEnabled = hasServerWebsite;
        }

        if (CopyServerUrlMenuItem != null)
        {
            CopyServerUrlMenuItem.IsEnabled = hasServerWebsite;
        }

        if (_selectedServer != null)
        {
            if (ToggleAddressFavoriteMenuItem != null)
            {
                var favoriteMatch = GetFavoriteMatch(_selectedServer);
                ToggleAddressFavoriteMenuItem.Header = favoriteMatch.IsExplicitAddressFavorite
                    ? "_Remove Address Favorite"
                    : "Add _Address to Favorites";
            }

            if (ToggleNameFavoriteMenuItem != null)
            {
                var comparableName = ServerRuleUtility.GetComparableServerName(_selectedServer);
                var hasExactNameRule = HasExactFavoriteNameRule(comparableName);
                ToggleNameFavoriteMenuItem.Header = hasExactNameRule
                    ? "Remove Server _Name Favorite"
                    : GetFavoriteMatch(_selectedServer).IsRuleFavorite
                        ? "Add Exact Server _Name Favorite"
                        : "Add Server _Name to Favorites";
                ToggleNameFavoriteMenuItem.IsEnabled = !string.IsNullOrWhiteSpace(comparableName);
            }
        }
    }

    // Early returns from prompts must also end the pending status. Leave a
    // more specific error or a newer refresh message alone on those paths.
    internal sealed class JoinStatus : IDisposable
    {
        private readonly TextBlock _label;
        private string? _pending;

        public JoinStatus(TextBlock label)
        {
            _label = label;
            Stage("Checking game installation...");
        }

        public void Stage(string message) => _label.Text = _pending = message;

        public void Finish(string message)
        {
            _pending = null;
            _label.Text = message;
        }

        public void Dispose()
        {
            if (_pending != null && _label.Text == _pending)
                Finish("Join cancelled.");
        }
    }

    private async Task LaunchServerAsync(ServerInfo server)
    {
        if (_isJoiningServer)
            return;
        _isJoiningServer = true;
        using var joinCancellation = new CancellationTokenSource();
        var joinToken = joinCancellation.Token;
        void CancelJoin(object? sender, WindowClosingEventArgs args) => joinCancellation.Cancel();
        Closing += CancelJoin;
        using var status = new JoinStatus(StatusLabel);
        try
        {
            var launcher = GameLauncher.Instance;
            var resolvedWads = new Dictionary<string, WadResolutionResult>(StringComparer.OrdinalIgnoreCase);

            // Check if executable is configured
            if (!await Task.Run(() => launcher.IsExecutableConfigured(server), joinToken))
            {
                var exeType = server.IsTestingServer ? "Testing versions folder" : "Stable executable";
                _logger.Warning($"Zandronum {exeType} not configured");

                var dialog = new Window
                {
                    Title = "Zandronum Path Not Set",
                    Width = 400,
                    Height = 150,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new StackPanel
                    {
                        Margin = new Thickness(20),
                        Spacing = 15,
                        Children =
                        {
                            new TextBlock { Text = $"Zandronum {exeType} is not configured.\n\nWould you like to configure it now in Settings?", TextWrapping = TextWrapping.Wrap },
                            new StackPanel
                            {
                                Orientation = Avalonia.Layout.Orientation.Horizontal,
                                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                                Spacing = 10,
                                Children =
                                {
                                    new Button { Content = "Yes", Width = 80 },
                                    new Button { Content = "No", Width = 80 }
                                }
                            }
                        }
                    }
                };

                var openSettings = false;
                if (dialog.Content is StackPanel sp && sp.Children.LastOrDefault() is StackPanel buttons)
                {
                    if (buttons.Children[0] is Button yesBtn) yesBtn.Click += (_, _) => { openSettings = true; dialog.Close(); };
                    if (buttons.Children[1] is Button noBtn) noBtn.Click += (_, _) => dialog.Close();
                }

                await dialog.ShowDialog(this);

                if (openSettings)
                {
                    var settingsDialog = new UnifiedSettingsDialog();
                    await ShowSettingsDialogAsync(settingsDialog);
                    if (settingsDialog.SettingsChanged)
                    {
                        LoadSettings(restoreWindowLayout: false);
                        await Task.Run(() => LoadWadSettings(_settings.Settings, joinToken), joinToken);
                        UpdateRowHeights();
                        UpdateServerList();
                    }
                }
                status.Finish("Join stopped. Check the game path in Settings.");
                return;
            }

            if (!server.IsTestingServer)
            {
                var requiredStableVersion = launcher.GetRequiredStableVersion(server);
                if (!string.IsNullOrEmpty(requiredStableVersion)
                    && !await Task.Run(() => launcher.IsStableVersionInstalled(server), joinToken))
                {
                    var installedStableVersion = await Task.Run(() =>
                        _stableReleaseService.TryGetInstalledStableVersion(_settings.Settings.ZandronumPath, out var detectedVersion, out _)
                            ? detectedVersion : null, joinToken);

                    var stableVersionMessage = string.IsNullOrEmpty(installedStableVersion)
                        ? $"ZScape could not identify your configured stable version.\n\nWould you like to install '{requiredStableVersion}' as the current stable version in the Zandronum folder and move the current files into {ZandronumStableReleaseService.OldVersionsFolderName}?"
                        : _stableReleaseService.CompareStableVersions(requiredStableVersion, installedStableVersion) > 0
                            ? $"This server requires newer stable version '{requiredStableVersion}', but your configured stable install is '{installedStableVersion}'.\n\nDownload it as the current stable version and move '{installedStableVersion}' into {ZandronumStableReleaseService.OldVersionsFolderName}?"
                            : $"This server requires older stable version '{requiredStableVersion}', but your configured stable install is '{installedStableVersion}'.\n\nDownload it into {ZandronumStableReleaseService.OldVersionsFolderName} and keep '{installedStableVersion}' as the current version?";

                    status.Stage("Waiting for stable version approval...");
                    var confirmDownload = await ShowConfirmDialogAsync(
                        "Stable Version Not Found",
                        stableVersionMessage);

                    if (confirmDownload)
                    {
                        if (!await DownloadStableVersionAsync(requiredStableVersion, joinToken))
                        {
                            status.Finish("Stable version installation incomplete.");
                            return;
                        }
                    }
                    else
                    {
                        return;
                    }
                }
            }

            // For testing servers, check if the specific version is installed
            if (server.IsTestingServer
                && !await Task.Run(() => launcher.IsTestingVersionInstalled(server), joinToken))
            {
                var hasArchive = !string.IsNullOrEmpty(server.TestingArchive);

                if (hasArchive)
                {
                    var coreVersion = GameLauncher.ExtractCoreVersion(server.GameVersion);
                    status.Stage("Waiting for test version approval...");
                    var confirmDownload = await ShowConfirmDialogAsync(
                        "Testing Version Not Found",
                        $"Testing version '{coreVersion}' is not installed.\n\nWould you like to download it now?");

                    if (confirmDownload)
                    {
                        if (!await DownloadTestingVersionAsync(server))
                        {
                            status.Finish("Test version installation incomplete.");
                            return;
                        }
                    }
                    else
                    {
                        return;
                    }
                }
                else
                {
                    _logger.Warning($"Testing version '{GameLauncher.ExtractCoreVersion(server.GameVersion)}' not installed and no download URL available");
                    status.Finish("Required test version unavailable.");
                    return;
                }
            }


            status.Stage("Checking WADs...");
            var pendingWads = new Dictionary<string, WadInfo>(StringComparer.OrdinalIgnoreCase);
            var optionalCandidateWads = new Dictionary<string, WadInfo>(StringComparer.OrdinalIgnoreCase);
            var downloadBehavior = _settings.Settings.DownloadDialogBehavior;
            var autoDownloadRequiredWads = downloadBehavior == DownloadDialogBehavior.AutoDownloadRequiredWads;
            var optionalPwadMode = _settings.Settings.OptionalPwadDownloadMode;
            var skippedOptionalPwads = GetSkippedOptionalPwadNames();
            var downloadSelectionConfirmed = false;
            var hasOptionalServerHashes = server.PWADs.Any(p => p.IsOptional && !string.IsNullOrEmpty(p.Hash));
            var optionalHashMismatchesByName = new Dictionary<string, GameLauncher.WadHashMismatch>(StringComparer.OrdinalIgnoreCase);
            var optionalWadsExcludedFromLaunch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var optionalHashStateChanged = false;
            var serverWadSourceUrl = Uri.TryCreate(server.Website, UriKind.Absolute, out var serverWebsiteUri)
                ? serverWebsiteUri.ToString()
                : null;

            void AddWadsToDictionary(Dictionary<string, WadInfo> target, IEnumerable<WadInfo> wads, bool isOptional)
            {
                foreach (var wad in wads)
                {
                    wad.ServerUrl ??= serverWadSourceUrl;
                    wad.IsOptional = isOptional;
                    target[wad.FileName] = wad;
                }
            }

            void AddPendingWads(IEnumerable<WadInfo> wads, bool isOptional = false) =>
                AddWadsToDictionary(pendingWads, wads, isOptional);

            void AddOptionalCandidateWads(IEnumerable<WadInfo> wads) =>
                AddWadsToDictionary(optionalCandidateWads, wads, isOptional: true);

            async Task ResolveSelectedOptionalHashMismatchesAsync(IEnumerable<WadInfo> selectedOptionalWads)
            {
                var selectedOptionalNames = selectedOptionalWads
                    .Select(wad => wad.FileName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var selectedMismatches = optionalHashMismatchesByName.Values
                    .Where(mismatch => selectedOptionalNames.Contains(mismatch.WadName))
                    .ToList();

                if (selectedMismatches.Count == 0)
                {
                    return;
                }

                var resolved = await RunJoinPreparationWithDialogAsync(
                    "Resolving optional WAD versions...", (progress, token) =>
                    {
                        var wads = launcher.ResolveHashMismatches(selectedMismatches, token, progress, resolvedWads);
                        _wadManager.RefreshCache(token);
                        return Task.FromResult(wads);
                    }, joinToken);
                AddPendingWads(resolved, isOptional: true);
                optionalHashStateChanged = true;
            }

        var requiredPreparation = await RunJoinPreparationWithDialogAsync(
            "Checking required WADs...",
            (progress, token) => launcher.PrepareWadsForJoinAsync(server, optional: false, progress, token, resolvedWads),
            joinToken);
        var missingWads = requiredPreparation.MissingWads;
        var missingRestrictedIwads = missingWads
            .Where(missing => WadManager.IsForbiddenWad(missing.Name))
            .Select(missing => Path.GetFileName(missing.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (missingRestrictedIwads.Count > 0)
        {
            var missingIwadList = string.Join(", ", missingRestrictedIwads);
            await ShowMessageAsync(
                "Commercial IWAD Required",
                $"This server requires {missingIwadList}.\n\n"
                + "ZScape cannot download commercial IWADs automatically. "
                + "Place your legal copy in the configured WAD folder or "
                + "Zandronum folder, then try again.");
            _logger.Warning(
                $"Server join requires a locally supplied commercial IWAD: "
                + missingIwadList);
            status.Finish("Required IWAD missing.");
            return;
        }

        AddPendingWads(requiredPreparation.NeedsDownload);

        var hasHashedPwads = server.PWADs.Any(p => !string.IsNullOrEmpty(p.Hash));
        var hashVerificationEnabled = _settings.Settings.EnableWadHashVerification;
        if (hasHashedPwads && hashVerificationEnabled)
        {
            var hashVerification = await VerifyWadHashesWithDialogAsync(server, resolvedWads);
            if (hashVerification.Action == HashVerificationDialogAction.Cancelled)
            {
                _logger.Info("Server join cancelled during WAD hash verification.");
                return;
            }

            if (hashVerification.Action == HashVerificationDialogAction.Skipped)
            {
                resolvedWads.Clear();
                _logger.Info("WAD hash verification skipped; continuing server join.");
            }

            var hashMismatches = hashVerification.Mismatches;
            var requiredHashMismatches = hashMismatches.Where(mismatch => !mismatch.IsOptional).ToList();
            if (requiredHashMismatches.Count > 0)
            {
                var resolved = await RunJoinPreparationWithDialogAsync(
                    "Resolving required WAD versions...", (progress, token) =>
                    {
                        var wads = launcher.ResolveHashMismatches(requiredHashMismatches, token, progress, resolvedWads);
                        _wadManager.RefreshCache(token);
                        return Task.FromResult(wads);
                    }, joinToken);
                AddPendingWads(resolved);
            }

            var optionalHashMismatches = hashMismatches.Where(mismatch => mismatch.IsOptional).ToList();
            foreach (var mismatch in optionalHashMismatches)
            {
                optionalHashMismatchesByName[mismatch.WadName] = mismatch;
                optionalWadsExcludedFromLaunch.Add(mismatch.WadName);
            }

            if (optionalPwadMode != OptionalPwadDownloadMode.NeverDownload)
            {
                AddOptionalCandidateWads(optionalHashMismatches.Select(mismatch => new WadInfo(mismatch.WadName, mismatch.ExpectedHash)));
            }
        }
        else if (hasHashedPwads)
        {
            _logger.Info(
                $"WAD hash verification is disabled; joining {server.Address}:{server.Port} without local MD5 checks.");
        }

        if (optionalPwadMode != OptionalPwadDownloadMode.NeverDownload)
        {
            var optionalPreparation = await RunJoinPreparationWithDialogAsync(
                "Checking optional WADs...",
                (progress, token) => launcher.PrepareWadsForJoinAsync(server, optional: true, progress, token, resolvedWads),
                joinToken);
            AddOptionalCandidateWads(optionalPreparation.NeedsDownload);
        }

        if (optionalCandidateWads.Count > 0)
        {
            if (optionalPwadMode == OptionalPwadDownloadMode.AlwaysDownload)
            {
                var autoSelectedOptionalWads = optionalCandidateWads.Values
                    .Where(wad => !skippedOptionalPwads.Contains(wad.FileName))
                    .ToList();

                var autoSelectedMissingOptionalWads = autoSelectedOptionalWads
                    .Where(wad => !optionalHashMismatchesByName.ContainsKey(wad.FileName))
                    .ToList();

                AddPendingWads(autoSelectedMissingOptionalWads, isOptional: true);
                await ResolveSelectedOptionalHashMismatchesAsync(autoSelectedOptionalWads);
            }
            else if (optionalPwadMode == OptionalPwadDownloadMode.AskEachTime)
            {
                var requiredSelectionWads = pendingWads.Values.Where(wad => !wad.IsOptional).OrderBy(wad => wad.FileName).ToList();
                var optionalSelectionWads = optionalCandidateWads.Values.OrderBy(wad => wad.FileName).ToList();
                _logger.Info($"Showing optional WAD selection dialog for {server.Address}:{server.Port}: {requiredSelectionWads.Count} required, {optionalSelectionWads.Count} optional.");

                var selectionDialog = new OptionalWadSelectionDialog(
                    requiredSelectionWads,
                    optionalSelectionWads,
                    skippedOptionalPwads,
                    allowOptionalSelection: true);

                var selectionAccepted = await selectionDialog.ShowDialog<bool>(this);
                if (!selectionAccepted)
                {
                    _logger.Info("Server join cancelled during optional WAD selection.");
                    return;
                }

                var selectedOptionalWads = selectionDialog.SelectedOptionalWads;
                var selectedMissingOptionalWads = selectedOptionalWads
                    .Where(wad => !optionalHashMismatchesByName.ContainsKey(wad.FileName))
                    .ToList();

                AddPendingWads(selectedMissingOptionalWads, isOptional: true);
                await ResolveSelectedOptionalHashMismatchesAsync(selectedOptionalWads);
                downloadSelectionConfirmed = true;

                if (selectionDialog.RememberSkippedSelections)
                {
                    RememberSkippedOptionalPwads(selectionDialog);
                }
            }
        }

        if (pendingWads.Count > 0)
        {
            var requiredWads = pendingWads.Values.Where(wad => !wad.IsOptional).OrderBy(wad => wad.FileName).ToList();
            var optionalWads = pendingWads.Values.Where(wad => wad.IsOptional).OrderBy(wad => wad.FileName).ToList();
            var hasRequiredWads = requiredWads.Count > 0;
            var shouldDownload = true;

            if (!downloadSelectionConfirmed)
            {
                if (hasRequiredWads && autoDownloadRequiredWads)
                {
                    if (optionalWads.Count > 0)
                    {
                        _logger.Info($"Auto-downloading {requiredWads.Count} required WAD(s) and {optionalWads.Count} optional WAD(s) based on settings.");
                    }
                    else
                    {
                        _logger.Info($"Auto-downloading {requiredWads.Count} required WAD(s) based on settings.");
                    }
                }
                else if (!hasRequiredWads && optionalPwadMode == OptionalPwadDownloadMode.AlwaysDownload)
                {
                    _logger.Info($"Auto-downloading {optionalWads.Count} optional WAD(s) based on settings.");
                }
                else
                {
                    _logger.Info($"Showing WAD review dialog for {server.Address}:{server.Port}: {requiredWads.Count} required, {optionalWads.Count} optional.");

                    var reviewDialog = new OptionalWadSelectionDialog(
                        requiredWads,
                        optionalWads,
                        skippedOptionalPwads: null,
                        allowOptionalSelection: false);

                    shouldDownload = await reviewDialog.ShowDialog<bool>(this);
                }
            }

            if (!shouldDownload)
            {
                if (hasRequiredWads)
                {
                    _logger.Info("Server join cancelled because required WAD download was declined.");
                    return;
                }

                _logger.Info("Optional WAD download skipped.");
            }

            if (shouldDownload)
            {
                var wadsToDownload = pendingWads.Values.OrderBy(wad => wad.FileName).ToList();
                var downloader = new WadDownloader(
                    _settings.Settings.DownloadSites.Count > 0 ? _settings.Settings.DownloadSites : null,
                    _browserService.Servers);

                var downloadDialog = new WadDownloadDialog(wadsToDownload, _wadManager.DownloadPath, downloader, isServerJoinContext: true);

                status.Stage("Downloading WADs...");
                await downloadDialog.ShowDialog(this);

                status.Stage("Checking downloaded WADs...");
                var stillMissing = await RunJoinPreparationWithDialogAsync(
                    "Checking downloaded WADs...", (_, token) =>
                    {
                        _wadManager.RefreshCache(token);
                        return Task.FromResult(launcher.CheckRequiredWads(server, token, resolvedWads).MissingWads);
                    }, joinToken);
                if (stillMissing.Count > 0)
                {
                    _logger.Warning($"Still missing WADs: {string.Join(", ", stillMissing.Take(5).Select(w => w.Name))}");
                    status.Finish("Required WADs still missing.");
                    return;
                }
            }
        }

        if (hashVerificationEnabled && hasOptionalServerHashes && optionalHashStateChanged)
        {
            var optionalHashVerification = await VerifyOptionalWadHashesWithDialogAsync(server, resolvedWads);
            if (optionalHashVerification.Action == HashVerificationDialogAction.Cancelled)
            {
                _logger.Info("Server join cancelled during optional WAD hash verification.");
                return;
            }

            if (optionalHashVerification.Action == HashVerificationDialogAction.Skipped)
            {
                foreach (var pwad in server.PWADs.Where(pwad => pwad.IsOptional))
                    resolvedWads.Remove(pwad.Name);
                _logger.Info("Optional WAD hash verification skipped; continuing server join.");
            }

            optionalWadsExcludedFromLaunch = optionalHashVerification.Mismatches
                .Select(mismatch => mismatch.WadName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

            // Prompt for passwords if needed
            string? connectPassword = null;
            string? joinPassword = null;

            if (server.IsPassworded)
            {
                status.Stage("Waiting for connect password...");
                connectPassword = await PromptForPasswordAsync("Connect Password", "This server requires a password to connect:");
                if (connectPassword == null) return;
            }

            if (server.RequiresJoinPassword)
            {
                status.Stage("Waiting for join password...");
                joinPassword = await PromptForPasswordAsync("Join Password", "This server requires a password to join the game:");
                if (joinPassword == null) return;
            }

            // Launch the game
            status.Stage("Launching Zandronum...");
            if (await RunJoinPreparationWithDialogAsync(
                    "Preparing connection...", (_, token) => Task.FromResult(
                        launcher.LaunchGame(server, connectPassword, joinPassword, optionalWadsExcludedFromLaunch, token, resolvedWads)),
                    joinToken))
            {
                status.Finish("Zandronum launched.");
                _logger.Success($"Launched connection to {server.Name}");
            }
            else
            {
                status.Finish("Launch failed. See the log for details.");
            }
        }
        catch (OperationCanceledException)
        {
            _logger.Info("Server join cancelled during preparation.");
        }
        catch (Exception ex)
        {
            status.Finish("Join failed. See the log for details.");
            _logger.Exception($"Launch flow failed for {server.Address}:{server.Port}", ex);
            _logger.Error($"Join failed unexpectedly. See {_logger.LogFilePath} for details.");
        }
        finally
        {
            Closing -= CancelJoin;
            _isJoiningServer = false;
        }
    }

    private async Task<T> RunJoinPreparationWithDialogAsync<T>(
        string status,
        Func<IProgress<SaveStateProgress>, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        T result = default!;
        var dialog = new UpdateProgressDialog(async (progress, dialogToken) =>
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, dialogToken);
            result = await action(progress, linkedCancellation.Token);
            linkedCancellation.Token.ThrowIfCancellationRequested();
            return true;
        }, "Preparing Server Connection", status, "preparing server connection");
        using var ownerCancellation = cancellationToken.Register(() => Dispatcher.UIThread.Post(dialog.CancelOperation));
        await dialog.ShowDialog<bool>(this);
        cancellationToken.ThrowIfCancellationRequested();
        if (dialog.WasCancelled)
            throw new OperationCanceledException();
        if (!dialog.SaveSucceeded)
            throw dialog.OperationError ?? new InvalidOperationException("Server preparation did not complete.");
        return result;
    }

    private enum HashVerificationDialogAction
    {
        Completed,
        Skipped,
        Cancelled
    }

    private sealed record HashVerificationDialogResult(
        List<GameLauncher.WadHashMismatch> Mismatches,
        HashVerificationDialogAction Action);

    private Task<HashVerificationDialogResult> VerifyOptionalWadHashesWithDialogAsync(
        ServerInfo server, IDictionary<string, WadResolutionResult> resolvedWads)
    {
        return VerifyWadHashesWithDialogAsync(
            server,
            "Verifying Optional PWAD Hashes",
            (currentServer, progress, token) => GameLauncher.Instance.VerifyOptionalWadHashesAsync(currentServer, progress, token, resolvedWads),
            currentServer => GameLauncher.Instance.CheckCachedOptionalWadHashes(currentServer, resolvedWads));
    }

    private async Task<HashVerificationDialogResult> VerifyWadHashesWithDialogAsync(
        ServerInfo server, IDictionary<string, WadResolutionResult> resolvedWads)
    {
        return await VerifyWadHashesWithDialogAsync(
            server,
            "Verifying WAD Hashes",
            (currentServer, progress, token) => GameLauncher.Instance.VerifyWadHashesAsync(currentServer, progress, token, resolvedWads),
            currentServer => GameLauncher.Instance.CheckCachedWadHashes(currentServer, resolvedWads));
    }

    private async Task<HashVerificationDialogResult> VerifyWadHashesWithDialogAsync(
        ServerInfo server,
        string dialogTitle,
        Func<ServerInfo, IProgress<GameLauncher.HashVerificationProgress>, CancellationToken, Task<List<GameLauncher.WadHashMismatch>>> verifyAsync,
        Func<ServerInfo, GameLauncher.CachedWadHashVerificationResult> checkCachedHashes)
    {
        // The cache check inspects only file metadata and existing full MD5s.
        // Run it away from the UI thread because a configured WAD path may live
        // on a slow external or network drive. Only an all-file full-hash match
        // can bypass the verification dialog; a cache miss or mismatch falls
        // through to the existing verifier unchanged.
        var cachedVerification = await Task.Run(() => checkCachedHashes(server));
        if (cachedVerification.AllHashesMatch)
        {
            _logger.Info(
                $"Skipped WAD hash calculation and dialog: {cachedVerification.VerifiedFileCount} cached full MD5 value(s) match {server.Address}:{server.Port}.");
            return new HashVerificationDialogResult([], HashVerificationDialogAction.Completed);
        }

        var settings = SettingsService.Instance.Settings;
        var concurrency = settings.HashVerificationConcurrency;
        bool isConcurrent = concurrency != 1;

        // Fixed dialog height - slots will fill the available space
        const int dialogHeight = 500;
        const int headerHeight = 90; // Space for title, progress bar, count label
        const int footerHeight = 48; // Space for Skip and Cancel Connection
        const int slotHeight = 20; // Height per file slot

        // Calculate how many slots can fit
        int maxSlotsForHeight = (dialogHeight - headerHeight - footerHeight) / slotHeight;
        int displaySlots = isConcurrent ? maxSlotsForHeight : 1;

        var progressWindow = new Window
        {
            Title = dialogTitle,
            Width = 500,
            Height = isConcurrent ? dialogHeight : 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        // Main container
        var mainPanel = new StackPanel();

        // Status label - for sequential mode: "Hashing filename.pk3..."
        // For concurrent mode: "Concurrent mode (N files)"
        var statusLabel = new TextBlock
        {
            Text = isConcurrent ? $"Concurrent mode ({(concurrency == 0 ? "unlimited" : concurrency.ToString())} files)" : "Initializing...",
            Margin = new Thickness(0, 0, 0, 4),
            FontSize = 14
        };
        mainPanel.Children.Add(statusLabel);

        // File label - for sequential only
        var fileLabel = new TextBlock
        {
            Text = "",
            Margin = new Thickness(0, 0, 0, 4),
            FontSize = 12,
            Foreground = Brushes.Gray,
            IsVisible = !isConcurrent
        };
        mainPanel.Children.Add(fileLabel);

        // Overall progress bar
        var progressBar = new OverallProgressControl
        {
            Margin = new Thickness(0, 0, 0, 4)
        };
        mainPanel.Children.Add(progressBar);
        var latestOverallProgress = OverallOperationProgress.Initial;

        // Count and file size row
        var infoRow = new Grid();
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });

        var countLabel = new TextBlock
        {
            Text = "0 / 0",
            FontSize = 12,
            Foreground = Brushes.Gray
        };
        Grid.SetColumn(countLabel, 0);
        infoRow.Children.Add(countLabel);

        var fileSizeLabel = new TextBlock
        {
            Text = "",
            FontSize = 12,
            Foreground = Brushes.Gray,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        Grid.SetColumn(fileSizeLabel, 1);
        infoRow.Children.Add(fileSizeLabel);

        mainPanel.Children.Add(infoRow);

        // Alternating row colors
        var evenRowBrush = new SolidColorBrush(Color.FromRgb(50, 50, 55));
        var oddRowBrush = Brushes.Transparent;

        // Per-file progress panels for concurrent mode
        var fileProgressPanels = new List<(Border Container, ProgressBar Bar, TextBlock Label)>();
        if (isConcurrent)
        {
            var filePanelsContainer = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };

            for (int i = 0; i < displaySlots; i++)
            {
                // Use Border for background color, not StackPanel
                var filePanel = new Border
                {
                    Padding = new Thickness(4, 2, 4, 2),
                    Background = (i % 2 == 0) ? evenRowBrush : oddRowBrush,
                    IsVisible = false,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
                };

                var fileInfoRow = new Grid { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
                fileInfoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                fileInfoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var fileLabelItem = new TextBlock
                {
                    Text = "",
                    FontSize = 14,
                    TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Grid.SetColumn(fileLabelItem, 0);
                fileInfoRow.Children.Add(fileLabelItem);

                var miniBar = new ProgressBar
                {
                    Height = 14,
                    Minimum = 0,
                    Maximum = 100,
                    MinWidth = 100,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
                Grid.SetColumn(miniBar, 1);
                fileInfoRow.Children.Add(miniBar);

                filePanel.Child = fileInfoRow;
                filePanelsContainer.Children.Add(filePanel);
                fileProgressPanels.Add((filePanel, miniBar, fileLabelItem));
            }

            mainPanel.Children.Add(filePanelsContainer);
        }

        var cts = new CancellationTokenSource();
        var mismatches = new List<GameLauncher.WadHashMismatch>();
        var dialogAction = HashVerificationDialogAction.Completed;
        var verificationFinished = false;
        Exception? verificationError = null;

        void RequestDialogAction(HashVerificationDialogAction action)
        {
            if (verificationFinished)
                return;

            dialogAction = action;
            progressBar.UpdateProgress(latestOverallProgress with
            {
                EstimatedTimeRemaining = null,
                IsStopped = true
            });
            cts.Cancel();
            progressWindow.Close();
        }

        var actionPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var skipButton = new Button
        {
            Content = "Skip Verification",
            MinWidth = 130
        };
        var cancelButton = new Button
        {
            Content = "Cancel Connection",
            MinWidth = 135
        };
        skipButton.Click += (_, _) => RequestDialogAction(HashVerificationDialogAction.Skipped);
        cancelButton.Click += (_, _) => RequestDialogAction(HashVerificationDialogAction.Cancelled);
        actionPanel.Children.Add(skipButton);
        actionPanel.Children.Add(cancelButton);

        // Keep actions in their own auto-sized grid row. The verification
        // content changes height as file slots appear/disappear, but this
        // footer remains anchored to the bottom of the dialog.
        var dialogLayout = new Grid { Margin = new Thickness(16, 10, 16, 8) };
        dialogLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        dialogLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(mainPanel, 0);
        Grid.SetRow(actionPanel, 1);
        dialogLayout.Children.Add(mainPanel);
        dialogLayout.Children.Add(actionPanel);
        progressWindow.Content = dialogLayout;

        // Closing the window with Alt+F4, the title-bar X, or the owner closing
        // is equivalent to cancelling the pending connection.
        progressWindow.Closing += (_, _) =>
        {
            if (!verificationFinished && dialogAction == HashVerificationDialogAction.Completed)
            {
                dialogAction = HashVerificationDialogAction.Cancelled;
                cts.Cancel();
            }
        };

        var progress = new Progress<GameLauncher.HashVerificationProgress>(p =>
        {
            if (verificationFinished || dialogAction != HashVerificationDialogAction.Completed)
                return;

            if (!isConcurrent)
            {
                statusLabel.Text = p.Status;
                fileLabel.Text = p.CurrentFile;
            }

            latestOverallProgress = p.OverallProgress;
            progressBar.UpdateProgress(latestOverallProgress);

            countLabel.Text = $"{p.CurrentIndex} / {p.TotalFiles}";

            // Show per-file progress if concurrent mode
            if (isConcurrent && p.FileProgress != null && p.FileProgress.Count > 0)
            {
                var allInProgress = p.FileProgress
                    .Where(kv => kv.Value.BytesProcessed > 0 && kv.Value.BytesProcessed < kv.Value.TotalBytes)
                    .Select(kv => new
                    {
                        Key = kv.Key,
                        Value = kv.Value,
                        Percent = (int)(kv.Value.ReadFraction * 100)
                    })
                    .OrderByDescending(x => x.Percent)
                    .ToList();

                var totalHashing = allInProgress.Count;
                var displayedItems = allInProgress.Take(displaySlots).ToList();

                // Update per-file panels
                for (int i = 0; i < fileProgressPanels.Count; i++)
                {
                    var (panel, miniBar, label) = fileProgressPanels[i];
                    if (i < displayedItems.Count)
                    {
                        var item = displayedItems[i];
                        var fileName = Path.GetFileName(item.Value.FileName ?? item.Key);
                        var processed = item.Value.BytesProcessed / 1024.0 / 1024.0;
                        var total = item.Value.TotalBytes / 1024.0 / 1024.0;
                        miniBar.Value = Math.Min(100, item.Percent);
                        label.Text = $"{fileName}: {item.Percent}% ({processed:0.##} / {total:0.##} MB)";
                        panel.IsVisible = true;
                    }
                    else
                    {
                        panel.IsVisible = false;
                    }
                }

                fileSizeLabel.Text = $"{totalHashing} file(s) hashing";
            }
            else if (p.FileSize > 0)
            {
                fileSizeLabel.Text = $"{p.BytesProcessed / 1024.0 / 1024.0:0.##} / {p.FileSize / 1024.0 / 1024.0:0.##} MB";
            }
            else
            {
                fileSizeLabel.Text = "";
            }
        });

        var verificationCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task RunVerificationAsync()
        {
            try
            {
                mismatches = await verifyAsync(server, progress, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Skip and Cancel both cancel the hash operation. The button/X
                // action is retained so the caller can decide whether to launch.
                if (dialogAction == HashVerificationDialogAction.Completed)
                    dialogAction = HashVerificationDialogAction.Cancelled;
            }
            catch (Exception ex)
            {
                verificationError = ex;
                dialogAction = HashVerificationDialogAction.Cancelled;
                _logger.Error($"Hash verification failed: {ex.Message}");
            }
            finally
            {
                verificationFinished = true;
                verificationCompleted.TrySetResult(true);
                Dispatcher.UIThread.Post(() =>
                {
                    if (progressWindow.IsVisible)
                        progressWindow.Close();
                });
            }
        }

        progressWindow.Opened += (_, _) => _ = RunVerificationAsync();

        await progressWindow.ShowDialog(this);
        await verificationCompleted.Task;
        cts.Dispose();
        if (verificationError != null)
        {
            StatusLabel.Text = "WAD verification failed.";
            await ShowMessageAsync("WAD Hash Verification Failed", verificationError.Message);
        }

        // A skipped verification intentionally contributes no mismatch data:
        // continue with the local files exactly as they are.
        var resultMismatches = dialogAction == HashVerificationDialogAction.Completed
            ? mismatches
            : [];
        return new HashVerificationDialogResult(resultMismatches, dialogAction);
    }

    private async Task<bool> DownloadTestingVersionAsync(ServerInfo server)
    {
        var launcher = GameLauncher.Instance;

        var progressWindow = new Window
        {
            Title = $"Downloading {GameLauncher.ExtractCoreVersion(server.GameVersion)}",
            Width = 480,
            Height = 210,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var statusLabel = new TextBlock
        {
            Text = "Starting download...",
            Margin = new Thickness(20, 20, 20, 4),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        };
        var progressDetailLabel = new TextBlock
        {
            Text = string.Empty,
            Margin = new Thickness(20, 0, 20, 2),
            Foreground = Brushes.LightGray
        };
        var speedLabel = new TextBlock
        {
            Text = string.Empty,
            Margin = new Thickness(20, 0, 20, 2),
            Foreground = Brushes.LightGray
        };
        var etaLabel = new TextBlock
        {
            Text = string.Empty,
            Margin = new Thickness(20, 0, 20, 2),
            Foreground = Brushes.LightGray
        };
        var threadsLabel = new TextBlock
        {
            Text = string.Empty,
            Margin = new Thickness(20, 0, 20, 6),
            Foreground = Brushes.LightGray
        };
        var progressBar = new ProgressBar { Margin = new Thickness(20, 4, 20, 5), Height = 20, Minimum = 0, Maximum = 100 };
        var cancelButton = new Button { Content = "Cancel", Width = 100, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };

        progressWindow.Content = new StackPanel
        {
            Children = { statusLabel, progressDetailLabel, speedLabel, etaLabel, threadsLabel, progressBar, cancelButton }
        };

        var cancelled = false;
        cancelButton.Click += (_, _) => { cancelled = true; progressWindow.Close(); };

        var result = false;

        void OnProgress(object? sender, GameLauncher.TestingBuildDownloadProgress e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                statusLabel.Text = e.Status;
                progressBar.Value = e.ProgressPercent;

                progressDetailLabel.Text = e.TotalBytes > 0
                    ? $"Transferred: {FormatUtils.FormatBytes(e.DownloadedBytes)} / {FormatUtils.FormatBytes(e.TotalBytes)}"
                    : e.DownloadedBytes > 0
                        ? $"Transferred: {FormatUtils.FormatBytes(e.DownloadedBytes)}"
                        : string.Empty;

                speedLabel.Text = e.BytesPerSecond > 0
                    ? $"Speed: {FormatUtils.FormatSpeed(e.BytesPerSecond)}"
                    : string.Empty;

                etaLabel.Text = e.EstimatedTimeRemaining.HasValue
                    ? $"ETA: {FormatUtils.FormatEta(e.EstimatedTimeRemaining.Value)}"
                    : string.Empty;

                threadsLabel.Text = e.ThreadCount > 1
                    ? $"Threads: {e.ThreadCount}"
                    : string.Empty;
            });
        }

        launcher.DownloadProgress += OnProgress;

        progressWindow.Opened += async (_, _) =>
        {
            try
            {
                result = await launcher.DownloadTestingBuildAsync(server);
                if (!cancelled)
                {
                    progressWindow.Close();
                }
            }
            catch
            {
                progressWindow.Close();
            }
        };

        await progressWindow.ShowDialog(this);

        launcher.DownloadProgress -= OnProgress;

        return result && !cancelled;
    }

    private async Task<bool> DownloadStableVersionAsync(string version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_stableReleaseService.TryCreateReleaseManifestForVersion(version, out var release, out var errorMessage))
        {
            await ShowMessageAsync("Stable Download Unavailable", errorMessage ?? "Automatic stable installs are not available on this platform yet.");
            return false;
        }

        var configuredStablePath = _settings.Settings.ZandronumPath;
        if (string.IsNullOrWhiteSpace(configuredStablePath) || !File.Exists(configuredStablePath))
        {
            await ShowMessageAsync("Stable Path Missing", "Configure a stable Zandronum executable in Settings before installing another stable version.");
            return false;
        }

        var hasConfiguredVersion = _stableReleaseService.TryGetInstalledStableVersion(
            configuredStablePath,
            out var configuredVersion,
            out _);
        var installId = Guid.NewGuid().ToString("N");
        var promotesToCurrentInstall = !hasConfiguredVersion
            || _stableReleaseService.CompareStableVersions(release.Version, configuredVersion) > 0;
        var primaryInstallDirectory = _stableReleaseService.GetPrimaryInstallDirectory(configuredStablePath);
        var oldVersionsRootDirectory = _stableReleaseService.GetOldVersionsRootPath(configuredStablePath);
        var oldVersionsInsidePrimary = !string.IsNullOrWhiteSpace(primaryInstallDirectory)
            && !string.IsNullOrWhiteSpace(oldVersionsRootDirectory)
            && PathResolver.DirectoryPathsEqual(
                Path.GetDirectoryName(oldVersionsRootDirectory),
                primaryInstallDirectory);
        var installDirectory = promotesToCurrentInstall
            ? primaryInstallDirectory
            : _stableReleaseService.GetOldVersionInstallPath(configuredStablePath, release.Version);
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            await ShowMessageAsync("Stable Install Folder Unavailable", "ZScape could not determine where to store the requested stable version.");
            return false;
        }

        if (promotesToCurrentInstall && string.IsNullOrWhiteSpace(primaryInstallDirectory))
        {
            await ShowMessageAsync("Stable Install Folder Unavailable", "ZScape could not determine the configured stable install folder.");
            return false;
        }

        if (File.Exists(installDirectory))
        {
            await ShowMessageAsync("Stable Install Folder Unavailable", $"The install destination is a file and cannot be used as a folder:\n{installDirectory}");
            return false;
        }

        var oldConfiguredVersionDirectory = promotesToCurrentInstall
            ? hasConfiguredVersion
                ? _stableReleaseService.GetOldVersionInstallPath(configuredStablePath, configuredVersion)
                : _stableReleaseService.GetUnidentifiedOldVersionInstallPath(configuredStablePath, installId)
            : null;
        if (promotesToCurrentInstall && string.IsNullOrWhiteSpace(oldConfiguredVersionDirectory))
        {
            await ShowMessageAsync("Old Version Folder Unavailable", "ZScape could not determine where to move the current stable version.");
            return false;
        }

        if (promotesToCurrentInstall
            && PathResolver.DirectoryPathsEqual(primaryInstallDirectory!, oldConfiguredVersionDirectory!))
        {
            await ShowMessageAsync("Old Version Folder Unavailable", "The configured install folder cannot be moved inside itself. Choose a dedicated Zandronum install folder in Settings.");
            return false;
        }

        var existingOldVersionExecutable = promotesToCurrentInstall && Directory.Exists(oldConfiguredVersionDirectory)
            ? PathResolver.FindZandronumExecutable(oldConfiguredVersionDirectory, executableName: release.ExecutableName)
            : null;
        var replacementDirectory = promotesToCurrentInstall
            ? (existingOldVersionExecutable == null ? oldConfiguredVersionDirectory : null)
            : installDirectory;
        if (!string.IsNullOrWhiteSpace(replacementDirectory) && File.Exists(replacementDirectory))
        {
            await ShowMessageAsync("Stable Install Folder Unavailable", $"The install destination is a file and cannot be used as a folder:\n{replacementDirectory}");
            return false;
        }

        if (!promotesToCurrentInstall
            && Directory.Exists(installDirectory)
            && Directory.EnumerateFileSystemEntries(installDirectory).Any())
        {
            var confirmed = await ShowConfirmDialogAsync(
                "Overwrite Existing Folder",
                $"{installDirectory}\n\nalready exists and is not empty. Replace it with a fresh Zandronum {release.Version} install?");

            if (!confirmed)
            {
                return false;
            }
        }

        if (promotesToCurrentInstall
            && !string.IsNullOrWhiteSpace(replacementDirectory)
            && Directory.Exists(replacementDirectory)
            && Directory.EnumerateFileSystemEntries(replacementDirectory).Any())
        {
            var confirmed = await ShowConfirmDialogAsync(
                "Replace Incomplete Old Version Folder",
                $"{replacementDirectory}\n\nexists but does not contain a usable Zandronum {configuredVersion} install. Replace it with the current install? The current version will be moved there after the new version is ready.");

            if (!confirmed)
            {
                return false;
            }
        }

        var installParentDirectory = Path.GetDirectoryName(installDirectory);
        if (string.IsNullOrWhiteSpace(installParentDirectory))
        {
            await ShowMessageAsync("Stable Install Folder Unavailable", "ZScape could not determine the parent folder for the stable version.");
            return false;
        }

        var stagingDirectory = Path.Combine(
            installParentDirectory,
            installDirectory.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? $".zscape-installing-{installId}.app"
                : $".zscape-installing-{installId}");
        var installResult = await ShowStableInstallProgressAsync(
            release,
            null,
            stagingDirectory,
            cancellationToken);
        if (installResult == null)
        {
            TryDeleteDirectory(stagingDirectory);
            return false;
        }

        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(_settings.Settings.ZandronumPath, configuredStablePath, pathComparison))
        {
            TryDeleteDirectory(stagingDirectory);
            await ShowMessageAsync(
                "Stable Path Changed",
                "The configured stable install changed while ZScape was downloading. The new version was discarded; join again to install it into the updated location.");
            return false;
        }

        ZandronumConfigSyncService.Instance.CopyIniFilesFromExecutable(
            configuredStablePath,
            installResult.ExecutablePath,
            overwriteExisting: true);
        if (existingOldVersionExecutable != null)
        {
            ZandronumConfigSyncService.Instance.CopyIniFilesFromExecutable(
                configuredStablePath,
                existingOldVersionExecutable,
                overwriteExisting: true);
        }

        var targetBackupDirectory = Path.Combine(installParentDirectory, $".zscape-target-backup-{installId}");
        var currentInstallBackupDirectory = Path.Combine(installParentDirectory, $".zscape-current-backup-{installId}");
        var oldVersionBackupDirectory = string.IsNullOrWhiteSpace(oldConfiguredVersionDirectory)
            ? null
            : Path.Combine(
                installParentDirectory,
                $".zscape-old-backup-{installId}");
        var movedTargetToBackup = false;
        var movedCurrentInstallToBackup = false;
        var movedCurrentInstallToOldVersions = false;
        var movedOldVersionsToNewInstall = false;
        var movedIncompleteOldVersionToBackup = false;
        var installedStagingDirectory = false;

        try
        {
            if (promotesToCurrentInstall && oldVersionsInsidePrimary)
            {
                Directory.Move(primaryInstallDirectory!, currentInstallBackupDirectory);
                movedCurrentInstallToBackup = true;

                Directory.Move(stagingDirectory, installDirectory);
                installedStagingDirectory = true;

                var previousOldVersionsDirectory = Path.Combine(
                    currentInstallBackupDirectory,
                    ZandronumStableReleaseService.OldVersionsFolderName);
                var newOldVersionsDirectory = Path.Combine(
                    installDirectory,
                    ZandronumStableReleaseService.OldVersionsFolderName);
                if (Directory.Exists(newOldVersionsDirectory))
                {
                    throw new IOException(
                        $"The new stable archive unexpectedly contains a {ZandronumStableReleaseService.OldVersionsFolderName} folder.");
                }

                if (Directory.Exists(previousOldVersionsDirectory))
                {
                    Directory.Move(previousOldVersionsDirectory, newOldVersionsDirectory);
                    movedOldVersionsToNewInstall = true;
                }
                else
                {
                    Directory.CreateDirectory(newOldVersionsDirectory);
                }

                if (Directory.Exists(oldConfiguredVersionDirectory)
                    && existingOldVersionExecutable == null)
                {
                    Directory.Move(oldConfiguredVersionDirectory, oldVersionBackupDirectory!);
                    movedIncompleteOldVersionToBackup = true;
                }

                if (existingOldVersionExecutable == null)
                {
                    Directory.Move(currentInstallBackupDirectory, oldConfiguredVersionDirectory!);
                    movedCurrentInstallToOldVersions = true;
                }
            }
            else if (promotesToCurrentInstall)
            {
                var oldVersionsParent = Path.GetDirectoryName(oldConfiguredVersionDirectory!);
                if (string.IsNullOrWhiteSpace(oldVersionsParent))
                    throw new InvalidOperationException($"The {ZandronumStableReleaseService.OldVersionsFolderName} destination has no parent folder.");
                Directory.CreateDirectory(oldVersionsParent);

                if (Directory.Exists(oldConfiguredVersionDirectory)
                    && existingOldVersionExecutable == null)
                {
                    Directory.Move(oldConfiguredVersionDirectory, oldVersionBackupDirectory!);
                    movedIncompleteOldVersionToBackup = true;
                }

                if (existingOldVersionExecutable != null)
                {
                    Directory.Move(primaryInstallDirectory!, currentInstallBackupDirectory);
                    movedCurrentInstallToBackup = true;
                }
                else
                {
                    Directory.Move(primaryInstallDirectory!, oldConfiguredVersionDirectory!);
                    movedCurrentInstallToOldVersions = true;
                }
            }
            else if (Directory.Exists(installDirectory))
            {
                Directory.Move(installDirectory, targetBackupDirectory);
                movedTargetToBackup = true;
            }

            if (!installedStagingDirectory)
            {
                Directory.Move(stagingDirectory, installDirectory);
                installedStagingDirectory = true;
            }

            var relativeExecutablePath = Path.GetRelativePath(stagingDirectory, installResult.ExecutablePath);
            var finalExecutablePath = Path.Combine(installDirectory, relativeExecutablePath);
            if (!File.Exists(finalExecutablePath))
                throw new FileNotFoundException("The stable executable was not found after moving the install.", finalExecutablePath);

            if (promotesToCurrentInstall)
            {
                var previousInstallDataDirectory = movedCurrentInstallToOldVersions
                    ? oldConfiguredVersionDirectory!
                    : currentInstallBackupDirectory;
                _settings.Settings.ZandronumPath = finalExecutablePath;
                _settings.Save();
                PreserveUserDataFromPreviousInstall(
                    primaryInstallDirectory!,
                    previousInstallDataDirectory,
                    installDirectory,
                    _settings.Settings);
                _screenshotMonitor.StartMonitoring();
            }

            if (movedTargetToBackup)
                TryDeleteDirectory(targetBackupDirectory);
            if (movedCurrentInstallToBackup)
                TryDeleteDirectory(currentInstallBackupDirectory);
            if (movedIncompleteOldVersionToBackup)
                TryDeleteDirectory(oldVersionBackupDirectory!);

            _logger.Info(promotesToCurrentInstall
                ? hasConfiguredVersion
                    ? $"Installed Zandronum {release.Version} as the current stable version at {finalExecutablePath}; preserved {configuredVersion} in {ZandronumStableReleaseService.OldVersionsFolderName}."
                    : $"Installed Zandronum {release.Version} as the current stable version at {finalExecutablePath}; preserved the unrecognized previous install in {ZandronumStableReleaseService.OldVersionsFolderName}."
                : $"Installed older Zandronum {release.Version} to {ZandronumStableReleaseService.OldVersionsFolderName} at {finalExecutablePath}.");
        }
        catch (Exception ex)
        {
            if (promotesToCurrentInstall && oldVersionsInsidePrimary)
            {
                if (movedCurrentInstallToOldVersions)
                {
                    TryRestoreDirectory(
                        oldConfiguredVersionDirectory!,
                        currentInstallBackupDirectory,
                        "the previous current stable install");
                }

                if (movedOldVersionsToNewInstall)
                {
                    TryRestoreDirectory(
                        Path.Combine(installDirectory, ZandronumStableReleaseService.OldVersionsFolderName),
                        Path.Combine(currentInstallBackupDirectory, ZandronumStableReleaseService.OldVersionsFolderName),
                        $"the previous {ZandronumStableReleaseService.OldVersionsFolderName} folder");
                }

                if (installedStagingDirectory)
                    TryRestoreDirectory(installDirectory, stagingDirectory, "the new stable install");
                if (movedCurrentInstallToBackup)
                    TryRestoreDirectory(currentInstallBackupDirectory, primaryInstallDirectory!, "the previous current stable install");
                if (movedIncompleteOldVersionToBackup)
                    TryRestoreDirectory(oldVersionBackupDirectory!, oldConfiguredVersionDirectory!, $"the previous {ZandronumStableReleaseService.OldVersionsFolderName} folder");
            }
            else
            {
                if (installedStagingDirectory)
                    TryRestoreDirectory(installDirectory, stagingDirectory, "the new stable install");
                if (movedCurrentInstallToOldVersions)
                    TryRestoreDirectory(oldConfiguredVersionDirectory!, primaryInstallDirectory!, "the previous current stable install");
                if (movedCurrentInstallToBackup)
                    TryRestoreDirectory(currentInstallBackupDirectory, primaryInstallDirectory!, "the previous current stable install");
                if (movedTargetToBackup)
                    TryRestoreDirectory(targetBackupDirectory, installDirectory, $"the previous {ZandronumStableReleaseService.OldVersionsFolderName} install");
                if (movedIncompleteOldVersionToBackup)
                    TryRestoreDirectory(oldVersionBackupDirectory!, oldConfiguredVersionDirectory!, $"the previous {ZandronumStableReleaseService.OldVersionsFolderName} folder");
            }

            TryDeleteDirectory(stagingDirectory);
            await ShowMessageAsync("Stable Install Failed", ex.Message);
            return false;
        }

        if (promotesToCurrentInstall)
        {
            await Task.Run(
                () => LoadWadSettings(_settings.Settings, cancellationToken),
                cancellationToken);
        }

        return true;
    }

    private void PreserveUserDataFromPreviousInstall(
        string previousPrimaryDirectory,
        string previousInstallDataDirectory,
        string newPrimaryDirectory,
        AppSettings settings)
    {
        var relativeDirectories = new HashSet<string>(PathResolver.DirectoryPathComparer);

        void AddPathInsidePrimary(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                var normalizedRoot = PathResolver.NormalizeDirectoryPath(previousPrimaryDirectory);
                var normalizedPath = PathResolver.NormalizeDirectoryPath(path);
                var relativePath = Path.GetRelativePath(normalizedRoot, normalizedPath);
                if (relativePath == "."
                    || (!Path.IsPathRooted(relativePath)
                        && relativePath != ".."
                        && !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal)))
                {
                    relativeDirectories.Add(relativePath);
                }
            }
            catch (Exception ex)
            {
                _logger.Warning($"Could not preserve configured data folder '{path}': {ex.Message}");
            }
        }

        AddPathInsidePrimary(Path.Combine(previousPrimaryDirectory, PathResolver.TestingVersionsFolderName));
        AddPathInsidePrimary(Path.Combine(previousPrimaryDirectory, PathResolver.LegacyTestingVersionsFolderName));
        AddPathInsidePrimary(Path.Combine(previousPrimaryDirectory, PathResolver.ScreenshotsFolderName));
        AddPathInsidePrimary(settings.ZandronumTestingPath);
        AddPathInsidePrimary(settings.ScreenshotConsolidationPath);
        AddPathInsidePrimary(settings.WadDownloadPath);
        foreach (var searchPath in settings.WadSearchPaths)
            AddPathInsidePrimary(searchPath);

        foreach (var relativeDirectory in relativeDirectories)
        {
            var sourceDirectory = relativeDirectory == "."
                ? previousInstallDataDirectory
                : Path.Combine(previousInstallDataDirectory, relativeDirectory);
            if (!Directory.Exists(sourceDirectory))
                continue;

            var targetDirectory = relativeDirectory == "."
                ? newPrimaryDirectory
                : Path.Combine(newPrimaryDirectory, relativeDirectory);

            if (relativeDirectory == ".")
            {
                CopyRootWadFiles(sourceDirectory, targetDirectory);
            }
            else
            {
                MergeUserDirectory(sourceDirectory, targetDirectory);
            }
        }
    }

    private void CopyRootWadFiles(string sourceDirectory, string targetDirectory)
    {
        try
        {
            Directory.CreateDirectory(targetDirectory);
            foreach (var sourceFile in Directory.GetFiles(sourceDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                if (!WadExtensions.IsSupportedExtension(Path.GetExtension(sourceFile)))
                    continue;

                var targetFile = Path.Combine(targetDirectory, Path.GetFileName(sourceFile));
                if (!File.Exists(targetFile))
                    File.Move(sourceFile, targetFile);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"Could not preserve WAD files from the previous stable folder: {ex.Message}");
        }
    }

    private void MergeUserDirectory(string sourceDirectory, string targetDirectory)
    {
        if (!Directory.Exists(sourceDirectory))
            return;

        try
        {
            if (!Directory.Exists(targetDirectory))
            {
                var targetParent = Path.GetDirectoryName(targetDirectory);
                if (!string.IsNullOrWhiteSpace(targetParent))
                    Directory.CreateDirectory(targetParent);
                Directory.Move(sourceDirectory, targetDirectory);
                return;
            }

            foreach (var sourceFile in Directory.GetFiles(sourceDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                var targetFile = Path.Combine(targetDirectory, Path.GetFileName(sourceFile));
                if (!File.Exists(targetFile))
                    File.Move(sourceFile, targetFile);
            }

            foreach (var sourceSubdirectory in Directory.GetDirectories(sourceDirectory, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = false,
                         IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.ReparsePoint
                     }))
            {
                MergeUserDirectory(
                    sourceSubdirectory,
                    Path.Combine(targetDirectory, Path.GetFileName(sourceSubdirectory)));
            }

            if (!Directory.EnumerateFileSystemEntries(sourceDirectory).Any())
                Directory.Delete(sourceDirectory);
        }
        catch (Exception ex)
        {
            _logger.Warning($"Could not preserve user data folder '{sourceDirectory}': {ex.Message}");
        }
    }

    private void TryRestoreDirectory(string sourceDirectory, string targetDirectory, string description)
    {
        if (!Directory.Exists(sourceDirectory) || Directory.Exists(targetDirectory))
            return;

        try
        {
            Directory.Move(sourceDirectory, targetDirectory);
        }
        catch (Exception ex)
        {
            _logger.Error($"Could not restore {description}: {ex.Message}");
        }
    }

    private void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"Could not remove temporary install folder '{directory}': {ex.Message}");
        }
    }

    private async Task<ZandronumStableReleaseService.InstallResult?> ShowStableInstallProgressAsync(
        ZandronumStableReleaseService.ReleaseManifest release,
        string? archivePath,
        string installDirectory,
        CancellationToken cancellationToken)
    {
        var progressWindow = new Window
        {
            Title = $"Installing Zandronum {release.Version}",
            Width = 480,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false
        };

        var statusLabel = new TextBlock
        {
            Text = "Preparing extraction...",
            Margin = new Thickness(20, 20, 20, 4),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        };
        var progressDetailLabel = new TextBlock
        {
            Text = string.Empty,
            Margin = new Thickness(20, 0, 20, 2),
            Foreground = Brushes.LightGray
        };
        var speedLabel = new TextBlock
        {
            Text = string.Empty,
            Margin = new Thickness(20, 0, 20, 2),
            Foreground = Brushes.LightGray
        };
        var etaLabel = new TextBlock
        {
            Text = string.Empty,
            Margin = new Thickness(20, 0, 20, 6),
            Foreground = Brushes.LightGray
        };
        var progressBar = new ProgressBar
        {
            Margin = new Thickness(20, 4, 20, 5),
            Height = 20,
            Minimum = 0,
            Maximum = 100
        };
        var cancelButton = new Button
        {
            Content = "Cancel",
            Width = 100,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0)
        };

        progressWindow.Content = new StackPanel
        {
            Children = { statusLabel, progressDetailLabel, speedLabel, etaLabel, progressBar, cancelButton }
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var cancelled = false;
        var operationCompleted = false;
        Exception? failure = null;
        ZandronumStableReleaseService.InstallResult? result = null;
        var operationFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        cancelButton.Click += (_, _) =>
        {
            cancelled = true;
            cancelButton.IsEnabled = false;
            statusLabel.Text = "Cancelling...";
            cts.Cancel();
        };

        var progress = new Progress<ZandronumStableReleaseService.InstallProgress>(update =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                statusLabel.Text = update.Status;
                progressBar.Value = update.ProgressPercent;

                progressDetailLabel.Text = update.TotalBytes > 0
                    ? $"Transferred: {FormatUtils.FormatBytes(update.DownloadedBytes)} / {FormatUtils.FormatBytes(update.TotalBytes)}"
                    : update.DownloadedBytes > 0
                        ? $"Transferred: {FormatUtils.FormatBytes(update.DownloadedBytes)}"
                        : string.Empty;

                speedLabel.Text = update.BytesPerSecond > 0
                    ? $"Speed: {FormatUtils.FormatSpeed(update.BytesPerSecond)}"
                    : string.Empty;

                etaLabel.Text = update.EstimatedTimeRemaining.HasValue
                    ? $"ETA: {FormatUtils.FormatEta(update.EstimatedTimeRemaining.Value)}"
                    : string.Empty;
            });
        });

        progressWindow.Closing += (_, _) =>
        {
            if (!operationCompleted)
            {
                cancelled = true;
                cts.Cancel();
            }
        };

        progressWindow.Opened += async (_, _) =>
        {
            try
            {
                result = archivePath == null
                    ? await _stableReleaseService.DownloadAndInstallAsync(release, installDirectory, progress, cts.Token)
                    : await _stableReleaseService.InstallFromArchiveAsync(release, archivePath, installDirectory, progress, cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                operationCompleted = true;
                if (progressWindow.IsVisible)
                {
                    progressWindow.Close();
                }

                operationFinished.TrySetResult(true);
            }
        };

        progressWindow.Show(this);
        await operationFinished.Task;

        if (failure != null)
        {
            await ShowMessageAsync("Install Failed", failure.Message);
            return null;
        }

        return cancelled ? null : result;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var messageLineCount = message.Split('\n').Length;
        var isLargeMessage = messageLineCount > 4 || message.Length > 160;

        var contentGrid = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("*,Auto")
        };

        var messageBlock = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.WrapWithOverflow
        };

        var messageScrollViewer = new ScrollViewer
        {
            Content = messageBlock,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = isLargeMessage ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
        Grid.SetRow(messageScrollViewer, 0);
        contentGrid.Children.Add(messageScrollViewer);

        var dialog = new Window
        {
            Title = title,
            Width = isLargeMessage ? 620 : 400,
            Height = isLargeMessage ? Math.Min(520, 170 + (messageLineCount * 22)) : 170,
            MinWidth = 400,
            MinHeight = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = isLargeMessage,
            Content = contentGrid
        };

        var button = new Button
        {
            Content = "OK",
            Width = 80,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Margin = new Thickness(0, 15, 0, 0)
        };
        button.Click += (_, _) => dialog.Close();

        var buttonPanel = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Margin = new Thickness(0, 15, 0, 0),
            Children = { button }
        };
        Grid.SetRow(buttonPanel, 1);
        contentGrid.Children.Add(buttonPanel);

        await dialog.ShowDialog(this);
    }

    private async Task<string?> PromptForPasswordAsync(string title, string message)
    {
        var passwordBox = new TextBox { PasswordChar = '\u2022', Width = 300 };
        string? result = null;

        var okButton = new Button { Content = "OK", Width = 80, IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", Width = 80, IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            Width = 380,
            Height = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    passwordBox,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 10,
                        Children =
                        {
                            okButton,
                            cancelButton
                        }
                    }
                }
            }
        };

        void AcceptPassword()
        {
            result = passwordBox.Text;
            dialog.Close();
        }

        void CancelPrompt()
        {
            result = null;
            dialog.Close();
        }

        okButton.Click += (_, _) => AcceptPassword();
        cancelButton.Click += (_, _) => CancelPrompt();
        dialog.Opened += (_, _) => passwordBox.Focus();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                AcceptPassword();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CancelPrompt();
                e.Handled = true;
            }
        };

        await dialog.ShowDialog(this);
        return result;
    }

    private async Task<bool> ShowConfirmDialogAsync(string title, string message)
    {
        var result = false;
        var messageLineCount = message.Split('\n').Length;
        var isLargeMessage = messageLineCount > 4 || message.Length > 160;

        var contentGrid = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("*,Auto")
        };

        var messageBlock = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.WrapWithOverflow
        };

        var messageScrollViewer = new ScrollViewer
        {
            Content = messageBlock,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = isLargeMessage ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
        Grid.SetRow(messageScrollViewer, 0);
        contentGrid.Children.Add(messageScrollViewer);

        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Thickness(0, 15, 0, 0),
            Children =
            {
                new Button { Content = "Yes", Width = 80 },
                new Button { Content = "No", Width = 80 }
            }
        };
        Grid.SetRow(buttons, 1);
        contentGrid.Children.Add(buttons);

        var dialog = new Window
        {
            Title = title,
            Width = isLargeMessage ? 620 : 400,
            Height = isLargeMessage ? Math.Min(520, 170 + (messageLineCount * 22)) : 170,
            MinWidth = 400,
            MinHeight = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = isLargeMessage,
            Content = contentGrid
        };

        if (buttons.Children[0] is Button yesBtn) yesBtn.Click += (_, _) => { result = true; dialog.Close(); };
        if (buttons.Children[1] is Button noBtn) noBtn.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(this);
        return result;
    }

    private HashSet<string> GetSkippedOptionalPwadNames()
    {
        return _settings.Settings.SkippedOptionalPwads
            .Select(name => Path.GetFileName(name) ?? string.Empty)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private void RememberSkippedOptionalPwads(OptionalWadSelectionDialog dialog)
    {
        var skippedNames = GetSkippedOptionalPwadNames();
        var skippedFromDialog = dialog.SkippedOptionalWadNames.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var wadName in dialog.OptionalWadNames)
        {
            if (skippedFromDialog.Contains(wadName))
            {
                skippedNames.Add(wadName);
            }
            else
            {
                skippedNames.Remove(wadName);
            }
        }

        _settings.Settings.SkippedOptionalPwads = skippedNames
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _settings.Save();
    }

    #endregion

    #region Event Handlers - Browser Service

    private void BrowserService_RefreshStarted(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // A refresh replaces the list data.  Do not let the panels retain
            // information from the now-invalid previous selection while it is
            // in progress or after the refreshed list arrives.
            ClearServerSelectionAndDetails();
            Servers.Clear();
            if (StopButton != null) StopButton.IsEnabled = true;
            if (StopMenuItem != null) StopMenuItem.IsEnabled = true;
            if (ProgressBar != null)
            {
                ProgressBar.IsVisible = true;
                ProgressBar.Value = 0;
            }
            if (StatusLabel != null) StatusLabel.Text = "Refreshing...";
            UpdateStatusBar();
        });
    }

    private void BrowserService_RefreshProgress(object? sender, int progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ProgressBar != null) ProgressBar.Value = Math.Min(progress, 100);
            if (StatusLabel != null) StatusLabel.Text = $"Querying servers... {progress}%";
        });
    }

    private void BrowserService_RefreshCompleted(object? sender, RefreshCompletedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Flush any remaining log entries
            ProcessPendingLogEntries();

            if (StopButton != null) StopButton.IsEnabled = false;
            if (StopMenuItem != null) StopMenuItem.IsEnabled = false;
            if (ProgressBar != null) ProgressBar.IsVisible = false;

            if (e.Success)
            {
                _lastRefreshTime = DateTime.Now;
                if (StatusLabel != null) StatusLabel.Text = RefreshSummary(_lastRefreshTime.Value, _settings.Settings.TimeFormat);
                UpdateAutoRefreshStatus();
                UpdateServerList();
            }
            else
            {
                if (StatusLabel != null) StatusLabel.Text = $"Error: {e.Error}";
            }
        });
    }

    private void BrowserService_ServerUpdated(object? sender, ServerInfo server)
    {
        _pendingServerUpdates.Add(ServerRuleUtility.GetServerAddress(server));
    }

    private void BrowserService_ServerListChanged(object? sender, EventArgs e)
    {
        // Endpoint discovery and pending-entry cleanup are batched through the
        // same UI timer as individual query results. This makes the address
        // placeholders visible as soon as the master list is available without
        // forcing hundreds of immediate layout passes.
        _pendingServerUpdates.MembershipChanged();
    }

    private void ServerListUpdateTimer_Tick(object? sender, EventArgs e)
    {
        // Detail-list menus defer only their own snapshots in the shared control.
        if (IsServerBrowserContextMenuOpen())
            return;

        var batch = _pendingServerUpdates.Take();
        if (!_serverListNeedsUpdate && !batch.MembershipChanged && batch.Addresses.Count == 0)
            return;

        var refreshDetails = _serverListNeedsUpdate;
        var fullUpdate = _serverListNeedsUpdate || batch.MembershipChanged;
        _serverListNeedsUpdate = false;

        UpdateServerList(fullUpdate ? null : batch.Addresses);
        if (_selectedServer != null && (refreshDetails ||
                batch.Addresses.Contains(ServerRuleUtility.GetServerAddress(_selectedServer))))
            RefreshSelectedServerDetails();
    }

    private bool IsServerBrowserContextMenuOpen() =>
        ServerListView.IsContextMenuOpen
        || (_bigUIShell?.ServerListView.IsContextMenuOpen ?? false);

    /// <summary>
    /// Refreshes the detail panels (Server Details, WADs, Players) for the currently selected server.
    /// </summary>
    private void RefreshSelectedServerDetails()
    {
        if (_selectedServer == null) return;

        // Re-fetch the server from the browser service to get updated info
        var updatedServer = _browserService.Servers.FirstOrDefault(s =>
            s.Address == _selectedServer.Address && s.Port == _selectedServer.Port);

        if (updatedServer != null)
        {
            _selectedServer = updatedServer;
            DisplayServerDetails(_selectedServer);
            DisplayWadList(_selectedServer);
            DisplayPlayerList(_selectedServer);
        }
    }

    private void Logger_LogAdded(object? sender, LogEntry entry)
    {
        // Just add to pending list - the _logFlushTimer will process on UI thread
        lock (_logLock)
        {
            _pendingLogEntries.Add(entry);
        }
    }

    private void ProcessPendingLogEntries()
    {
        const int maxLogEntries = 1000;
        List<LogEntry> entriesToProcess;

        lock (_logLock)
        {
            if (_pendingLogEntries.Count == 0)
                return;

            entriesToProcess = _pendingLogEntries.GetRange(
                Math.Max(0, _pendingLogEntries.Count - maxLogEntries),
                Math.Min(_pendingLogEntries.Count, maxLogEntries));
            _pendingLogEntries.Clear();
        }

        while (LogEntries.Count + entriesToProcess.Count > maxLogEntries)
            LogEntries.RemoveAt(0);

        // Pre-create brushes once for efficiency
        var errorBrush = new SolidColorBrush(Color.FromRgb(255, 99, 71));
        var warningBrush = new SolidColorBrush(Color.FromRgb(255, 215, 0));
        var successBrush = new SolidColorBrush(Color.FromRgb(50, 205, 50));
        var verboseBrush = new SolidColorBrush(Color.FromRgb(169, 169, 169));

        foreach (var entry in entriesToProcess)
        {

            var level = entry.Level.ToString().ToUpperInvariant();
            var text = $"[{level}] {entry.Message}";

            IBrush color = entry.Level switch
            {
                LogLevel.Error => errorBrush,
                LogLevel.Warning => warningBrush,
                LogLevel.Success => successBrush,
                LogLevel.Verbose => verboseBrush,
                _ => Brushes.White
            };

            LogEntries.Add(new LogEntryViewModel(entry.Timestamp, text, color, _settings.Settings.TimeFormat));
        }

    }

    #endregion

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        CancelWadListLookup();
        SaveSettings();
        _serverListUpdateTimer.Stop();
        _logFlushTimer.Stop();
        _waybarTimer.Stop();
        _alertTimer.Stop();
        _autoRefreshTimer.Stop();
        _countdownTimer.Stop();
        _screenshotMonitor.Dispose();
        _notificationService.Dispose();
        _browserService.CancelRefresh();
        _browserService.Dispose();
        _controller.Dispose();
        base.OnClosing(e);
    }

    #region Auto-Detection and Setup

    private void AutoDetectPaths()
    {
        var settings = _settings.Settings;

        // Auto-detect Zandronum if not configured
        if (string.IsNullOrEmpty(settings.ZandronumPath))
        {
            var detectedPath = AutoDetectZandronumPath();
            if (!string.IsNullOrEmpty(detectedPath))
            {
                settings.ZandronumPath = detectedPath;
                _logger.Info($"Auto-detected Zandronum: {detectedPath}");
            }
        }

    }

    private static string? AutoDetectZandronumPath()
    {
        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var commonPaths = new[]
        {
            // Windows
            @"C:\Zandronum\zandronum.exe",
            @"C:\Games\Zandronum\zandronum.exe",
            @"C:\Program Files\Zandronum\zandronum.exe",
            @"C:\Program Files (x86)\Zandronum\zandronum.exe",
            Path.Combine(localAppData, "Zandronum", "zandronum.exe"),
            Path.Combine(AppContext.BaseDirectory, "zandronum.exe"),
            // Linux
            Path.Combine(homeDir, ".config", "zandronum", "zandronum"),
            "/usr/bin/zandronum",
            "/usr/local/bin/zandronum",
            "/usr/games/zandronum",
            // MacOS
            "/Applications/Zandronum/Zandronum.app/Contents/MacOS/zandronum"
        };

        foreach (var path in commonPaths)
        {
            try
            {
                var fullPath = Path.GetFullPath(path);
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
            catch { }
        }

        return null;
    }

    private async Task<UpdateServerState?> ShowFirstTimeSetupAsync()
    {
        var dialog = new FirstTimeSetupDialog();
        var result = await dialog.ShowDialog<bool?>(this);

        // User cancelled - exit the application
        if (result != true)
        {
            Environment.Exit(0);
        }

        return dialog.PrefetchedServerState;
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            UpdateService.Instance.CleanupOldUpdates();

            var savedState = UpdateService.Instance.LoadServerState();
            if (savedState != null)
            {
                _logger.Info($"Detected post-update restart, resuming server query...");
                await _browserService.ResumeFromStateAsync(savedState);
            }

            await UpdateService.Instance.PerformAutoUpdateCheckAsync();
        }
        catch (Exception ex)
        {
            _logger.Warning($"Update check failed: {ex.Message}");
        }
    }

    #endregion

    #region Alert System

    private async void AlertTimer_Tick(object? sender, EventArgs e)
    {
        // Only check when window is not focused (background monitoring)
        if (IsActive)
            return;

        var settings = _settings.Settings;
        if (!settings.EnableFavoriteServerAlerts && !settings.EnableManualServerAlerts)
            return;

        await CheckServersForAlertsAsync();
    }

    private void UpdateAlertTimerSettings()
    {
        var settings = _settings.Settings;
        _alertTimer.Stop();
        _alertTimer.Interval = TimeSpan.FromSeconds(settings.AlertCheckIntervalSeconds > 0
            ? settings.AlertCheckIntervalSeconds
            : 60);

        if (settings.EnableFavoriteServerAlerts || settings.EnableManualServerAlerts)
        {
            _alertTimer.Start();
        }
    }

    private async Task CheckServersForAlertsAsync()
    {
        var settings = _settings.Settings;
        var minPlayers = settings.AlertMinPlayers;
        var alertsToShow = new List<(ServerInfo Server, ServerAlertType Type)>();

        foreach (var server in _browserService.Servers.Where(s => s.IsOnline && s.IsQueried))
        {
            var address = ServerRuleUtility.GetServerAddress(server);
            var hasMinPlayers = server.CurrentPlayers >= minPlayers;

            var favoriteMatch = GetFavoriteMatch(server);
            var isFavorite = favoriteMatch.IsFavorite;
            var isManual = settings.ManualServers.Any(m => m.FullAddress == address);

            if (!isFavorite && !isManual)
                continue;

            if (!_serverAlertStates.TryGetValue(address, out var state))
            {
                state = new ServerAlertState();
                _serverAlertStates[address] = state;
            }

            var shouldAlert = false;
            var alertType = ServerAlertType.Favorite;

            if (isFavorite && settings.EnableFavoriteServerAlerts && hasMinPlayers)
            {
                if (!state.WasOnlineWithPlayers)
                {
                    shouldAlert = true;
                    alertType = ServerAlertType.Favorite;
                }
            }

            if (!shouldAlert && isManual && settings.EnableManualServerAlerts && hasMinPlayers)
            {
                if (!state.WasOnlineWithPlayers)
                {
                    shouldAlert = true;
                    alertType = ServerAlertType.Manual;
                }
            }

            state.WasOnlineWithPlayers = hasMinPlayers;

            if (shouldAlert)
            {
                alertsToShow.Add((server, alertType));
            }
        }

        if (alertsToShow.Count > 0)
        {
            if (alertsToShow.Count == 1)
            {
                _notificationService.ShowServerAlert(alertsToShow[0].Server, alertsToShow[0].Type);
            }
            else
            {
                _notificationService.ShowMultipleServersAlert(alertsToShow);
            }
        }
    }

    private void NotificationService_AlertClicked(object? sender, ServerAlertEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (e.IsTestAlert)
            {
                _logger.Info($"Notification test action received: {e.Action} ({e.Server?.Name ?? e.ServerAddress ?? "no server"})");
            }

            FocusMainWindow();

            if (e.Action == ServerAlertAction.FocusWindow)
            {
                return;
            }

            if (!TrySelectServerFromAlert(e, out var server))
            {
                return;
            }

            if (e.Action == ServerAlertAction.Connect && !e.IsTestAlert)
            {
                _ = LaunchServerAsync(server);
            }
        });
    }

    private void FocusMainWindow()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private bool TrySelectServerFromAlert(ServerAlertEventArgs alertArgs, out ServerInfo server)
    {
        server = alertArgs.Server ?? _browserService.Servers.FirstOrDefault(currentServer =>
            ServerRuleUtility.GetServerAddress(currentServer) == alertArgs.ServerAddress)!;

        if (server == null)
        {
            return false;
        }

        var address = ServerRuleUtility.GetServerAddress(server);
        var vm = Servers.FirstOrDefault(item => item.AddressDisplay == address);
        if (vm != null)
        {
            ServerListView.SelectItem(vm);
        }

        return true;
    }

    #endregion

    #region Update System

    private void UpdateService_UpdateAvailable(object? sender, UpdateAvailableEventArgs e)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var settings = _settings.Settings;
            if (settings.UpdateBehavior == UpdateBehavior.CheckOnly)
            {
                var openPage = await ShowConfirmDialogAsync(
                    "Update Available",
                    $"A new version (v{e.NewVersion}) is available.\n\nCurrent version: v{e.CurrentVersion}\n\nWould you like to view the release page?");

                if (openPage)
                {
                    UpdateService.Instance.OpenReleasePage();
                }
            }
        });
    }

    private void UpdateService_UpdateReady(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ShowUpdateNotification();
        });
    }

    private void UpdateService_InstallRequested(object? sender, UpdateInstallEventArgs e)
    {
        Dispatcher.UIThread.Post(() => _ = InstallReadyUpdateAsync());
    }

    private async Task InstallReadyUpdateAsync()
    {
        if (_isInstallingUpdate)
            return;

        _isInstallingUpdate = true;

        try
        {
            var updateService = UpdateService.Instance;
            var saveAction = updateService.SaveStateWithProgress;

            if (saveAction != null)
            {
                var progressDialog = new UpdateProgressDialog(saveAction);
                var saveSucceeded = await progressDialog.ShowDialog<bool>(this);
                if (!saveSucceeded)
                {
                    _logger.Warning("Update installation canceled before restart because server state was not saved.");
                    return;
                }
            }

            HideUpdateNotification();
            updateService.PerformInstallation();
        }
        catch (Exception ex)
        {
            _logger.Error($"Update installation failed: {ex.Message}");
        }
        finally
        {
            _isInstallingUpdate = false;
        }
    }

    private void ShowUpdateNotification()
    {
        if (_updateNotificationPanel != null) return;

        var installButton = new Button
        {
            Content = "Install & Restart",
            Margin = new Thickness(10, 0, 0, 0)
        };
        installButton.Click += async (_, _) =>
        {
            var confirm = await ShowConfirmDialogAsync("Install Update", "This will close ZScape and install the update. Continue?");
            if (confirm)
            {
                UpdateService.Instance.InstallUpdate();
            }
        };

        var laterButton = new Button
        {
            Content = "Later",
            Margin = new Thickness(10, 0, 0, 0)
        };
        laterButton.Click += (_, _) => HideUpdateNotification();

        var releaseNotesButton = new Button
        {
            Content = "Release Notes",
            Margin = new Thickness(10, 0, 0, 0)
        };
        releaseNotesButton.Click += (_, _) => UpdateService.Instance.OpenReleasePage();

        _updateNotificationPanel = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(40, 80, 120)),
            Padding = new Thickness(15, 8),
            Child = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Update available: v{UpdateService.Instance.LatestVersion}",
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        Foreground = Brushes.White
                    },
                    installButton,
                    releaseNotesButton,
                    laterButton
                }
            }
        };

        // Insert at top of main content
        if (Content is DockPanel dp && dp.Children.Count > 0)
        {
            DockPanel.SetDock(_updateNotificationPanel, Dock.Top);
            dp.Children.Insert(0, _updateNotificationPanel);
        }
    }

    private void HideUpdateNotification()
    {
        if (_updateNotificationPanel != null && Content is DockPanel dp)
        {
            dp.Children.Remove(_updateNotificationPanel);
            _updateNotificationPanel = null;
        }
    }

    #endregion
}

/// <summary>
/// Tracks the alert state for a server to avoid duplicate alerts.
/// </summary>
internal class ServerAlertState
{
    public bool WasOnlineWithPlayers { get; set; }
}

/// <summary>
/// View model for server list binding with row coloring.
/// </summary>
public class ServerViewModel : System.ComponentModel.INotifyPropertyChanged
{
    private ServerInfo _server;
    private readonly Func<int> _getRowHeight;
    private FavoriteMatchResult _favoriteMatch;
    private bool _isManual;
    private string _searchText;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public ServerViewModel(
        ServerInfo server,
        FavoriteMatchResult favoriteMatch,
        bool isManual = false,
        string searchText = "",
        Func<int>? getRowHeight = null)
    {
        _server = server;
        _favoriteMatch = favoriteMatch;
        _isManual = isManual;
        _searchText = searchText;
        _getRowHeight = getRowHeight ?? (() => SettingsService.Instance.Settings.ServerListRowHeight);
    }

    /// <summary>
    /// Update this view model in-place with new server data.
    /// </summary>
    public void UpdateFrom(
        ServerInfo server,
        FavoriteMatchResult favoriteMatch,
        bool isManual,
        string searchText = "")
    {
        _server = server;

        bool favoriteChanged = _favoriteMatch != favoriteMatch;
        bool manualChanged = _isManual != isManual;
        bool searchChanged = !string.Equals(
            _searchText,
            searchText,
            StringComparison.Ordinal);

        _favoriteMatch = favoriteMatch;
        _isManual = isManual;
        _searchText = searchText;

        // Notify all data-bound properties that may have changed
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Name)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PlayersDisplay)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Ping)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Map)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(GameModeDisplay)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IWAD)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(WadsDisplay)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Country)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(GameVersion)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BotCount)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SpectatorCount)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsPassworded)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CurrentPlayers)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(RowBackground)));

        if (favoriteChanged)
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsFavorite)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FavoriteIcon)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FavoriteColor)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsPinned)));
        }

        if (manualChanged)
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsManualServer)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsPinned)));
        }

        if (searchChanged)
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SearchText)));
    }

    public ServerInfo Server => _server;
    public string FavoriteIcon => _favoriteMatch.IsFavorite ? "\u2605" : "\u2606";
    public IBrush FavoriteColor => _favoriteMatch.Kind switch
    {
        FavoriteMatchKind.ExplicitAddress => Brushes.Gold,
        FavoriteMatchKind.NameRule => Brushes.LightSteelBlue,
        _ => Brushes.Gray
    };
    public bool ShowFavoritesColumn => SettingsService.Instance.Settings.ShowFavoritesColumn;
    public bool IsPassworded => _server.IsPassworded;
    public int RowHeight => _getRowHeight();

    public void NotifyFavoritesColumnChanged()
    {
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ShowFavoritesColumn)));
    }

    public void NotifyRowHeightChanged()
    {
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(RowHeight)));
    }
    public string Name => _server.IsRefreshPending
        ? "<Refreshing>"
        : DoomColorCodes.StripColorCodes(_server.Name);
    public string PlayersDisplay => _server.IsRefreshPending
        ? string.Empty
        : _server.GetPlayerColumnDisplay(
            SettingsService.Instance.Settings.PlayerColumnDetails);
    public string Ping => _server.IsRefreshPending || _server.Ping < 0
        ? string.Empty
        : _server.Ping.ToString();
    public string Map => _server.IsRefreshPending ? string.Empty : _server.Map;
    public string GameModeDisplay => _server.IsRefreshPending ? string.Empty : _server.GameMode.ShortName;
    public string IWAD => _server.IsRefreshPending ? string.Empty : _server.IWAD;
    public string WadsDisplay => _server.IsRefreshPending
        ? string.Empty
        : string.Join(", ", _server.PWADs.Select(wad => wad.Name));
    public string Country => _server.IsRefreshPending ? string.Empty : _server.Country;
    public string GameVersion => _server.IsRefreshPending ? string.Empty : _server.GameVersion;
    public string AddressDisplay => $"{_server.Address}:{_server.Port}";
    public int CurrentPlayers => _server.CurrentPlayers;
    public string BotCount => _server.IsRefreshPending ? string.Empty : _server.BotCount.ToString();
    public string SpectatorCount => _server.IsRefreshPending ? string.Empty : _server.SpectatorCount.ToString();
    public string SearchText => _searchText;
    public bool IsFavorite => _favoriteMatch.IsFavorite;
    public bool IsManualServer => _isManual;
    public bool IsPinned => _favoriteMatch.IsFavorite || _isManual;

    // Row coloring based on server state
    public IBrush RowBackground
    {
        get
        {
            if (_server.IsRefreshPending)
                return Brushes.Transparent;

            if (_server.IsFull)
                return ThemeService.GetBrush("RowFullBrush", "#3C2D2D");
            if (_server.IsEmpty)
                return ThemeService.GetBrush("RowEmptyBrush", "#2D2D32");
            if (_server.IsPassworded)
                return ThemeService.GetBrush("RowPasswordedBrush", "#3C3728");
            return Brushes.Transparent;
        }
    }
}

/// <summary>
/// View model for player list binding.
/// </summary>
public class PlayerViewModel
{
    public bool HasSamePresentation(PlayerViewModel other) =>
        Name == other.Name && Score == other.Score && Ping == other.Ping
        && Team == other.Team && Equals(TeamColor, other.TeamColor)
        && IsSpectator == other.IsSpectator && ShowTeamColumn == other.ShowTeamColumn
        && UseColorizedName == other.UseColorizedName
        && NameSegments.Select(s => (s.Text, s.ColorHex))
            .SequenceEqual(other.NameSegments.Select(s => (s.Text, s.ColorHex)));

    public string Name { get; set; } = "";
    public List<ColoredTextSegment> NameSegments { get; set; } = [];
    public string DisplayName =>
        string.Concat(NameSegments.Select(segment => segment.Text));
    public string Score { get; set; } = "";
    public string Ping { get; set; } = "";
    public string Team { get; set; } = "";
    public IBrush TeamColor { get; set; } = Brushes.White;
    public bool IsSpectator { get; set; }
    public bool ShowTeamColumn { get; set; } = true;
    public bool UseColorizedName { get; set; } = false;

    /// <summary>
    /// Gets the colored name segments as view models for binding.
    /// </summary>
    public List<ColoredSegmentViewModel> ColoredNameParts =>
        NameSegments.Select(ColoredSegmentViewModel.FromSegment).ToList();
}

/// <summary>
/// View model for colored text segment binding.
/// </summary>
public class ColoredSegmentViewModel
{
    public string Text { get; set; } = "";
    public IBrush Color { get; set; } = Brushes.White;

    public static ColoredSegmentViewModel FromSegment(ColoredTextSegment segment)
    {
        IBrush brush = Brushes.White;
        try
        {
            if (!string.IsNullOrEmpty(segment.ColorHex) && segment.ColorHex.StartsWith('#'))
            {
                brush = new SolidColorBrush(Avalonia.Media.Color.Parse(segment.ColorHex));
            }
        }
        catch
        {
            // Fall back to white
        }
        return new ColoredSegmentViewModel { Text = segment.Text, Color = brush };
    }
}

/// <summary>
/// View model for WAD list with status coloring.
/// </summary>
public class WadViewModel : INotifyPropertyChanged
{
    private string _name = "";
    private string? _localPath;
    private bool _hasCachedHash;
    private string _status = "";
    private string _displayText = "";
    private IBrush _statusColor = Brushes.White;
    private bool _isIwad;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get => _name; set => SetField(ref _name, value); }
    public string? LocalPath { get => _localPath; set => SetField(ref _localPath, value); }
    public bool HasCachedHash { get => _hasCachedHash; set => SetField(ref _hasCachedHash, value); }
    public string Status { get => _status; set => SetField(ref _status, value); }
    public string DisplayText { get => _displayText; set => SetField(ref _displayText, value); }
    public IBrush StatusColor { get => _statusColor; set => SetField(ref _statusColor, value); }
    public bool IsIwad { get => _isIwad; set => SetField(ref _isIwad, value); }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public void SetCheckStatus(bool isChecking, bool failed = false)
    {
        Status = failed ? "[CHECK FAILED]" : isChecking ? "[CHECKING]" : "[QUEUED]";
        DisplayText = $"{Status} {Name}";
        StatusColor = failed
            ? new SolidColorBrush(Color.FromRgb(255, 99, 71))
            : isChecking
                ? new SolidColorBrush(Color.FromRgb(245, 197, 66))
                : new SolidColorBrush(Color.FromRgb(160, 160, 160));
        LocalPath = null;
        HasCachedHash = false;
    }

    public void UpdateFrom(WadViewModel source)
    {
        Name = source.Name;
        LocalPath = source.LocalPath;
        HasCachedHash = source.HasCachedHash;
        Status = source.Status;
        DisplayText = source.DisplayText;
        StatusColor = source.StatusColor;
        IsIwad = source.IsIwad;
    }

    public static WadViewModel CreateChecking(string wadName, bool isIwad, bool isChecking)
    {
        var wad = new WadViewModel
        {
            Name = wadName,
            IsIwad = isIwad
        };
        wad.SetCheckStatus(isChecking);
        return wad;
    }

    public static WadViewModel Create(
        string wadName,
        bool isAvailable,
        bool isIwad,
        bool isForbiddenIwad = false,
        string? cachedHash = null,
        string? expectedHash = null,
        string? localPath = null)
    {
        string status;
        IBrush color;
        var hasHashMismatch = isAvailable
            && !string.IsNullOrWhiteSpace(cachedHash)
            && !string.IsNullOrWhiteSpace(expectedHash)
            && !string.Equals(cachedHash, expectedHash, StringComparison.OrdinalIgnoreCase);
        var hasCachedHashMatch = isAvailable
            && !string.IsNullOrWhiteSpace(cachedHash)
            && !string.IsNullOrWhiteSpace(expectedHash)
            && string.Equals(cachedHash, expectedHash, StringComparison.OrdinalIgnoreCase);

        if (hasHashMismatch)
        {
            status = "MISMATCH";
            color = Brushes.Tomato;
        }
        else if (hasCachedHashMatch)
        {
            status = "[CACHED]";
            color = new SolidColorBrush(Color.FromRgb(50, 205, 50)); // LimeGreen
        }
        else if (isAvailable)
        {
            status = "[FOUND]";
            color = new SolidColorBrush(Color.FromRgb(50, 205, 50)); // LimeGreen
        }
        else if (isForbiddenIwad)
        {
            status = "[IWAD]";
            color = new SolidColorBrush(Color.FromRgb(255, 255, 0)); // Yellow
        }
        else
        {
            status = "[MISSING]";
            color = new SolidColorBrush(Color.FromRgb(255, 99, 71)); // Tomato
        }

        return new WadViewModel
        {
            Name = wadName,
            LocalPath = localPath,
            HasCachedHash = !string.IsNullOrWhiteSpace(cachedHash),
            Status = status,
            DisplayText = $"{status} {wadName}",
            StatusColor = color,
            IsIwad = isIwad
        };
    }
}

/// <summary>
/// View model for log entries with colored text.
/// </summary>
public class LogEntryViewModel
{
    private readonly DateTime _timestamp;
    private readonly string _message;
    public string Text { get; private set; } = "";
    public IBrush Color { get; }

    public LogEntryViewModel(DateTime timestamp, string message, IBrush color, ClockFormat format)
    {
        _timestamp = timestamp;
        _message = message;
        Color = color;
        UpdateTimeFormat(format);
    }

    public void UpdateTimeFormat(ClockFormat format) =>
        Text = $"[{FormatUtils.FormatTime(_timestamp, format)}] {_message}";
}
