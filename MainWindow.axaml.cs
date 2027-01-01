using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FitsCalibrator.Services;
using FitsCalibrator.ViewModels;
using FitsCalibrator.Views;

namespace FitsCalibrator;

public partial class MainWindow : Window
{
    // Set once the user has confirmed closing mid-processing, so the second programmatic
    // Close() isn't intercepted again.
    private bool _forceClose;

    public MainWindow()
    {
        InitializeComponent();
        AttributionText.Text = $"© Art Trail 2026  ·  FITS Calibrator v{AppVersion.Version}  ·  Plate solving by ASTAP (Han Kleijn) and StarFix";

        // #19: files moved outside the app show up in the Data tab's master status lines.
        Activated += (_, _) => (DataContext as MainWindowViewModel)?.Processing.RefreshMasterStatus();
        Opened += async (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                var p = vm.Processing;
                p.PickFolderFunc = PickFolderAsync;
                p.PickFileFunc = PickFileAsync;
                p.OpenScaledDarksWizard = OpenScaledDarksWizard;
                p.ShowErrorFunc = ShowErrorAsync;
                p.AskStartPassedFunc = AskStartPassedAsync;
                p.ConfirmMismatchesFunc = ConfirmMismatchesAsync;
                p.OpenUrlAction = OpenUrl;
                vm.Masters.PickFolderFunc = PickFolderAsync;
                vm.Masters.PickFileFunc = PickFileAsync;
                vm.Masters.ShowErrorFunc = ShowErrorAsync;
                vm.Masters.OpenFolderAction = OpenUrl;
                vm.Qc.PickFileFunc = PickFileAsync;
                // First launch after an update: What's New before the update check.
                await MaybeShowWhatsNewAsync();
                await vm.RunStartupUpdateCheckAsync();
            }
        };

