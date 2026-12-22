using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ZScape.Controls;
using ZScape.Models;
using ZScape.Services;
using ZScape.Utilities;
using ZScape.Views;

internal static class SettingsPreviewChecks
{
    private static void CheckLinuxPanelClocks()
    {
        using var config = new TestDirectory();
        void Write(string path, string contents)
        {
            var file = config.GetPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, contents);
        }
        ClockFormat Read(string desktop, string locale = "%T") => SystemClock.LinuxClock(desktop,
            (tool, _) => tool == "locale" ? locale : "'12h'",
            session => SystemClock.DesktopClock(session, config.Path, "custom-profile"));

        const string panel = "[General]\npanels=panel1\n[panel1]\nplugins=menu, worldclock2\n" +
            "[worldclock]\ntype=worldclock\ntimeAMPM=false\n[worldclock2]\ntype=worldclock\n";
        Write("lxqt/panel.conf", panel + "formatType=custom-timeonly\ntimeAMPM=true");
        RegressionAssert.That(Read("LXQt") == ClockFormat.TwelveHour, "LXQt follows only the active World Clock");
        Write("lxqt/panel.conf", panel + "formatType=custom\ncustomFormat=hh:mm 'AM'");
        RegressionAssert.That(Read("LXQt", "%r") == ClockFormat.TwentyFourHour, "Qt quoted AM text does not switch the hour cycle");
        Write("lxqt/panel.conf", panel + "useAdvancedManualFormat=true\ncustomFormat=h:mm AP");
        RegressionAssert.That(Read("LXQt") == ClockFormat.TwelveHour, "Qt manual AM/PM clocks override the locale");
        Write("lxqt/panel.conf", panel + "formatType=short-timeonly\ntimeAMPM=true");
        RegressionAssert.That(Read("LXQt") == ClockFormat.TwentyFourHour, "LXQt regional formats ignore stale overrides");

        Write("lxpanel/custom-profile/panels/panel", "Plugin {\n type=dclock\n Config {\n ClockFmt=%I:%M %p\n }\n}");
        RegressionAssert.That(Read("LXDE") == ClockFormat.TwelveHour, "LXDE follows the active panel profile");
        Write("lxpanel/custom-profile/panels/second", "Plugin {\n type=dclock\n Config {\n ClockFmt=%R\n }\n}");
        RegressionAssert.That(Read("LXDE") == ClockFormat.TwentyFourHour, "Conflicting LXDE panels use regional time");
        Write("cosmic/com.system76.CosmicAppletTime/v1/military_time", "false\n");
        RegressionAssert.That(Read("COSMIC") == ClockFormat.TwelveHour &&
            Read("Budgie") == ClockFormat.TwelveHour, "COSMIC and Budgie clock preferences override regional time");

        Write("share/config/kdeglobals", "[Locale]\nTimeFormat=%I:%M:%S %p\n");
        RegressionAssert.That(Read("Trinity") == ClockFormat.TwelveHour, "Trinity reads the regional time pattern");
        RegressionAssert.That(SystemClock.LinuxClock("UKUI", (tool, args) =>
            args.EndsWith(" hoursystem") ? "'12'" : "%T") == ClockFormat.TwelveHour &&
            SystemClock.LinuxClock("Deepin", (tool, args) =>
            tool == "gdbus" && args.EndsWith(" Use24HourFormat") ? "(<true>,)" : "%r") == ClockFormat.TwentyFourHour,
            "UKUI and Deepin override regional clock settings");
        const string digital = "group \"items\" struct {\n value \"digital_clock\" int: 1;\n value \"digital_24h\" int: 0;\n}\n";
        RegressionAssert.That(SystemClock.EnlightenmentClock(digital) == ClockFormat.TwelveHour &&
            SystemClock.EnlightenmentClock(digital.Replace("clock\" int: 1", "clock\" int: 0")) == ClockFormat.SystemDefault &&
            SystemClock.EnlightenmentClock(null) == ClockFormat.SystemDefault,
            "Enlightenment reads digital clocks and ignores analog or unavailable Eet data");

        ClockFormat Waybar() => SystemClock.FindWaybarClock(config.Path, config.Path, null);
        Write("waybar/modules.jsonc", """
            {"include":"config.jsonc", "group/main":{"modules":["clock#local"]},
             "clock#local":{"format":"{:%I:%M %p}", "tooltip-format":"{:%H:%M}"}}
            """);
        Write("waybar/config.jsonc", """
            { // only the named clock is enabled
              "modules-center":["group/main"], "include":["modules.jsonc"],
              "clock":{"format":"{:%H:%M}"}, "clock#local":{"format-alt":"{:%R}"},
            }
            """);
        RegressionAssert.That(SystemClock.LinuxClock("sway", (_, _) => "%T", waybar: Waybar) == ClockFormat.TwelveHour &&
            SystemClock.LinuxClock("GNOME", (_, _) => "'24h'", waybar: Waybar) == ClockFormat.TwentyFourHour,
            "Waybar follows grouped named clocks through cyclic includes without overriding desktop preferences");
        Write("waybar/config.jsonc", """
            [{"modules-right":["clock"]},{"modules-left":["clock"],"clock":{"format":"{:%r}"}}]
            """);
        RegressionAssert.That(Waybar() == ClockFormat.SystemDefault, "Conflicting Waybar clocks use regional time");
        Write("waybar/config.jsonc", "{");
        RegressionAssert.That(SystemClock.LinuxClock("Hyprland", (_, _) => "%r", waybar: Waybar) == ClockFormat.TwelveHour,
            "Malformed Waybar settings do not block locale fallback");
        Write("custom-bar/config", """{"modules-center":["clock"],"clock":{"format":"{:%R}"}}""");
        RegressionAssert.That(SystemClock.FindWaybarClock(config.Path, config.Path, config.GetPath("custom-bar"))
            == ClockFormat.TwentyFourHour, "WAYBAR_CONFIG_DIR takes priority over standard locations");