        // Warn before closing while something is processing, so an accidental close doesn't
        // silently abandon a night's monitoring or a batch. Closing can't be awaited, so cancel
        // it, ask, and re-issue the close if confirmed.
        Closing += async (_, e) =>
        {
            if (DataContext is not MainWindowViewModel vm) return;
            // Update Now is downloading or unpacking: it cleans up first, then closes the window itself.
            if (vm.StopUpdateBeforeClosing(e.CloseReason == WindowCloseReason.OSShutdown)) { e.Cancel = true; return; }
            if (!_forceClose && vm.IsBusy)
            {
                e.Cancel = true;
                bool ok = await ConfirmAsync(
                    "Processing in progress",
                    "FITS Calibrator is still running (Monitor, Process Existing Files, a scheduled start, an Orbit session or a master build).\n\n" +
                    "Closing now will stop it. Close anyway?");
                if (ok)
                {
                    _forceClose = true;
                    Close();
                }
                else vm.KeepRunning();
                return;
            }
            vm.Shutdown();
        };
    }

    // ── Pickers and dialogs used by the view-models ─────────────────────────────────────

    // Issue #11: every Browse starts in its OWN field's last place, never another field's.
    // Order: the folder the field's current path points to (passed in as start) → the folder this
    // same Browse last picked in (config BrowseDirs, keyed by the picker title — one per field) →
    // Documents. Never null: a null start lets the OS reopen wherever ANY dialog was last used.
    // A remembered folder that no longer exists (drive offline, folder moved) falls back to its
    // nearest existing parent.
    internal static string ResolveStart(string title, string? start)
    {
        if (!string.IsNullOrWhiteSpace(start) && System.IO.Directory.Exists(start)) return start;
        if (ConfigService.Current.BrowseDirs.TryGetValue(title, out var mem))
        {
            try
            {
                for (var d = mem; !string.IsNullOrEmpty(d); d = System.IO.Path.GetDirectoryName(d))
                    if (System.IO.Directory.Exists(d)) return d;
            }
            catch { }
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    internal static void RememberBrowse(string title, string? pickedFolder)
    {
        if (string.IsNullOrEmpty(pickedFolder)) return;
        ConfigService.Current.BrowseDirs[title] = pickedFolder;
        ConfigService.Save();
    }

    internal async Task<string?> PickFolderAsync(string title, string? start)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(ResolveStart(title, start)),
        });
        var picked = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        UiActivityLogger.Picked(title, picked);
        RememberBrowse(title, picked);
        return picked;
    }

    internal async Task<string?> PickFileAsync(string title, string? start, bool fits)
    {
        var filters = new List<FilePickerFileType>();
        if (fits) filters.Add(new("FITS files") { Patterns = ["*.fits", "*.fit", "*.fts", "*.fz"] });
        else if (OperatingSystem.IsWindows()) filters.Add(new("Programs") { Patterns = ["*.exe"] });
        filters.Add(new("All files") { Patterns = ["*"] });
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(ResolveStart(title, start)),
            FileTypeFilter = filters,
        });
        var picked = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        UiActivityLogger.Picked(title, picked);
        if (picked is not null) RememberBrowse(title, System.IO.Path.GetDirectoryName(picked));
        return picked;
    }

    internal static void OpenUrl(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { SessionLogService.Write($"[Help] Could not open {target}: {ex.Message}"); }
    }

    /// <summary>Error list dialog (Cannot Start / Cannot Build), left-aligned so the bullet list reads.</summary>
    internal async Task ShowErrorAsync(string title, string message)
    {
        var ok = new Button { Content = "OK", MinWidth = 80, Classes = { "primary" }, IsDefault = true, IsCancel = true };
        var dialog = new Window
        {
            Title = title,
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 700,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = DialogLayout(
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                ok),
        };
        ok.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    /// <summary>#15: the masters don't match the lights. Cancel is the default (Enter and Esc).</summary>
    internal async Task<bool> ConfirmMismatchesAsync(IReadOnlyList<string> problems)
    {
        // Cancel stays the highlighted default (Enter and Esc); it sits first, the standard place (#33).
        var cancel = new Button { Content = "Cancel", Classes = { "primary" }, MinWidth = 80, IsDefault = true, IsCancel = true };
        var proceed = new Button { Content = "Proceed anyway", MinWidth = 80 };
        var list = new StackPanel { Spacing = 4 };
        foreach (var p in problems)
            list.Children.Add(new TextBlock { Text = "•  " + p, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var dialog = new Window
        {
            Title = "Calibration masters don't match the light frames",
            Width = 680,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 700,
            MinWidth = 400,
            CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = DialogLayout(
                new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "Calibration masters don't match the light frames. Nothing has been processed yet.",
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontWeight = Avalonia.Media.FontWeight.SemiBold,
                        },
                        // Above the list, so a long list can't scroll it out of sight.
                        new TextBlock
                        {
                            Text = "Cancel stops here. Proceed anyway calibrates with these masters as they are. Your choice is written to the log.",
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "hint" },
                        },
                        list,
                    },
                },
                cancel, proceed),
        };
        cancel.Click += (_, _) => dialog.Close(false);
        proceed.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => cancel.Focus();
        var r = await dialog.ShowDialog<bool?>(this);
        return r == true;
    }

    /// <summary>Asked when the Schedule Start time has already passed today.</summary>
    internal async Task<ScheduleChoice> AskStartPassedAsync(string time)
    {
        // Cancel first, then the two choices; the primary one last, at the bottom right (#33).
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        var tomorrow = new Button { Content = $"Start Tomorrow at {time}", MinWidth = 80 };
        var now = new Button { Content = "Start Monitoring Now", Classes = { "primary" }, MinWidth = 80 };
        var dialog = new Window
        {
            Title = "Schedule Start Time Has Passed",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = DialogLayout(
                new TextBlock
                {
                    Text = $"The Schedule Start time ({time}) has already passed for today.\n\nWhat would you like to do?",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                },
                cancel, tomorrow, now),
        };
        cancel.Click += (_, _) => dialog.Close(null);
        now.Click += (_, _) => dialog.Close(ScheduleChoice.Now);
        tomorrow.Click += (_, _) => dialog.Close(ScheduleChoice.Tomorrow);
        var r = await dialog.ShowDialog<ScheduleChoice?>(this);
        return r ?? ScheduleChoice.Cancel;
    }

    // ── File menu ───────────────────────────────────────────────────────────────────────

    private async void OnImportV2SettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (vm.IsBusy)
        {
            await ShowInfoAsync("Import 2.x Settings", "Stop Monitor, Process Existing Files or the master build first.");
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select fits_calibrator_settings.json (beside FITS Calibrator 2.x)",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("FITS Calibrator 2.x settings") { Patterns = ["fits_calibrator_settings.json", "*.json"] }],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        UiActivityLogger.Picked("Import 2.x Settings", path);
        if (path is null) return;
        try
        {
            vm.Processing.SaveSettings();
            vm.Masters.SaveSettings();
            int n = ConfigService.ImportV2Settings(path, ConfigService.Current);
            ConfigService.Save();
            vm.Processing.ReloadFromConfig();
            vm.Masters.ReloadFromConfig();
            SessionLogService.Write($"[Settings] Imported {n} values from {path}");
            await ShowInfoAsync("Import 2.x Settings", $"Imported {n} settings from\n{path}");
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Settings] Import from {path} failed: {ex}");
            await ShowInfoAsync("Import 2.x Settings", $"Could not import that file:\n{ex.Message}");
        }
    }

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>Modal Yes/No confirmation, returns true if the user chose the affirmative button.
    /// Same visual style as ShowInfoAsync.</summary>
    internal async Task<bool> ConfirmAsync(string title, string message,
        string confirmText = "Close anyway", string cancelText = "Keep running")
    {
        var confirmBtn = new Button
        {
            Content = confirmText, MinWidth = 80,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        // The safe choice stays highlighted and is the default (Enter and Esc); it sits first (#33).
        var cancelBtn = new Button
        {
            Content = cancelText, MinWidth = 80,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Classes = { "primary" }, IsDefault = true, IsCancel = true,
        };

        var dialog = new Window
        {
            Title                 = title,
            Width                 = 420,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = DialogLayout(
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                cancelBtn, confirmBtn),
        };

        confirmBtn.Click += (_, _) => dialog.Close(true);
        cancelBtn.Click  += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(this);
    }

    internal async Task<string?> BrowseUpdateFolderAsync()
    {
        var defaultPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloadsPath = System.IO.Path.Combine(defaultPath, "Downloads");
        var startPath = System.IO.Directory.Exists(downloadsPath) ? downloadsPath : defaultPath;

        var folder = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title                  = "Choose download folder",
            AllowMultiple          = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(startPath),
        });
        var picked = folder.Count > 0 ? folder[0].Path.LocalPath : null;
        UiActivityLogger.Picked("Choose download folder", picked);
        return picked;
    }

    internal async Task ShowInfoAsync(string title, string message)
    {
        var btn = new Button
        {
            Content                    = "OK",
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            MinWidth                   = 80,
            Classes                    = { "primary" },
            IsDefault                  = true,
            IsCancel                   = true,
        };

        var dialog = new Window
        {
            Title                 = title,
            Width                 = 420,
            SizeToContent         = SizeToContent.Height,
            MaxHeight             = 600,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = DialogLayout(
                new SelectableTextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                btn),
        };

        btn.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    /// <summary>#33: the standard dialog layout. The body scrolls (margins 16 × 12) if it is taller than
    /// the window; the buttons sit below it at the bottom right, under a thin separator line, so they
    /// are always visible. Pass the buttons in order: Cancel first, the primary button last.</summary>
    internal static Control DialogLayout(Control body, params Button[] buttons)
    {
        var bar = new StackPanel
        {
            Orientation         = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing             = 8,
            Margin              = new Avalonia.Thickness(16, 8, 16, 10),
        };
        foreach (var b in buttons) bar.Children.Add(b);
        var footer = new Border
        {
            BorderBrush     = Avalonia.Application.Current?.FindResource("BrushSep") as Avalonia.Media.IBrush,
            BorderThickness = new Avalonia.Thickness(0, 1, 0, 0),
            Child           = bar,
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = new Border { Margin = new Avalonia.Thickness(16, 12, 16, 12), Child = body },
        };
        return new DockPanel { Children = { footer, scroller } };
    }

    private void OnQuickStartClick(object? sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "Quick Start",
            Width                 = 700,
            Height                = 640,
            MinWidth              = 400,
            MinHeight             = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new QuickStartView(),
        };
        win.Show(this);
    }

    private void OnPreviousVersionsClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var vm = new PreviousVersionViewModel
        {
            BrowseFolderFunc = BrowseUpdateFolderAsync,
        };
        vm.CloseCallback = () => win?.Close();

        win = new Window
        {
            Title                 = "Previous Versions",
            Width                 = 620,
            Height                = 460,
            MinWidth              = 480,
            MinHeight             = 360,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new PreviousVersionView { DataContext = vm },
        };
        win.Show(this);
    }

    private void OnUserGuideClick(object? sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "User Guide",
            Width                 = 900,
            Height                = 700,
            MinWidth              = 480,
            MinHeight             = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new UserGuideView(),
        };
        win.Show(this);
    }

    /// <summary>Help → Save User Guide as PDF: copies the PDF shipped next to the app
    /// (Docs/FITSCalibrator_User_Guide.pdf, built from USER_GUIDE.md by tools/build_userguide_pdf.py)
    /// to where the user chooses, then opens it.</summary>
    private async void OnUserGuidePdfClick(object? sender, RoutedEventArgs e)
    {
        var src = System.IO.Path.Combine(AppContext.BaseDirectory, "Docs", "FITSCalibrator_User_Guide.pdf");
        if (!System.IO.File.Exists(src))
        {
            SessionLogService.Write($"[Help] User Guide PDF not found at {src}");
            await ShowInfoAsync("User Guide PDF",
                "The PDF User Guide is missing from this installation. Help → User Guide shows the same guide inside FITS Calibrator.");
            return;
        }
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title             = "Save User Guide as PDF",
                SuggestedFileName = $"FITSCalibrator_User_Guide_{AppVersion.Version}.pdf",
                DefaultExtension  = "pdf",
                FileTypeChoices   = new List<FilePickerFileType> { new("PDF files") { Patterns = ["*.pdf"] } },
            });
            var dest = file?.TryGetLocalPath();
            UiActivityLogger.Picked("Save User Guide as PDF", string.IsNullOrEmpty(dest) ? null : dest);
            if (string.IsNullOrEmpty(dest)) return;
            System.IO.File.Copy(src, dest, overwrite: true);
            SessionLogService.Write($"[Help] User Guide PDF saved to {dest}");
            OpenUrl(dest);
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Help] saving the User Guide PDF failed: {ex.Message}");
        }
    }

    private void OnRevisionHistoryClick(object? sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "Revision History",
            Width                 = 720,
            Height                = 560,
            MinWidth              = 400,
            MinHeight             = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new RevisionHistoryView(),
        };
        win.Show(this);
    }

    /// <summary>Issue #49 — on the first launch after a version update, show a "What's New" popup
    /// with this version's short list (WhatsNewData), once. Tracked per version via
    /// AppConfig.LastWhatsNewVersion so it shows exactly once per new version, and never on a
    /// brand-new install (nor on the first run of the version that introduced this — there's no
    /// prior version on record to compare against yet).</summary>
    private async Task MaybeShowWhatsNewAsync()
    {
        var cfg = ConfigService.Current;
        var current = AppVersion.Version;
        // An empty LastWhatsNewVersion with an existing config.json = an upgrade from a version
        // that predates this popup (1.5.5 and earlier never wrote it), so show it then too; a
        // brand-new install (no config.json yet) still gets no popup.
        bool show = cfg.LastWhatsNewVersion != current &&
                    (!string.IsNullOrEmpty(cfg.LastWhatsNewVersion) || ConfigService.ExistedAtStartup);

        if (cfg.LastWhatsNewVersion != current)
        {
            cfg.LastWhatsNewVersion = current;
            ConfigService.Save();
        }
        if (!show) return;

        // The version's short list (Services/WhatsNewData): highlights first and emphasized, then
        // brief other items; details stay in Help → Revision History. Falls back to the version's
        // Rev History bullets if it has no short list; nothing to show if it has neither.
        var body = WhatsNewContent.Build(current);
        if (body is null) return;

        var ok = new Button
        {
            Content                    = "OK",
            MinWidth                   = 80,
            Classes                    = { "primary" },
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            IsDefault                  = true,
            IsCancel                   = true,
        };

        var win = new Window
        {
            Title                 = $"What's New in FITS Calibrator v{current}",
            Width                 = 520,
            SizeToContent         = SizeToContent.Height,
            MaxHeight             = 700,
            MinWidth              = 400,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = DialogLayout(body, ok),
        };
        ok.Click += (_, _) => win.Close();
        await win.ShowDialog(this);
    }

    private void OnSupportClick(object? sender, RoutedEventArgs e)
    {
        var view = new SupportView();
        var win = new Window
        {
            Title                 = "Support",
            Width                 = 500,
            SizeToContent         = SizeToContent.Height,
            MinWidth              = 360,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = view,
        };
        view.OpenFeedback = () => { win.Close(); OnBugReportClick(null, new RoutedEventArgs()); };
        win.Show(this);
    }

    private void OnBugReportClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var bugVm = new BugReportViewModel();
        bugVm.CloseCallback = () => win?.Close();

        win = new Window
        {
            Title                 = "Submit Feedback",
            Width                 = 560,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new BugReportView { DataContext = bugVm },
        };
        win.Show(this);
    }

    private void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "About FITS Calibrator",
            Width                 = 500,
            Height                = 620,
            MinWidth              = 420,
            MinHeight             = 400,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new AboutView(),
        };
        win.Show(this);
    }

    private void OnPlateSolverSettingsClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var psVm = new PlateSolverSettingsViewModel
        {
            PickFolderFunc = PickFolderAsync,
            PickFileFunc = PickFileAsync,
            OpenUrlAction = OpenUrl,
        };
        psVm.CloseCallback = () => win?.Close();
        psVm.SavedCallback = () => (DataContext as MainWindowViewModel)?.Processing.RefreshSolverStatus();

        win = new Window
        {
            Title                 = "Settings — Plate Solvers",
            Width                 = 640,
            Height                = 600,
            MinWidth              = 520,
            MinHeight             = 400,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new PlateSolverSettingsView { DataContext = psVm },
        };
        win.Show(this);
    }

    private void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var settingsVm = new SettingsViewModel();
        settingsVm.CloseCallback = () => win?.Close();
        settingsVm.OpenFolderAction = OpenUrl;

        win = new Window
        {
            Title                 = "Settings — General",
            Width                 = 620,
            MinWidth              = 400,
            SizeToContent         = SizeToContent.Height,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new SettingsView { DataContext = settingsVm },
        };
        win.Show(this);
    }

    private void OnOrbitSettingsClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        if (DataContext is not MainWindowViewModel main) return;
        var orbitVm = new OrbitSettingsViewModel(main.Processing.Orbit, main.Processing.ApplyOrbitSettings)
        {
            CloseCallback = () => win?.Close(),
        };
        win = new Window
        {
            Title                 = "Settings — Orbit",
            Width                 = 620,
            Height                = 640,
            MinWidth              = 420,
            MinHeight             = 300,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new OrbitSettingsView { DataContext = orbitVm },
        };
        win.Closed += (_, _) => orbitVm.Closed();
        win.Show(this);
    }

    // "Set Up Scaled Darks" wizard (Data tab). Modal: the Data tab is only changed by its Finish.
    private async void OpenScaledDarksWizard()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        Window? win = null;
        var wvm = new ScaledDarksWizardViewModel(vm.Processing)
        {
            PickFileFunc = PickFileAsync,
            PickFolderFunc = PickFolderAsync,
            CloseCallback = () => win?.Close(),
        };
        win = new Window
        {
            Title = "Set Up Scaled Darks",
            Width = 700,
            Height = 560,
            MinWidth = 560,
            MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScaledDarksWizardView { DataContext = wvm },
        };
        wvm.OpenDarkScalingTest = (b, d) => OpenDarkScalingTest(win, b, d);
        SessionLogService.Write("[ScaledDarksWizard] Opened");
        await win.ShowDialog(this);
    }

    private void OnDarkScalingTestClick(object? sender, RoutedEventArgs e) => OpenDarkScalingTest(this, null, null);

    private void OpenDarkScalingTest(Window owner, string? bias, string? longDark)
    {
        Window? win = null;
        var tvm = new DarkScalingTestViewModel { PickFileFunc = PickFileAsync, CloseCallback = () => win?.Close() };
        if (!string.IsNullOrEmpty(bias)) tvm.BiasPath = bias;
        if (!string.IsNullOrEmpty(longDark)) tvm.LongDarkPath = longDark;
        win = new Window
        {
            Title = "Test Dark Scaling",
            Width = 780,
            Height = 600,
            MinWidth = 740,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new DarkScalingTestView { DataContext = tvm },
        };
        win.Show(owner);
    }

    private void OnDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var diagVm = new DiagnosticsViewModel();
        diagVm.SaveFileFunc    = SaveDiagnosticsLogAsync;
        diagVm.OpenLogFileFunc = OpenPreviousLogAsync;
        diagVm.CloseCallback   = () => win?.Close();

        win = new Window
        {
            Title                 = "Diagnostics — Session Log",
            Width                 = 900,
            Height                = 600,
            MinWidth              = 540,
            MinHeight             = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new DiagnosticsView { DataContext = diagVm },
        };
        win.Opened += (_, _) => diagVm.Connect();
        win.Closed  += (_, _) => diagVm.Disconnect();
        win.Show(this);
    }

    private async Task<string?> OpenPreviousLogAsync()
    {
        var logsDir = System.IO.Path.Combine(ConfigService.AppDataDir, "logs");

        var results = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Open Previous Session Log",
            AllowMultiple  = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(logsDir),
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("Log files") { Patterns = ["*.log"] },
                new("All files") { Patterns = ["*"]     },
            }
        });
        var picked = results.Count > 0 ? results[0].Path.LocalPath : null;
        UiActivityLogger.Picked("Open Previous Session Log", picked);
        return picked;
    }

    private async Task<string?> SaveDiagnosticsLogAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title             = "Save Session Log",
            SuggestedFileName = $"FITSCalibrator_diagnostics_log_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            FileTypeChoices   = new List<FilePickerFileType>
            {
                new("Text files") { Patterns = ["*.txt"] },
                new("All files")  { Patterns = ["*"]     },
            }
        });
        var picked = file?.Path.LocalPath;
        UiActivityLogger.Picked("Save Session Log", picked);
        return picked;
    }
}