        ClockFormat Instance(params string[] args) => SystemClock.WaybarInstanceClock(
            ["waybar", .. args], config.Path, config.Path, config.Path, config.GetPath("custom-bar"));
        const string generated = "profiles/clock bar.jsonc";
        Write(generated, """
            {"include":"parts/*.jsonc","modules-left":["clock#work"]}
            """);
        Write("profiles/parts/time.jsonc", """{"clock#work":{"format":"{:%I:%M %p}"}}""");
        RegressionAssert.That(Instance("-c", generated) == ClockFormat.TwelveHour &&
            Instance("--config=" + config.GetPath(generated)) == ClockFormat.TwelveHour &&
            Instance("--config", generated) == ClockFormat.TwelveHour &&
            Instance("-c" + generated) == ClockFormat.TwelveHour &&
            Instance("-c", "missing") == ClockFormat.SystemDefault,
            "Waybar command line selects absolute or relative paths with spaces ahead of defaults");
        Write("profiles/parts/time.jsonc", """{"clock#work":{"format":"{:%H:%M}"}}""");
        RegressionAssert.That(Instance("-c", generated) == ClockFormat.TwentyFourHour,
            "Waybar rereads regenerated wildcard includes");
        Write(generated, """
            {"modules-right":["custom/clock"], "custom/clock":{"exec":"date +'%I:%M %p'"}}
            """);
        RegressionAssert.That(Instance("-c", generated) == ClockFormat.TwelveHour,
            "Waybar custom clock recognizes a literal date command");
        Write(generated, """
            {"modules-right":["custom/clock"], "custom/clock":{"exec":"cat 'clock output.json'","return-type":"json"}}
            """);
        Write("clock output.json", """{"text":"9:30 PM","tooltip":"21:30"}""");
        RegressionAssert.That(Instance("-c", generated) == ClockFormat.TwelveHour, "Waybar reads generated text without tooltip data");
        Write("clock output.json", """{"text":"21:30"}""");
        RegressionAssert.That(Instance("-c", generated) == ClockFormat.TwentyFourHour, "Waybar notices changed rendered time");
        Write("clock output.json", "09:30");
        RegressionAssert.That(Instance("-c", generated) == ClockFormat.SystemDefault, "Ambiguous custom clock falls back to regional settings");
        Write(generated, """
            {"modules-left":["custom/time"], "custom/time":{"exec":"generate-clock | tee 'clock output.json'"}}
            """);
        Write("clock output.json", """{"text":"23:45"}""" + "\n" + """{"text":"11:46 PM"}""");
        RegressionAssert.That(Instance("-c", generated) == ClockFormat.TwelveHour,
            "A mirrored JSON stream uses its most recent clock text");
        var previousClock = SystemClock.Preference;
        try
        {
            SystemClock.ApplyWaybarClock(ClockFormat.TwentyFourHour);
            RegressionAssert.That(SystemClock.ApplyWaybarClock(Instance("-c", generated)) &&
                !SystemClock.ApplyWaybarClock(ClockFormat.TwelveHour) &&
                FormatUtils.FormatTime(new DateTime(2026, 1, 1, 23, 46, 0), ClockFormat.TwentyFourHour, false) == "23:46",
                "Waybar refresh reports changes once and preserves a manual override");
        }
        finally { SystemClock.ApplyWaybarClock(previousClock); }
    }

    private static void CheckTimeFormats()
    {
        CheckLinuxPanelClocks();
        var time = new DateTime(2026, 12, 22, 13, 5, 9);
        RegressionAssert.That(SystemClock.HourCycle("'HH' h:mm a") == ClockFormat.TwelveHour &&
            SystemClock.HourCycle("HH:mm") == ClockFormat.TwentyFourHour &&
            SystemClock.HourCycle("mm") == ClockFormat.SystemDefault,
            "Native macOS clock patterns respect quoted literals and missing hours");
        RegressionAssert.That(SystemClock.LinuxClock("ubuntu:GNOME", (tool, _) => tool == "gsettings" ? "'12h'" : "%T") == ClockFormat.TwelveHour &&
            SystemClock.LinuxClock("X-Cinnamon", (_, key) => key.EndsWith("clock-use-24h") ? "true" : null) == ClockFormat.TwentyFourHour,
            "Linux desktop overrides take priority over the regional clock");
        RegressionAssert.That(SystemClock.LinuxClock("KDE", (tool, _) => tool == "locale" ? "%OH:%M" : null) == ClockFormat.TwentyFourHour &&
            SystemClock.LinuxClock("GNOME", (tool, _) => tool == "locale" ? "%r" : null) == ClockFormat.TwelveHour &&
            SystemClock.LinuxClock(null, (_, _) => null) == ClockFormat.SystemDefault,
            "Linux regional clock and missing utilities fall back cleanly");
        ClockFormat Xfce(string properties) => SystemClock.LinuxClock("XFCE", (tool, _) =>
            tool == "xfconf-query" ? "/plugins/plugin-3    clock\n" + properties : "%T");
        RegressionAssert.That(Xfce("/plugins/plugin-3/digital-time-format   %_I:%M %p") == ClockFormat.TwelveHour &&
            Xfce("/plugins/plugin-3/digital-format   %r") == ClockFormat.TwelveHour &&
            Xfce("/plugins/plugin-3/mode 4\n/plugins/plugin-3/show-military false") == ClockFormat.TwelveHour,
            "Xfce digital, legacy and LCD hours override the locale");
        RegressionAssert.That(Xfce("/plugins/plugin-3/mode 0\n/plugins/plugin-3/digital-format %r") == ClockFormat.TwentyFourHour &&
            Xfce("/plugins/plugin-3/digital-time-format %r\n/plugins/plugin-9 clock\n/plugins/plugin-9/digital-time-format %R") == ClockFormat.TwentyFourHour,
            "Analog clocks and conflicting Xfce formats fall back to regional time");
        ClockFormat Mate(string prefs) => SystemClock.LinuxClock("MATE", (tool, _) =>
            tool == "dconf" ? """
                [general]
                object-id-list=['object-3']
                [objects/old]
                applet-iid='ClockAppletFactory::ClockApplet'
                [objects/old/prefs]
                format='24-hour'
                [objects/object-3]
                applet-iid='ClockAppletFactory::ClockApplet'
                [objects/object-3/prefs]
                """ + "\n" + prefs : "%T");
        RegressionAssert.That(Mate("format='12-hour'") == ClockFormat.TwelveHour &&
            Mate("format='custom'\ncustom-format='<b>%l:%M %p</b>'") == ClockFormat.TwelveHour &&
            Mate("format='unix'") == ClockFormat.TwentyFourHour,
            "MATE reads active applet preferences, including custom patterns and non-clock fallback");
        string[] plasmaPanel =
        [
            "[Containments][3]", "plugin=org.kde.panel",
            "[Containments][3][Applets][7]", "plugin=org.kde.plasma.digitalclock",
            "[Containments][3][Applets][7][Configuration][General]"
        ];
        string[] other =
        [
            "[Containments][4][Applets][7][Configuration][General]", "use24hFormat=2",
            "[Containments][4][Applets][7]", "plugin=org.kde.plasma.digitalclock",
            "[Containments][3][Applets][9]", "plugin=unrelated",
            "[Containments][3][Applets][9][Configuration][General]", "use24hFormat=2"
        ];
        ClockFormat Plasma(params string[] lines) => SystemClock.LinuxClock("KDE:Plasma",
            (_, _) => "%T", _ => SystemClock.PlasmaClock(lines));
        RegressionAssert.That(Plasma([.. plasmaPanel, "use24hFormat=0", .. other]) == ClockFormat.TwelveHour &&
            SystemClock.PlasmaClock(other) == ClockFormat.TwentyFourHour,
            "Plasma follows the panel clock before desktop widgets and ignores unrelated applets");
        RegressionAssert.That(Plasma([.. plasmaPanel, "use24hFormat=1"]) == ClockFormat.TwentyFourHour &&
            Plasma() == ClockFormat.TwentyFourHour &&
            Plasma([.. plasmaPanel, "use24hFormat=0", .. other, "[Containments][4]", "plugin=org.kde.panel"]) == ClockFormat.TwentyFourHour,
            "Regional, missing and conflicting Plasma clocks use the Linux locale");
        var original = CultureInfo.CurrentCulture;
        try
        {
            foreach (var name in new[] { "en-US", "de-DE" })
            {
                CultureInfo.CurrentCulture = new CultureInfo(name, false);
                var desktop = name == "en-US" ? ClockFormat.TwentyFourHour : ClockFormat.TwelveHour;
                RegressionAssert.That(FormatUtils.FormatTime(time, ClockFormat.SystemDefault, true, desktop) ==
                    (name == "en-US" ? "13:05:09" : "1:05:09 PM") &&
                    FormatUtils.FormatTime(time, ClockFormat.TwelveHour, false, desktop) == "1:05 PM",
                    $"Desktop preference can override {name} and manual settings take precedence");
                RegressionAssert.That(FormatUtils.FormatTime(time, ClockFormat.SystemDefault) == time.ToString("T") &&
                    FormatUtils.FormatTime(time, ClockFormat.SystemDefault, false) == time.ToString("t"),
                    $"System default follows {name} for both timestamp precisions");
                RegressionAssert.That(FormatUtils.FormatTime(time.Date, ClockFormat.TwelveHour) == "12:00:00 AM" &&
                    FormatUtils.FormatTime(time.Date.AddHours(12), ClockFormat.TwelveHour, false) == "12:00 PM" &&
                    FormatUtils.FormatTime(time, ClockFormat.TwentyFourHour) == "13:05:09" &&
                    FormatUtils.FormatTime(time.Date, ClockFormat.TwentyFourHour, false) == "00:00",
                    $"Manual clocks override {name} at midnight, noon and afternoon");
            }
        }
        finally { CultureInfo.CurrentCulture = original; }

        var entry = new LogEntryViewModel(time, "[INFO] example", Avalonia.Media.Brushes.White, ClockFormat.TwelveHour);
        var panel = new LogPanelControl { ItemsSource = new() { entry } };
        var host = new Window { Content = panel, Width = 600, Height = 180 };
        host.Show();
        Dispatcher.UIThread.RunJobs();
        var row = panel.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "[1:05:09 PM] [INFO] example");
        entry.UpdateTimeFormat(ClockFormat.TwentyFourHour);
        panel.RefreshText();
        RegressionAssert.That(entry.Text == "[13:05:09] [INFO] example" &&
            row.Text == entry.Text,
            "Changing clocks updates existing log rows without changing message or instant");
        host.Close();
    }

    public static void Run()
    {
        CheckTimeFormats();
        using var fixture = new TestDirectory();
        var settings = new SettingsService(fixture.Path);
        settings.Settings.ServerListRowHeight = 26;
        settings.Save();
        var domains = new DomainThreadConfig(settings.DomainThreadSettings, () => settings.Settings, settings.SaveDomainSettings);
        var presentation = new ServerRowHeightPresentation(() => settings.Settings.ServerListRowHeight);
        var rows = new ObservableCollection<ServerViewModel>
        {
            new(new ServerInfo { Name = "Original row" }, new FavoriteMatchResult(FavoriteMatchKind.None),
                getRowHeight: () => presentation.RowHeight)
        };
        var list = new ResizableListView { RowHeightPath = nameof(ServerViewModel.RowHeight) };
        list.AddColumn(new ListViewColumn { Key = "name", Header = "Name", BindingPath = nameof(ServerViewModel.Name), Width = 250 });
        list.Build(ListViewOverflowMode.AutoScroll);
        list.ItemsSource = rows;
        var owner = new Window { Content = list, Width = 500, Height = 300 };
        var openDialogs = new List<UnifiedSettingsDialog>();
        owner.Show();
        Dispatcher.UIThread.RunJobs();
        void UpdateRows() => presentation.Apply(list, rows);
        void CheckHeight(int expected, string message)
        {
            owner.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            RegressionAssert.That(presentation.RowHeight == expected && rows.All(row => row.RowHeight == expected) && list.RowHeight == expected, message);
            var realizedRow = list.GetVisualDescendants().OfType<Border>().First(border =>
                border.Classes.Contains("resizableListViewRow"));
            RegressionAssert.That(Math.Abs(realizedRow.Height - expected) < 0.01, message + " in the realized row");
        }
        UnifiedSettingsDialog Open(out Task<bool> result)
        {
            var dialog = new UnifiedSettingsDialog(settings, domains);
            openDialogs.Add(dialog);
            result = dialog.ShowDialog<bool>(owner);
            Dispatcher.UIThread.RunJobs();
            return dialog;
        }
        void SetHeight(UnifiedSettingsDialog dialog, int height)
        {
            dialog.FindControl<NumericSpinner>("RowHeightNumeric")!.Value = height;
            Dispatcher.UIThread.RunJobs();
        }
        try
        {
            UpdateRows();
            CheckHeight(26, "Initial presentation uses accepted row height");

            var cancelDialog = Open(out var cancelResult);
            using (presentation.Bind(cancelDialog, UpdateRows))
            {
                var clock = cancelDialog.FindControl<ComboBox>("TimeFormatComboBox")!;
                RegressionAssert.That(clock.SelectedIndex == 0, "Time format defaults to the system clock");
                clock.SelectedIndex = 1;
                SetHeight(cancelDialog, 44);
                CheckHeight(44, "A row-height edit previews through the shared presentation");
                RegressionAssert.That(settings.Settings.ServerListRowHeight == 26, "Preview leaves the live accepted setting unchanged");
                settings.Settings.SearchText = "unrelated change";
                settings.Save();
                var persisted = new SettingsService(fixture.Path).Settings;
                RegressionAssert.That(persisted.ServerListRowHeight == 26 && persisted.SearchText == "unrelated change",
                    "An unrelated settings save persists accepted height rather than the preview draft");
                rows.Add(new ServerViewModel(new ServerInfo { Name = "Added during preview" },
                    new FavoriteMatchResult(FavoriteMatchKind.None), getRowHeight: () => presentation.RowHeight));
                RegressionAssert.That(rows[1].RowHeight == 44, "Rows added during refresh share the same active preview");
                var cancel = cancelDialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Cancel"));
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                RegressionAssert.That(cancelResult.IsCompletedSuccessfully && !cancelResult.Result && !cancelDialog.SettingsChanged,
                    "Cancel closes without accepting settings");
                CheckHeight(26, "Cancel restores accepted presentation");
                SetHeight(cancelDialog, 50);
                CheckHeight(26, "Closed dialogs no longer receive preview ownership");
            }

            var escapeDialog = Open(out var escapeResult);
            using (presentation.Bind(escapeDialog, UpdateRows))
            {
                SetHeight(escapeDialog, 35);
                escapeDialog.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                Dispatcher.UIThread.RunJobs();
                RegressionAssert.That(escapeResult.IsCompletedSuccessfully && !escapeResult.Result, "Escape follows the cancellation path");
                CheckHeight(26, "Escape clears the presentation draft");
            }

            var closeDialog = Open(out var closeResult);
            using (presentation.Bind(closeDialog, UpdateRows))
            {
                SetHeight(closeDialog, 38);
                closeDialog.Close();
                Dispatcher.UIThread.RunJobs();
                RegressionAssert.That(closeResult.IsCompletedSuccessfully && !closeDialog.SettingsChanged,
                    "Window-close cancellation does not accept settings");
                CheckHeight(26, "Window close clears the presentation draft");
            }

            var acceptedDialog = Open(out var acceptedResult);
            using (presentation.Bind(acceptedDialog, UpdateRows))
            {
                var clock = acceptedDialog.FindControl<ComboBox>("TimeFormatComboBox")!;
                RegressionAssert.That(clock.SelectedIndex == 0, "Cancel discards the clock override");
                clock.SelectedIndex = 2;
                SetHeight(acceptedDialog, 42);
                acceptedDialog.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                RegressionAssert.That(acceptedResult.IsCompletedSuccessfully && acceptedResult.Result && acceptedDialog.SettingsChanged,
                    "OK accepts the edited settings");
                RegressionAssert.That(settings.Settings.ServerListRowHeight == 42 && new SettingsService(fixture.Path).Settings.ServerListRowHeight == 42,
                    "Accepted row height is persisted by the settings dialog");
                RegressionAssert.That(new SettingsService(fixture.Path).Settings.TimeFormat == ClockFormat.TwentyFourHour,
                    "OK persists the manual clock after reload");
                CheckHeight(42, "Closing accepted settings keeps the committed presentation");
            }

            var exceptionalDialog = Open(out _);
            var exceptionalBinding = presentation.Bind(exceptionalDialog, UpdateRows);
            SetHeight(exceptionalDialog, 49);
            exceptionalBinding.Dispose();
            CheckHeight(42, "Disposing a dialog scope clears the preview even before a normal close");
            SetHeight(exceptionalDialog, 55);
            CheckHeight(42, "Disposing a scope removes its preview subscription");
            exceptionalDialog.Close();

            var currentSettingsDialog = Open(out _);
            using (presentation.Bind(currentSettingsDialog, UpdateRows))
            {
                SetHeight(currentSettingsDialog, 54);
                settings.Settings.ServerListRowHeight = 45;
                settings.Save();
                currentSettingsDialog.Close();
                Dispatcher.UIThread.RunJobs();
                CheckHeight(45, "Cancellation restores the latest accepted height rather than a stale snapshot");
                RegressionAssert.That(new SettingsService(fixture.Path).Settings.ServerListRowHeight == 45,
                    "Cancelling a preview does not overwrite a separately accepted settings change");
            }
        }
        finally
        {
            foreach (var dialog in openDialogs) dialog.Close();
            owner.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
