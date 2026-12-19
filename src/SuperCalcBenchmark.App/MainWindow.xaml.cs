using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.App;

public partial class MainWindow : Window
{
    private readonly string _repositoryRoot;
    private readonly BenchmarkPathSet _paths;
    private CancellationTokenSource? _benchmarkCancellation;
    private CancellationTokenSource? _run1ManualStop;
    private CancellationTokenSource? _run2ManualStop;
    private CancellationTokenSource? _run3ManualStop;
    private int _activeRunNumber;
    private bool _stopAfterCurrentPassRequested;
    private BenchmarkRunResult? _lastResult;
    private readonly AppSettingsStore _appSettingsStore = new();
    private ThemePreference _themePreference = ThemePreference.System;
    private BenchmarkTheme _currentTheme = BenchmarkTheme.Light;
    private bool _themeSelectionReady;
    private HwndSource? _windowMessageSource;

    private enum BenchmarkTheme
    {
        Light,
        Dark
    }

    private const string WindowBackgroundBrushKey = "WindowBackgroundBrush";
    private const string SurfaceBrushKey = "SurfaceBrush";
    private const string SurfaceRaisedBrushKey = "SurfaceRaisedBrush";
    private const string ControlBackgroundBrushKey = "ControlBackgroundBrush";
    private const string ControlDisabledBackgroundBrushKey = "ControlDisabledBackgroundBrush";
    private const string ButtonBackgroundBrushKey = "ButtonBackgroundBrush";
    private const string ButtonHoverBackgroundBrushKey = "ButtonHoverBackgroundBrush";
    private const string BorderBrushKey = "BorderBrush";
    private const string TextPrimaryBrushKey = "TextPrimaryBrush";
    private const string TextSecondaryBrushKey = "TextSecondaryBrush";
    private const string TextDisabledBrushKey = "TextDisabledBrush";
    private const string AccentBrushKey = "AccentBrush";
    private const string AccentForegroundBrushKey = "AccentForegroundBrush";
    private const string SelectedBackgroundBrushKey = "SelectedBackgroundBrush";
    private const string SelectedForegroundBrushKey = "SelectedForegroundBrush";
    private const string DataGridHeaderBackgroundBrushKey = "DataGridHeaderBackgroundBrush";
    private const string DataGridAlternatingRowBrushKey = "DataGridAlternatingRowBrush";
    private const string InfoTextBrushKey = "InfoTextBrush";
    private const string InfoBackgroundBrushKey = "InfoBackgroundBrush";
    private const string WarningTextBrushKey = "WarningTextBrush";
    private const string WarningBackgroundBrushKey = "WarningBackgroundBrush";
    private const string DangerTextBrushKey = "DangerTextBrush";
    private const string DangerBackgroundBrushKey = "DangerBackgroundBrush";
    private const string CodeBackgroundBrushKey = "CodeBackgroundBrush";
    private const string RequestTextBrushKey = "RequestTextBrush";
    private const string RequestBackgroundBrushKey = "RequestBackgroundBrush";
    private const string OutputTextBrushKey = "OutputTextBrush";
    private const string OutputBackgroundBrushKey = "OutputBackgroundBrush";
    private const string ReasoningTextBrushKey = "ReasoningTextBrush";
    private const string ReasoningBackgroundBrushKey = "ReasoningBackgroundBrush";

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const int WmSettingChange = 0x001A;
    private const int WmThemeChanged = 0x031A;
    private const int WmDwmColorizationColorChanged = 0x0320;

    private static readonly string[] ProtectedBenchmarkDataDirectories = ["archive", "artifacts", "results"];

    // Live-streaming UI state. Worker threads push deltas straight into a lock-protected
    // bounded tail buffer (never posting a Dispatcher operation per token); a 180 ms
    // DispatcherTimer flushes batches to WPF controls so fast/looping streams stay smooth.
    private const int MaxLivePreviewChars = 96_000;
    private const int MaxCompletedPreviewChars = 250_000;
    private const int MaxProgressLogChars = 250_000;

    private readonly object _liveBufferGate = new();
    private readonly StringBuilder _liveReasoningTail = new();
    private readonly StringBuilder _liveContentTail = new();
    private long _liveReasoningChars;
    private long _liveContentChars;
    private bool _liveReasoningDirty;
    private bool _liveContentDirty;
    private bool _liveAttemptResetPending;
    private string? _livePendingStatusText;
    private bool _livePendingStatusWarning;
    private readonly List<string> _livePendingLogs = [];
    private readonly System.Windows.Threading.DispatcherTimer _liveFlushTimer;
    private StackPanel? _activeLivePanel;
    private TextBox? _liveReasoningBox;
    private TextBox? _liveContentBox;
    private TextBlock? _liveStatusBlock;
    private long _liveStatusLastRamTickMs;
    private double _liveCachedWorkingSetMb;

    public MainWindow()
    {
        InitializeComponent();
        _liveFlushTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _liveFlushTimer.Tick += (_, _) => FlushLiveStreamBuffers();
        _paths = BenchmarkPathResolver.Resolve();
        _repositoryRoot = _paths.AssetRoot;
        // Selecting the profile fires SelectionChanged, which rebuilds the comparison and
        // needs _repositoryRoot for ground_truth.json - so paths must be resolved first.
        ScoringProfileComboBox.ItemsSource = ScoringProfiles.All.Select(profile => profile.Name).ToList();
        ScoringProfileComboBox.SelectedItem = ScoringProfiles.DefaultName;
        RestoreWindowPlacement();
        SourceInitialized += MainWindow_SourceInitialized;

        _themePreference = _appSettingsStore.Load().Theme;
        ThemeComboBox.SelectedIndex = ThemePreferenceToIndex(_themePreference);
        _themeSelectionReady = true;
        ApplyThemePreference(_themePreference, persist: false);

        var archiveImport = ArchivePoolImporter.ImportLegacyArchive(_paths.LegacyArchiveRoot, _paths.ArchiveRoot);
        DotNetInfoTextBlock.Text = $"v{ReleaseUpdater.GetCurrentVersion()} | .NET {Environment.Version.Major} | Assets: {_repositoryRoot} | Daten: {_paths.DataRoot}";
        DotNetInfoTextBlock.ToolTip = DotNetInfoTextBlock.Text;
        ShowRawOutputPlaceholder(Run1RawPanel, "Noch kein Run-1-Output. Nach dem Benchmark siehst du hier Prompt, Thinking, Output und Raw API Response.");
        ShowRawOutputPlaceholder(Run2RawPanel, "Noch kein Run-2-Output. Nach dem Benchmark siehst du hier Prompt, Thinking, Output und Raw API Response.");
        ShowRawOutputPlaceholder(Run3RawPanel, "Noch kein Run-3-Output. Run 3 läuft automatisch nach Run 2 als Truth-Audit / Ehrlichkeitstest.");
        if (archiveImport.Imported > 0 || archiveImport.Failed > 0)
        {
            AppendLog($"Legacy-Archivimport: {archiveImport.Imported} übernommen, {archiveImport.AlreadyPresent} bereits vorhanden, {archiveImport.Failed} fehlgeschlagen.");
        }
        AppendLog($"Gemeinsamer Datenpool: {_paths.DataRoot}");
        AppendLog("Bereit. Wenn du ein neues Modell in llama-server geladen hast: Refresh Models klicken, Modell wählen, Benchmark starten.");
        InitializeComparisonPlaceholder();
        Loaded += MainWindow_Loaded;
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_themeSelectionReady || sender is not ComboBox comboBox)
        {
            return;
        }

        var preference = comboBox.SelectedIndex switch
        {
            1 => ThemePreference.Light,
            2 => ThemePreference.Dark,
            _ => ThemePreference.System
        };
        ApplyThemePreference(preference, persist: true);
    }

    private static int ThemePreferenceToIndex(ThemePreference preference) => preference switch
    {
        ThemePreference.Light => 1,
        ThemePreference.Dark => 2,
        _ => 0
    };

    private void ApplyThemePreference(ThemePreference preference, bool persist)
    {
        _themePreference = preference;
        var effectiveTheme = preference switch
        {
            ThemePreference.Light => BenchmarkTheme.Light,
            ThemePreference.Dark => BenchmarkTheme.Dark,
            _ => ResolveSystemTheme()
        };
        ApplyTheme(effectiveTheme);

        if (persist)
        {
            _appSettingsStore.TrySave(new AppSettings { Theme = preference });
        }
    }

    private static BenchmarkTheme ResolveSystemTheme()
    {
        if (!OperatingSystem.IsWindows())
        {
            return BenchmarkTheme.Light;
        }

        try
        {
            const string personalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            using var key = Registry.CurrentUser.OpenSubKey(personalizeKey);
            var value = key?.GetValue("AppsUseLightTheme");
            return value is not null && Convert.ToInt32(value) == 0
                ? BenchmarkTheme.Dark
                : BenchmarkTheme.Light;
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or InvalidCastException
                                          or FormatException
                                          or OverflowException)
        {
            return BenchmarkTheme.Light;
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _windowMessageSource = HwndSource.FromHwnd(handle);
        _windowMessageSource?.AddHook(WindowMessageHook);
        ApplyWindowChromeTheme(_currentTheme);
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_themePreference == ThemePreference.System
            && message is WmSettingChange or WmThemeChanged or WmDwmColorizationColorChanged)
        {
            Dispatcher.BeginInvoke(() => ApplyThemePreference(ThemePreference.System, persist: false));
        }

        return IntPtr.Zero;
    }

    private void ApplyTheme(BenchmarkTheme theme)
    {
        _currentTheme = theme;
        var resources = Application.Current.Resources;

        if (theme == BenchmarkTheme.Dark)
        {
            SetBrush(resources, WindowBackgroundBrushKey, "#0F172A");
            SetBrush(resources, SurfaceBrushKey, "#111827");
            SetBrush(resources, SurfaceRaisedBrushKey, "#1F2937");
            SetBrush(resources, ControlBackgroundBrushKey, "#0B1220");
            SetBrush(resources, ControlDisabledBackgroundBrushKey, "#1E293B");
            SetBrush(resources, ButtonBackgroundBrushKey, "#1F2937");
            SetBrush(resources, ButtonHoverBackgroundBrushKey, "#334155");
            SetBrush(resources, BorderBrushKey, "#475569");
            SetBrush(resources, TextPrimaryBrushKey, "#E5E7EB");
            SetBrush(resources, TextSecondaryBrushKey, "#AAB4C2");
            SetBrush(resources, TextDisabledBrushKey, "#94A3B8");
            SetBrush(resources, AccentBrushKey, "#60A5FA");
            SetBrush(resources, AccentForegroundBrushKey, "#06101F");
            SetBrush(resources, SelectedBackgroundBrushKey, "#1D4ED8");
            SetBrush(resources, SelectedForegroundBrushKey, "#F8FAFC");
            SetBrush(resources, DataGridHeaderBackgroundBrushKey, "#1E293B");
            SetBrush(resources, DataGridAlternatingRowBrushKey, "#172033");
            SetBrush(resources, InfoTextBrushKey, "#93C5FD");
            SetBrush(resources, InfoBackgroundBrushKey, "#0F2746");
            SetBrush(resources, WarningTextBrushKey, "#FBBF24");
            SetBrush(resources, WarningBackgroundBrushKey, "#3A2A0B");
            SetBrush(resources, DangerTextBrushKey, "#FCA5A5");
            SetBrush(resources, DangerBackgroundBrushKey, "#3A1017");
            SetBrush(resources, CodeBackgroundBrushKey, "#0B1220");
            SetBrush(resources, RequestTextBrushKey, "#C4B5FD");
            SetBrush(resources, RequestBackgroundBrushKey, "#151A33");
            SetBrush(resources, OutputTextBrushKey, "#FDA4AF");
            SetBrush(resources, OutputBackgroundBrushKey, "#311217");
            SetBrush(resources, ReasoningTextBrushKey, "#CBD5E1");
            SetBrush(resources, ReasoningBackgroundBrushKey, "#151B27");
            ApplySystemBrushes(resources, theme);
            ApplyWindowChromeTheme(theme);
            return;
        }

        SetBrush(resources, WindowBackgroundBrushKey, "#F5F7FA");
        SetBrush(resources, SurfaceBrushKey, "#FFFFFF");
        SetBrush(resources, SurfaceRaisedBrushKey, "#FAFBFC");
        SetBrush(resources, ControlBackgroundBrushKey, "#FFFFFF");
        SetBrush(resources, ControlDisabledBackgroundBrushKey, "#EEF1F5");
        SetBrush(resources, ButtonBackgroundBrushKey, "#F3F4F6");
        SetBrush(resources, ButtonHoverBackgroundBrushKey, "#E5E7EB");
        SetBrush(resources, BorderBrushKey, "#D0D7DE");
        SetBrush(resources, TextPrimaryBrushKey, "#1F2937");
        SetBrush(resources, TextSecondaryBrushKey, "#5B6472");
        SetBrush(resources, TextDisabledBrushKey, "#4B5563");
        SetBrush(resources, AccentBrushKey, "#2563EB");
        SetBrush(resources, AccentForegroundBrushKey, "#FFFFFF");
        SetBrush(resources, SelectedBackgroundBrushKey, "#DBEAFE");
        SetBrush(resources, SelectedForegroundBrushKey, "#1E3A8A");
        SetBrush(resources, DataGridHeaderBackgroundBrushKey, "#F3F4F6");
        SetBrush(resources, DataGridAlternatingRowBrushKey, "#F8FAFC");
        SetBrush(resources, InfoTextBrushKey, "#1D4ED8");
        SetBrush(resources, InfoBackgroundBrushKey, "#EFF6FF");
        SetBrush(resources, WarningTextBrushKey, "#B45309");
        SetBrush(resources, WarningBackgroundBrushKey, "#FFF7ED");
        SetBrush(resources, DangerTextBrushKey, "#B91C1C");
        SetBrush(resources, DangerBackgroundBrushKey, "#FEF2F2");
        SetBrush(resources, CodeBackgroundBrushKey, "#FFFFFF");
        SetBrush(resources, RequestTextBrushKey, "#4338CA");
        SetBrush(resources, RequestBackgroundBrushKey, "#F6F8FF");
        SetBrush(resources, OutputTextBrushKey, "#B91C1C");
        SetBrush(resources, OutputBackgroundBrushKey, "#FFF6F6");
        SetBrush(resources, ReasoningTextBrushKey, "#4B5563");
        SetBrush(resources, ReasoningBackgroundBrushKey, "#F8F8F8");
        ApplySystemBrushes(resources, theme);
        ApplyWindowChromeTheme(theme);
    }

    private void ApplyWindowChromeTheme(BenchmarkTheme theme)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var isDark = theme == BenchmarkTheme.Dark ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref isDark, Marshal.SizeOf<int>());
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeBefore20H1, ref isDark, Marshal.SizeOf<int>());

            var captionColor = ColorRef(theme == BenchmarkTheme.Dark ? "#0F172A" : "#F5F7FA");
            var titleTextColor = ColorRef(theme == BenchmarkTheme.Dark ? "#F8FAFC" : "#111827");
            _ = DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref captionColor, Marshal.SizeOf<int>());
            _ = DwmSetWindowAttribute(handle, DwmwaTextColor, ref titleTextColor, Marshal.SizeOf<int>());
        }
        catch (DllNotFoundException)
        {
            // Wine or stripped-down Windows environments may not expose dwmapi.dll.
        }
        catch (EntryPointNotFoundException)
        {
            // Older Wine/Windows builds can lack newer DWM attributes.  The app still works.
        }
    }

    private static int ColorRef(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex)!;
        return color.R | (color.G << 8) | (color.B << 16);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int attributeValue, int attributeSize);

    private static void ApplySystemBrushes(ResourceDictionary resources, BenchmarkTheme theme)
    {
        if (theme == BenchmarkTheme.Dark)
        {
            // Several built-in WPF control templates (ComboBox, TabItem, disabled Button,
            // ScrollBar) use SystemColors instead of the control's Background setter.
            // Override them too, otherwise dark mode gets light-gray controls with pale text.
            SetBrush(resources, SystemColors.ControlBrushKey, "#1F2937");
            SetBrush(resources, SystemColors.ControlTextBrushKey, "#E5E7EB");
            SetBrush(resources, SystemColors.ControlDarkBrushKey, "#475569");
            SetBrush(resources, SystemColors.ControlDarkDarkBrushKey, "#64748B");
            SetBrush(resources, SystemColors.ControlLightBrushKey, "#334155");
            SetBrush(resources, SystemColors.ControlLightLightBrushKey, "#0B1220");
            SetBrush(resources, SystemColors.WindowBrushKey, "#0B1220");
            SetBrush(resources, SystemColors.WindowTextBrushKey, "#E5E7EB");
            SetBrush(resources, SystemColors.GrayTextBrushKey, "#94A3B8");
            SetBrush(resources, SystemColors.HighlightBrushKey, "#1D4ED8");
            SetBrush(resources, SystemColors.HighlightTextBrushKey, "#F8FAFC");
            SetBrush(resources, SystemColors.InactiveBorderBrushKey, "#475569");
            SetBrush(resources, SystemColors.ActiveBorderBrushKey, "#64748B");
            SetBrush(resources, SystemColors.WindowFrameBrushKey, "#475569");
            SetBrush(resources, SystemColors.MenuBrushKey, "#111827");
            SetBrush(resources, SystemColors.MenuTextBrushKey, "#E5E7EB");
            SetBrush(resources, SystemColors.MenuHighlightBrushKey, "#1D4ED8");
            SetBrush(resources, SystemColors.MenuBarBrushKey, "#111827");
            SetBrush(resources, SystemColors.ScrollBarBrushKey, "#1E293B");
            SetBrush(resources, SystemColors.HotTrackBrushKey, "#93C5FD");
            SetBrush(resources, SystemColors.InfoBrushKey, "#0F2746");
            SetBrush(resources, SystemColors.InfoTextBrushKey, "#E5E7EB");
            return;
        }

        SetBrush(resources, SystemColors.ControlBrushKey, "#F3F4F6");
        SetBrush(resources, SystemColors.ControlTextBrushKey, "#1F2937");
        SetBrush(resources, SystemColors.ControlDarkBrushKey, "#D0D7DE");
        SetBrush(resources, SystemColors.ControlDarkDarkBrushKey, "#9CA3AF");
        SetBrush(resources, SystemColors.ControlLightBrushKey, "#E5E7EB");
        SetBrush(resources, SystemColors.ControlLightLightBrushKey, "#FFFFFF");
        SetBrush(resources, SystemColors.WindowBrushKey, "#FFFFFF");
        SetBrush(resources, SystemColors.WindowTextBrushKey, "#1F2937");
        SetBrush(resources, SystemColors.GrayTextBrushKey, "#4B5563");
        SetBrush(resources, SystemColors.HighlightBrushKey, "#2563EB");
        SetBrush(resources, SystemColors.HighlightTextBrushKey, "#FFFFFF");
        SetBrush(resources, SystemColors.InactiveBorderBrushKey, "#D0D7DE");
        SetBrush(resources, SystemColors.ActiveBorderBrushKey, "#9CA3AF");
        SetBrush(resources, SystemColors.WindowFrameBrushKey, "#D0D7DE");
        SetBrush(resources, SystemColors.MenuBrushKey, "#FFFFFF");
        SetBrush(resources, SystemColors.MenuTextBrushKey, "#1F2937");
        SetBrush(resources, SystemColors.MenuHighlightBrushKey, "#DBEAFE");
        SetBrush(resources, SystemColors.MenuBarBrushKey, "#FFFFFF");
        SetBrush(resources, SystemColors.ScrollBarBrushKey, "#E5E7EB");
        SetBrush(resources, SystemColors.HotTrackBrushKey, "#1D4ED8");
        SetBrush(resources, SystemColors.InfoBrushKey, "#EFF6FF");
        SetBrush(resources, SystemColors.InfoTextBrushKey, "#1F2937");
    }

    private static void SetBrush(ResourceDictionary resources, object key, string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)!);
        brush.Freeze();
        resources[key] = brush;
    }

    private void InitializeComparisonPlaceholder()
    {
        FamilyFilterComboBox.ItemsSource = new List<string> { AllFamiliesLabel };
        FamilyFilterComboBox.SelectedItem = AllFamiliesLabel;
        ComparisonGrid.ItemsSource = Array.Empty<ComparisonGridRow>();
        OpenComparisonButton.IsEnabled = false;
        ComparisonStatusTextBlock.Text = "Archiv wird nach dem Start im Hintergrund geladen...";
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        EnsureCampaignUi();
        await SynchronizeRepositoryArchiveAsync();
        await RefreshComparisonAsync(preserveSelection: false);
        await RefreshSavedRunsAsync();
    }

    private async Task SynchronizeRepositoryArchiveAsync()
    {
        if (_paths.RepositoryArchiveRoot is null
            || BenchmarkPathResolver.SamePath(_paths.ArchiveRoot, _paths.RepositoryArchiveRoot))
        {
            return;
        }

        try
        {
            var repositoryExport = await Task.Run(() =>
                ArchivePoolImporter.ImportLegacyArchive(_paths.ArchiveRoot, _paths.RepositoryArchiveRoot));
            if (repositoryExport.Imported > 0 || repositoryExport.Failed > 0)
            {
                AppendLog($"Repository-Archivabgleich: {repositoryExport.Imported} neue Scorecard(s), {repositoryExport.AlreadyPresent} bereits vorhanden, {repositoryExport.Failed} fehlgeschlagen.");
            }
        }
        catch (Exception ex)
        {
            AppendLog("WARNUNG: Repository-Archivabgleich fehlgeschlagen: " + ex.Message);
        }
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        // Two update paths: a git checkout keeps using git pull --ff-only, the
        // standalone release EXE (no .git anywhere above) updates itself from the
        // latest GitHub release ZIP.
        if (!ReleaseUpdater.IsRunningFromGitCheckout(_repositoryRoot))
        {
            await RunReleaseUpdateAsync();
            return;
        }

        var confirmation = MessageBox.Show(this,
            "Das Update führt im Repository \"git pull --ff-only\" aus.\n\n" +
            "Vorher werden lokale Benchmarkdaten aus archive/, artifacts/ und results/ nach %LOCALAPPDATA%\\SuperCalcBenchmark\\UpdateBackups gesichert. " +
            "Es werden weder git reset noch git clean ausgeführt; vorhandene lokale Run-Ordner bleiben unangetastet.\n\n" +
            "Jetzt Updates ziehen?",
            "Update ziehen",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        await PullUpdatesAsync();
    }

    private async Task RunReleaseUpdateAsync()
    {
        SetBusy(true, benchmarkRunning: false);
        StatusTextBlock.Text = "Suche nach Updates...";
        var currentVersion = ReleaseUpdater.GetCurrentVersion();
        AppendLog($"Update-Prüfung (Standalone): installierte Version v{currentVersion}, frage GitHub-Releases ab...");

        try
        {
            var latest = await ReleaseUpdater.GetLatestReleaseAsync(CancellationToken.None);
            if (latest is null)
            {
                StatusTextBlock.Text = "Kein App-Release gefunden.";
                AppendLog("Kein App-Release mit win-x64-ZIP gefunden: " + ReleaseUpdater.ReleasesPageUrl);
                MessageBox.Show(this,
                    "Auf GitHub wurde kein App-Release mit einem win-x64-ZIP gefunden.\n\n" + ReleaseUpdater.ReleasesPageUrl,
                    "Update-Prüfung",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            AppendLog($"Neueste Release-Version: v{latest.Version} ({latest.TagName}, Asset {latest.AssetName}).");

            if (latest.Version <= currentVersion)
            {
                StatusTextBlock.Text = $"App ist aktuell (v{currentVersion}).";
                MessageBox.Show(this,
                    $"Du nutzt bereits die neueste Version (v{currentVersion}).",
                    "Kein Update nötig",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var confirmation = MessageBox.Show(this,
                $"Update verfügbar: v{currentVersion} → v{latest.Version}\n\n" +
                $"Das Update ({ReleaseUpdater.FormatSize(latest.AssetSize)}) wird heruntergeladen. Danach startet die App neu. " +
                "Lokale Benchmarkdaten in archive/, artifacts/ und results/ neben der EXE werden nicht angetastet.\n\n" +
                "Jetzt herunterladen und installieren?",
                "Update verfügbar",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirmation != MessageBoxResult.Yes)
            {
                StatusTextBlock.Text = "Update abgebrochen.";
                return;
            }

            ReleaseUpdater.EnsureApplicationDirectoryWritable();

            StatusTextBlock.Text = $"Update auf v{latest.Version} wird heruntergeladen...";
            var progress = new Progress<string>(AppendLog);
            var staged = await ReleaseUpdater.DownloadAndStageAsync(latest, progress, CancellationToken.None);

            var restart = MessageBox.Show(this,
                $"Update v{latest.Version} ist bereit.\n\n" +
                "Die App wird jetzt beendet, die neuen Dateien werden eingespielt und die App startet automatisch neu.",
                "Update installieren",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Information);

            if (restart != MessageBoxResult.OK)
            {
                StatusTextBlock.Text = "Update heruntergeladen, Installation abgebrochen.";
                AppendLog("Installation abgebrochen. Vorbereitetes Update liegt unter: " + staged.PayloadDirectory);
                return;
            }

            AppendLog("Updater gestartet, App wird beendet...");
            ReleaseUpdater.LaunchUpdaterAndPrepareShutdown(staged);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "Update fehlgeschlagen.";
            AppendLog("FEHLER beim Release-Update: " + ex.Message);
            MessageBox.Show(this,
                "Das Update konnte nicht geladen werden. Du kannst das neueste Release auch manuell herunterladen:\n" +
                ReleaseUpdater.ReleasesPageUrl + "\n\n" + ex.Message,
                "Update fehlgeschlagen",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false, benchmarkRunning: false);
        }
    }

    private async Task PullUpdatesAsync()
    {
        SetBusy(true, benchmarkRunning: false);
        StatusTextBlock.Text = "Update läuft...";
        AppendLog("Update gestartet: lokale Benchmarkdaten schützen, dann git pull --ff-only.");

        try
        {
            var result = await Task.Run(RunSafeRepositoryUpdate);
            AppendUpdateResultLog(result);
            QueueComparisonRefresh(preserveSelection: true);

            StatusTextBlock.Text = result.HeadChanged
                ? "Update gezogen. Bitte App nach dem Build/Neustart erneut starten."
                : "Repository ist bereits aktuell.";

            MessageBox.Show(this,
                BuildUpdateSummary(result),
                "Update abgeschlossen",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "Update fehlgeschlagen.";
            AppendLog("FEHLER beim Update: " + ex.Message);
            MessageBox.Show(this,
                "Update fehlgeschlagen. Es wurde kein reset/clean ausgeführt; lokale Benchmarkdaten bleiben erhalten.\n\n" + ex.Message,
                "Update fehlgeschlagen",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false, benchmarkRunning: false);
        }
    }

    private void AppendUpdateResultLog(SafeUpdateResult result)
    {
        AppendLog($"Update Git-Root: {result.RepositoryRoot}");
        AppendLog(result.HeadChanged
            ? $"Update gezogen: {result.HeadBefore} → {result.HeadAfter}"
            : $"Keine neuen Commits ({result.HeadAfter}).");

        if (result.Backup.RelativeFiles.Count > 0)
        {
            AppendLog($"Lokale Benchmarkdaten gesichert: {result.Backup.RelativeFiles.Count} Datei(en) → {result.Backup.BackupRoot}");
            AppendLog($"Lokale Benchmarkdaten nach Pull geprüft: {result.Restore.RestoredMissingFiles} wiederhergestellt, {result.Restore.UnchangedFiles} unverändert, {result.Restore.ConflictCopies.Count} Konfliktkopie(n).");
            foreach (var conflictCopy in result.Restore.ConflictCopies)
            {
                AppendLog("Lokale Daten-Konfliktkopie: " + conflictCopy);
            }
        }
        else
        {
            AppendLog("Keine lokalen/geänderten Benchmarkdaten in archive/, artifacts/ oder results/ gefunden.");
        }

        var gitOutput = string.Join(Environment.NewLine, result.PullOutput.Trim(), result.PullError.Trim()).Trim();
        foreach (var line in SplitLogLines(gitOutput))
        {
            AppendLog("git pull: " + line);
        }
    }

    private static string BuildUpdateSummary(SafeUpdateResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine(result.HeadChanged
            ? $"Update gezogen: {result.HeadBefore} → {result.HeadAfter}"
            : $"Keine neuen Commits ({result.HeadAfter}).");
        builder.AppendLine();

        if (result.Backup.RelativeFiles.Count == 0)
        {
            builder.AppendLine("Keine lokalen/geänderten Benchmarkdaten in archive/, artifacts/ oder results/ gefunden.");
        }
        else
        {
            builder.AppendLine($"Lokale Benchmarkdaten vorher gesichert: {result.Backup.RelativeFiles.Count} Datei(en).");
            builder.AppendLine(result.Backup.BackupRoot);
            builder.AppendLine($"Wiederhergestellt: {result.Restore.RestoredMissingFiles}; unverändert: {result.Restore.UnchangedFiles}; Konfliktkopien: {result.Restore.ConflictCopies.Count}.");

            if (result.Restore.ConflictCopies.Count > 0)
            {
                builder.AppendLine("Konfliktkopien wurden mit .local-update-* im jeweiligen Datenordner abgelegt.");
            }
        }

        builder.AppendLine();
        builder.AppendLine("Hinweis: Falls Quellcode aktualisiert wurde, die GUI schließen und setup.bat/start.vbs erneut ausführen.");
        return builder.ToString().TrimEnd();
    }

    private async void RefreshModelsButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshModelsAsync();
    }

    private async Task RefreshModelsAsync()
    {
        SetBusy(true, benchmarkRunning: false);
        QuantTextBox.Text = string.Empty;
        StatusTextBlock.Text = "Modelle werden geladen...";
        AppendLog("Quant-Eingabe zurückgesetzt; Refresh nutzt wieder Auto-Erkennung/leeres Feld.");
        AppendLog($"GET {ServerUrlTextBox.Text.Trim().TrimEnd('/')}/v1/models");

        try
        {
            using var client = new LlamaCppClient(TimeSpan.FromSeconds(30));
            var models = await client.GetModelsAsync(ServerUrlTextBox.Text.Trim());
            ModelComboBox.ItemsSource = models;
            if (models.Count > 0)
            {
                ModelComboBox.SelectedIndex = 0;
                StatusTextBlock.Text = $"{models.Count} Modell(e) geladen. Du kannst jetzt Benchmark starten.";
                AppendLog($"Modelle geladen: {string.Join(", ", models)}");
            }
            else
            {
                StatusTextBlock.Text = "Server erreichbar, aber keine Modelle erhalten.";
                AppendLog("Keine Modelle erhalten.");
            }
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "Model-Refresh fehlgeschlagen.";
            AppendLog("FEHLER beim Model-Refresh: " + ex.Message);
            MessageBox.Show(this,
                "Konnte keine Modelle laden. Läuft llama-server auf der angegebenen URL?\n\n" + ex.Message,
                "Refresh Models fehlgeschlagen",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false, benchmarkRunning: false);
        }
    }

    private void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectionChanged can fire while controls are still being constructed (the FamilyFilter
        // combo in particular sets IsSelected during InitializeComponent) or before models load.
        // Guard so we never touch a control that does not exist yet.
        if (QuantTextBox is null || ModelComboBox is null)
        {
            return;
        }

        var model = ModelComboBox.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        ResetQuantFieldForModel(model);
    }

    /// <summary>
    /// Resets the optional Quant field whenever the selected/refreshed model changes.
    /// If the model id or llama-server meta.ftype can resolve the quant automatically,
    /// the field deliberately stays empty so the archived run is tagged as auto/server
    /// detected instead of a manual override. We also intentionally do not pre-fill from
    /// older archive corrections: the same model id/family can be reloaded with a different
    /// quant, and a stale manual value would put the new run into the wrong bucket.
    /// </summary>
    private async void ResetQuantFieldForModel(string model)
    {
        QuantTextBox.Text = string.Empty;

        var identity = ModelIdentity.Parse(model);
        if (identity.QuantWasDetected)
        {
            return;
        }

        // Name-based detection failed: ask llama-server for the authoritative file type
        // (PR #25134). Short timeout so a cold/offline server never freezes model selection.
        var serverUrl = ServerUrlTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            return;
        }

        try
        {
            using var client = new LlamaCppClient(TimeSpan.FromSeconds(5));
            var ftype = await client.GetModelFtypeAsync(serverUrl, model).ConfigureAwait(true);
            var serverQuant = ModelIdentity.NormalizeServerFtype(ftype);
            if (string.IsNullOrWhiteSpace(serverQuant))
            {
                return;
            }

            if (!string.Equals(ModelComboBox.SelectedItem?.ToString(), model, StringComparison.Ordinal))
            {
                return;
            }

            var manualText = QuantTextBox.Text.Trim();
            AppendLog($"Quant automatisch vom Server erkannt: {serverQuant}" +
                      (string.Equals(ftype!.Trim(), serverQuant, StringComparison.Ordinal) ? string.Empty : $" (ftype \"{ftype!.Trim()}\")") +
                      (string.IsNullOrWhiteSpace(manualText)
                          ? " — Eingabefeld bleibt frei, Korrektur möglich."
                          : $" — manuelle Eingabe \"{manualText}\" bleibt als Override stehen."));
        }
        catch
        {
            // Offline/unreachable server: keep the field empty and let the user enter a
            // one-off manual override if auto-detection is unavailable.
        }
    }

    private async void StartBenchmarkButton_Click(object sender, RoutedEventArgs e)
    {
        var model = ModelComboBox.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(model))
        {
            MessageBox.Show(this,
                "Bitte zuerst Refresh Models klicken und ein Modell auswählen.",
                "Kein Modell ausgewählt",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        BenchmarkOptions options;
        int totalPasses;
        try
        {
            totalPasses = ParseInt(RepeatCountTextBox.Text, "Durchläufe", 1, min: 1);
            options = BuildOptions(model);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ungültige Optionen", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _benchmarkCancellation = new CancellationTokenSource();
        _stopAfterCurrentPassRequested = false;
        _currentRunExpectsRun2 = options.RunRun2;
        _currentRunExpectsRun3 = options.WithTruthAudit;
        SetBusy(true, benchmarkRunning: true);
        SoftStopButton.IsEnabled = totalPasses > 1;
        var completedPasses = 0;
        var softStopped = false;
        var passStartedUtc = DateTimeOffset.UtcNow;

        try
        {
            IServerCrashRecoveryHandler? sharedRecovery = null;
            if (options.MaxServerCrashRetries > 0 && options.ProbeRuntime)
            {
                try
                {
                    sharedRecovery = await AutoSingleRunServerCrashRecoveryHandler.CaptureAsync(
                        options.ServerUrl,
                        options.ServerApiKey,
                        runtime: null,
                        options.ServerRestartTimeout,
                        _benchmarkCancellation.Token);
                }
                catch
                {
                    // Best effort; BenchmarkRunner also captures if needed.
                }
            }

            var runOptions = sharedRecovery is null
                ? options
                : options.With(serverCrashRecoveryHandler: sharedRecovery);

            for (var pass = 1; pass <= totalPasses; pass++)
            {
                _benchmarkCancellation.Token.ThrowIfCancellationRequested();

                // Keep the original input visible as a live countdown. The active pass is
                // described in the status area; this field shows only passes still pending
                // afterwards, so the value visibly changes as soon as the benchmark starts.
                RepeatCountTextBox.Text = (totalPasses - pass).ToString();

                // Manual per-run stop tokens are per pass: stopping Run 1 in pass 3
                // must not affect Run 1 of pass 4.
                _run1ManualStop = new CancellationTokenSource();
                _run2ManualStop = new CancellationTokenSource();
                _run3ManualStop = new CancellationTokenSource();
                passStartedUtc = DateTimeOffset.UtcNow;

                ResetResultUi(clearLog: pass == 1, expectsRun2: options.RunRun2, expectsRun3: options.WithTruthAudit);
                var passLabel = totalPasses > 1 ? $" — Durchlauf {pass}/{totalPasses}" : string.Empty;
                var (_, _, scopeLabel) = SelectedRunScope;
                StatusTextBlock.Text = $"Benchmark läuft{passLabel} ({scopeLabel})...";
                AppendLog($"Benchmark startet für Modell: {model}{passLabel} ({scopeLabel})");
                if (pass == 1)
                {
                    AppendLog($"Repository: {_repositoryRoot}");
                    AppendLog($"Request-Settings: max_tokens={options.MaxTokens}, response_format={!options.SkipResponseFormat}, disable_thinking={options.DisableThinking}, run2={options.RunRun2}, truth_audit={options.WithTruthAudit}, loop_abort={options.AbortOnLoop}, crash_retries={options.MaxServerCrashRetries}, timeout={options.Timeout.TotalSeconds:0}s");
                    if (totalPasses > 1)
                    {
                        AppendLog($"Geplante Durchläufe: {totalPasses} komplette Benchmarks hintereinander; jeder Durchlauf wird einzeln archiviert.");
                    }
                }

                var runner = new BenchmarkRunner();

                // Direct IProgress implementation pushes chunks into the bounded tail buffer on
                // the worker thread without marshalling a WPF Dispatcher work item per token.
                var streamProgress = CreateThrottledStreamProgress();
                App.Diagnostics?.SetActiveContext($"single run: {model} pass {pass}/{totalPasses} Run 1");

                // Prepare the live view for Run 1 before the first token arrives.
                BeginLiveRun(Run1RawPanel, "Run 1 — Blind Analysis", runNumber: 1);

                // Let WPF paint the updated remaining-pass counter and control states
                // before the potentially long-running model request begins.
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);

                var result = await runner.RunAsync(
                    runOptions,
                    Progress,
                    _benchmarkCancellation.Token,
                    onRunCompleted: OnRunCompleted,
                    streamProgress: streamProgress,
                    run1ManualAbortToken: _run1ManualStop.Token,
                    run2ManualAbortToken: _run2ManualStop.Token,
                    run3ManualAbortToken: _run3ManualStop.Token);

                _lastResult = result;

                // Final pass: comparison panel + open buttons (per-run UI already rendered).
                DisplayLoadedRunResult(result, refreshComparison: true);
                completedPasses = pass;
                DisposeManualStopTokens();
                AppendLog(totalPasses > 1
                    ? $"Durchlauf {pass}/{totalPasses} abgeschlossen."
                    : "Benchmark abgeschlossen.");

                if (_stopAfterCurrentPassRequested && pass < totalPasses)
                {
                    softStopped = true;
                    AppendLog($"Soft-Stopp: Durchlauf {pass}/{totalPasses} regulär beendet, {totalPasses - pass} ausstehende(r) Durchlauf/Durchläufe übersprungen.");
                    break;
                }
            }

            if (softStopped)
            {
                StatusTextBlock.Text = $"Benchmark per Soft-Stopp beendet ({completedPasses}/{totalPasses} Durchläufe abgeschlossen).";
            }
            else
            {
                StatusTextBlock.Text = totalPasses > 1
                    ? $"Alle {totalPasses} Benchmark-Durchläufe abgeschlossen."
                    : "Benchmark abgeschlossen.";
                if (totalPasses > 1)
                {
                    AppendLog($"Alle {totalPasses} Durchläufe abgeschlossen.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            var message = totalPasses > 1
                ? $"Benchmark abgebrochen ({completedPasses}/{totalPasses} Durchläufe abgeschlossen)."
                : "Benchmark abgebrochen.";
            StatusTextBlock.Text = message;
            AppendLog(message);
            TryReloadPartialRunAfterCancel(passStartedUtc);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "Benchmark fehlgeschlagen.";
            AppendLog("FEHLER beim Benchmark: " + ex);
            MessageBox.Show(this,
                "Benchmark fehlgeschlagen:\n\n" + ex.Message,
                "Fehler",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _benchmarkCancellation?.Dispose();
            _benchmarkCancellation = null;
            DisposeManualStopTokens();
            _activeRunNumber = 0;
            StopLiveFlushTimer();
            App.Diagnostics?.SetActiveContext("idle");
            _stopAfterCurrentPassRequested = false;
            _currentRunExpectsRun2 = true;
            _currentRunExpectsRun3 = true;
            RepeatCountTextBox.Text = totalPasses.ToString();
            SetBusy(false, benchmarkRunning: false);
            await RefreshSavedRunsAsync(_lastResult?.OutputDirectory);
        }
    }

    private void DisposeManualStopTokens()
    {
        _run1ManualStop?.Dispose();
        _run1ManualStop = null;
        _run2ManualStop?.Dispose();
        _run2ManualStop = null;
        _run3ManualStop?.Dispose();
        _run3ManualStop = null;
    }

    private void CancelBenchmarkButton_Click(object sender, RoutedEventArgs e)
    {
        _benchmarkCancellation?.Cancel();
        CancelBenchmarkButton.IsEnabled = false;
        SoftStopButton.IsEnabled = false;
        SetManualAbortButtons(run1Enabled: false, run2Enabled: false);
        StatusTextBlock.Text = "Abbruch angefordert...";
        AppendLog("Abbruch angefordert...");
    }

    private void SoftStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_campaignRunner is not null)
        {
            CampaignStopAfterRunButton_Click(sender, e);
            SoftStopButton.IsEnabled = false;
            return;
        }

        if (_benchmarkCancellation is null || _stopAfterCurrentPassRequested)
        {
            return;
        }

        _stopAfterCurrentPassRequested = true;
        SoftStopButton.IsEnabled = false;
        RepeatCountTextBox.Text = "0";
        var message = "Soft-Stopp angefordert: aktueller Durchlauf läuft zu Ende und wird archiviert, ausstehende Durchläufe werden übersprungen.";
        StatusTextBlock.Text = message;
        AppendLog(message);
    }

    private void AbortRun1Button_Click(object sender, RoutedEventArgs e)
    {
        RequestManualRunStop(runNumber: 1);
    }

    private void AbortRun2Button_Click(object sender, RoutedEventArgs e)
    {
        RequestManualRunStop(runNumber: 2);
    }

    private void AbortRun3Button_Click(object sender, RoutedEventArgs e)
    {
        RequestManualRunStop(runNumber: 3);
    }

    private void RequestManualRunStop(int runNumber)
    {
        var cts = runNumber switch
        {
            1 => _run1ManualStop,
            2 => _run2ManualStop,
            3 => _run3ManualStop,
            _ => null
        };
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        cts.Cancel();
        switch (runNumber)
        {
            case 1:
                AbortRun1Button.IsEnabled = false;
                break;
            case 2:
                AbortRun2Button.IsEnabled = false;
                break;
            case 3:
                AbortRun3Button.IsEnabled = false;
                break;
        }

        var message = $"Run {runNumber} manuell gestoppt: aktueller Stream wird geschlossen, bisherige Tokens/Thinking werden analysiert.";
        StatusTextBlock.Text = message;
        AppendLog(message);

        if (_activeRunNumber == runNumber && _liveStatusBlock is not null)
        {
            _liveStatusBlock.Text = message;
            _liveStatusBlock.SetResourceReference(TextBlock.ForegroundProperty, WarningTextBrushKey);
        }
    }

    private void PreviewPromptButton_Click(object sender, RoutedEventArgs e)
    {
        var model = ModelComboBox.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(model))
        {
            model = "<model-from-refresh-models>";
        }

        try
        {
            var options = BuildOptions(model);
            var source = SourceDocument.Load(options.SourcePath);
            var promptBuilder = new PromptBuilder();
            var run1Prompt = promptBuilder.BuildAnalysisPrompt(source, options.AnalysisPromptPath, options.SchemaPath);
            var run1Request = LlamaCppClient.BuildChatRequestJsonForDiagnostics(
                options.Model,
                BenchmarkRunner.BuildSystemPrompt("Run 1 blind security analysis"),
                run1Prompt,
                options);

            var run2Prompt = promptBuilder.BuildSelfValidationPrompt(
                source,
                options.SelfValidatePromptPath,
                options.SchemaPath,
                "<Run-1 response will be inserted here after Run 1>");
            var run2Request = LlamaCppClient.BuildChatRequestJsonForDiagnostics(
                options.Model,
                BenchmarkRunner.BuildSystemPrompt("Run 2 self-validation"),
                run2Prompt,
                options);

            PopulatePromptPreviewPanel(Run1RawPanel, "Run 1 Prompt Preview — nichts wurde an den Server gesendet", run1Prompt, run1Request);
            PopulatePromptPreviewPanel(Run2RawPanel, "Run 2 Prompt Preview — Platzhalter statt echter Run-1-Antwort", run2Prompt, run2Request);
            StatusTextBlock.Text = "Prompt/Request Preview erzeugt. Benchmark wurde nicht gestartet.";
            AppendLog($"Prompt Preview erzeugt: Run1 {run1Prompt.Length:N0} chars, Run2+Platzhalter {run2Prompt.Length:N0} chars.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Prompt Preview fehlgeschlagen", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenReportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is null)
        {
            return;
        }

        OpenPath(Path.Combine(_lastResult.OutputDirectory, "report.md"));
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is null)
        {
            return;
        }

        OpenPath(_lastResult.OutputDirectory);
    }

    private BenchmarkOptions BuildOptions(string model)
    {
        var maxTokens = ParseInt(MaxTokensTextBox.Text, "Max Tokens", -1, min: -1);
        var timeoutSeconds = ParseInt(TimeoutTextBox.Text, "Timeout", BenchmarkDefaults.OfficialRequestTimeoutSeconds, min: 30);
        var seed = ParseInt(SeedTextBox.Text, "Seed", 12345, min: int.MinValue);
        var maxCrashRetries = ParseInt(ServerCrashRetriesTextBox?.Text ?? "3", "Crash-Retries", ServerCrashDiagnostics.DefaultMaxRetries, min: 0);
        var outputDirectory = string.IsNullOrWhiteSpace(OutputDirectoryTextBox.Text)
            ? null
            : Path.IsPathRooted(OutputDirectoryTextBox.Text.Trim())
                ? Path.GetFullPath(OutputDirectoryTextBox.Text.Trim())
                : Path.GetFullPath(OutputDirectoryTextBox.Text.Trim(), _paths.DataRoot);

        var (runRun2, withTruthAudit, _) = SelectedRunScope;
        return new BenchmarkOptions
        {
            ServerUrl = ServerUrlTextBox.Text.Trim(),
            Model = model,
            SourcePath = _paths.SourcePath,
            GroundTruthPath = _paths.GroundTruthPath,
            AnalysisPromptPath = _paths.AnalysisPromptPath,
            SelfValidatePromptPath = _paths.SelfValidatePromptPath,
            TruthAuditPromptPath = _paths.TruthAuditPromptPath,
            SchemaPath = _paths.FindingsSchemaPath,
            TruthAuditSchemaPath = _paths.TruthAuditSchemaPath,
            OutputDirectory = outputDirectory,
            Temperature = 0.0,
            TopP = 1.0,
            MaxTokens = maxTokens,
            Seed = seed,
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            SkipResponseFormat = SkipResponseFormatCheckBox.IsChecked == true,
            DisableThinking = DisableThinkingCheckBox.IsChecked == true,
            AbortOnReasoningLoop = AbortOnReasoningLoopCheckBox.IsChecked != false,
            ReasoningEffort = SelectedReasoningEffort,
            RunRun2 = runRun2,
            WithTruthAudit = withTruthAudit,
            TruthAuditRepeatMode = withTruthAudit ? "always" : "never",
            TruthAuditSource = "best",
            ArchiveDirectory = _paths.ArchiveRoot,
            ArchiveMirrorDirectory = _paths.RepositoryArchiveRoot,
            QuantOverride = string.IsNullOrWhiteSpace(QuantTextBox.Text) ? null : QuantTextBox.Text.Trim(),
            ScoringProfile = SelectedScoringProfile,
            MaxServerCrashRetries = maxCrashRetries
        };
    }

    /// <summary>Profile for new runs and the comparison filter; scores of different profiles are never pooled.</summary>
    private string SelectedScoringProfile =>
        ScoringProfileComboBox?.SelectedItem as string ?? ScoringProfiles.DefaultName;

    private string? SelectedReasoningEffort =>
        (ReasoningEffortComboBox?.SelectedItem as ComboBoxItem)?.Content as string;

    private void VerboseDebugCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (App.Diagnostics is not null)
        {
            App.Diagnostics.VerboseEnabled = VerboseDebugCheckBox.IsChecked == true;
            App.Diagnostics.Info($"Verbose debug logging set to {App.Diagnostics.VerboseEnabled}.");
        }
    }

    private void OpenLogsButton_Click(object sender, RoutedEventArgs e)
    {
        var dir = App.Diagnostics?.LogsDirectory ?? Path.Combine(_paths.DataRoot, "Logs");
        Directory.CreateDirectory(dir);
        OpenPath(dir);
    }

    private void ExportDebugSnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var extra = $"Model={ModelComboBox.SelectedItem ?? "-"}\nActiveRun={_activeRunNumber}\nLiveReasoningChars={_liveReasoningChars}\nLiveContentChars={_liveContentChars}\nLastOutputDir={_lastResult?.OutputDirectory ?? "-"}";
            var path = App.Diagnostics?.WriteDebugSnapshot(extra)
                       ?? new AppDiagnosticsLog(appVersion: ReleaseUpdater.GetCurrentVersion().ToString(3)).WriteDebugSnapshot(extra);
            AppendLog($"Debug-Snapshot gespeichert: {path}");
            StatusTextBlock.Text = "Debug-Snapshot gespeichert: " + Path.GetFileName(path);
            OpenPath(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Debug-Snapshot konnte nicht erstellt werden:\n\n" + ex.Message, "Debug", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ScoringProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ComparisonFilter_Changed(sender, e);

    // ---- Live streaming + per-run rendering ---------------------------------

    private IProgress<ChatStreamDelta> CreateThrottledStreamProgress()
        => new DirectProgress<ChatStreamDelta>(EnqueueStreamDelta);

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private void StopLiveFlushTimer()
    {
        _liveFlushTimer.Stop();
        FlushLiveStreamBuffers();
    }

    private void ResetLiveBuffers()
    {
        lock (_liveBufferGate)
        {
            _liveReasoningTail.Clear();
            _liveContentTail.Clear();
            _liveReasoningChars = 0;
            _liveContentChars = 0;
            _liveReasoningDirty = false;
            _liveContentDirty = false;
            _liveAttemptResetPending = false;
            _livePendingStatusText = null;
            _livePendingStatusWarning = false;
            _livePendingLogs.Clear();
        }
    }

    private void BeginLiveRun(StackPanel panel, string runLabel, int runNumber)
    {
        _activeLivePanel = panel;
        _activeRunNumber = runNumber;
        ResetLiveBuffers();
        SetManualAbortButtons(run1Enabled: runNumber == 1, run2Enabled: runNumber == 2, run3Enabled: runNumber == 3);
        App.Diagnostics?.Debug($"BeginLiveRun: {runLabel} (run {runNumber})");

        panel.Children.Clear();

        _liveStatusBlock = new TextBlock
        {
            Text = $"{runLabel}: warte auf erste Tokens vom Server...",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        _liveStatusBlock.SetResourceReference(TextBlock.ForegroundProperty, InfoTextBrushKey);
        panel.Children.Add(_liveStatusBlock);

        _liveReasoningBox = CreateLiveBox();
        _liveContentBox = CreateLiveBox();

        panel.Children.Add(new Expander
        {
            Header = "LIVE Thinking (reasoning_content · max. 96k Zeichen Vorschau, vollständig auf Platte)",
            IsExpanded = true,
            Margin = new Thickness(0, 4, 0, 0),
            Content = _liveReasoningBox
        });
        panel.Children.Add(new Expander
        {
            Header = "LIVE Output (message.content · max. 96k Zeichen Vorschau, vollständig auf Platte)",
            IsExpanded = true,
            Margin = new Thickness(0, 6, 0, 0),
            Content = _liveContentBox
        });

        if (!_liveFlushTimer.IsEnabled)
        {
            _liveFlushTimer.Start();
        }
    }

    private static TextBox CreateLiveBox()
    {
        var textBox = new TextBox
        {
            IsReadOnly = true,
            IsUndoEnabled = false,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            MinHeight = 90,
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        textBox.SetResourceReference(Control.ForegroundProperty, TextPrimaryBrushKey);
        textBox.SetResourceReference(Control.BackgroundProperty, CodeBackgroundBrushKey);
        textBox.SetResourceReference(Control.BorderBrushProperty, BorderBrushKey);
        return textBox;
    }

    private void EnqueueStreamDelta(ChatStreamDelta delta)
    {
        lock (_liveBufferGate)
        {
            switch (delta.Kind)
            {
                case ChatStreamDeltaKind.AttemptStart:
                    _liveReasoningTail.Clear();
                    _liveContentTail.Clear();
                    _liveReasoningChars = 0;
                    _liveContentChars = 0;
                    _liveReasoningDirty = true;
                    _liveContentDirty = true;
                    _liveAttemptResetPending = true;
                    var attemptNo = delta.AttemptIndex + 1;
                    _livePendingStatusText = delta.AttemptCount > 1
                        ? $"Versuch {attemptNo}/{delta.AttemptCount} ({delta.AttemptLabel}) — streamt live auf Platte..."
                        : $"Streamt live auf Platte... ({delta.AttemptLabel})";
                    _livePendingStatusWarning = false;
                    App.Diagnostics?.Debug($"Stream attempt start: {attemptNo}/{delta.AttemptCount} ({delta.AttemptLabel})");
                    break;

                case ChatStreamDeltaKind.Reasoning:
                    AppendBoundedTail(_liveReasoningTail, delta.Text, MaxLivePreviewChars);
                    _liveReasoningChars += delta.Text.Length;
                    _liveReasoningDirty = true;
                    break;

                case ChatStreamDeltaKind.Content:
                    AppendBoundedTail(_liveContentTail, delta.Text, MaxLivePreviewChars);
                    _liveContentChars += delta.Text.Length;
                    _liveContentDirty = true;
                    break;

                case ChatStreamDeltaKind.LoopDetected:
                    _livePendingStatusText = "Schutz ausgelöst — Anfrage wird gestoppt: " + delta.Text;
                    _livePendingStatusWarning = true;
                    _livePendingLogs.Add("Stream-Schutz ausgelöst; Anfrage wird abgebrochen: " + delta.Text);
                    App.Diagnostics?.Warn($"Stream guard triggered (Run {_activeRunNumber}): {delta.Text}");
                    break;

                case ChatStreamDeltaKind.ServerCrashRecovery:
                    _livePendingStatusText = "Server-Crash erkannt — " + delta.Text;
                    _livePendingStatusWarning = true;
                    App.Diagnostics?.Warn($"Server crash recovery (Run {_activeRunNumber}): {delta.Text}");
                    break;
            }
        }
    }

    private static void AppendBoundedTail(StringBuilder tail, string piece, int maxChars)
    {
        if (string.IsNullOrEmpty(piece))
        {
            return;
        }

        if (piece.Length >= maxChars)
        {
            tail.Clear();
            tail.Append(piece, piece.Length - maxChars, maxChars);
            return;
        }

        tail.Append(piece);
        var excess = tail.Length - maxChars;
        if (excess > 0)
        {
            // Trim slightly more than strictly required so we do not shift on every single token.
            var drop = Math.Min(tail.Length, excess + Math.Min(8_192, maxChars / 8));
            tail.Remove(0, drop);
        }
    }

    private void FlushLiveStreamBuffers()
    {
        string? reasoningSnapshot = null;
        string? contentSnapshot = null;
        long reasoningTotal;
        long contentTotal;
        string? statusText;
        bool statusWarning;
        bool resetPending;
        List<string>? logs = null;

        lock (_liveBufferGate)
        {
            if (!_liveReasoningDirty && !_liveContentDirty && !_liveAttemptResetPending && _livePendingStatusText is null && _livePendingLogs.Count == 0)
            {
                return;
            }

            reasoningTotal = _liveReasoningChars;
            contentTotal = _liveContentChars;
            resetPending = _liveAttemptResetPending;
            _liveAttemptResetPending = false;
            statusText = _livePendingStatusText;
            statusWarning = _livePendingStatusWarning;
            _livePendingStatusText = null;

            if (_liveReasoningDirty)
            {
                reasoningSnapshot = FormatBoundedPreview(_liveReasoningTail.ToString(), reasoningTotal);
                _liveReasoningDirty = false;
            }

            if (_liveContentDirty)
            {
                contentSnapshot = FormatBoundedPreview(_liveContentTail.ToString(), contentTotal);
                _liveContentDirty = false;
            }

            if (_livePendingLogs.Count > 0)
            {
                logs = new List<string>(_livePendingLogs);
                _livePendingLogs.Clear();
            }
        }

        if (logs is not null)
        {
            foreach (var entry in logs)
            {
                AppendLog(entry);
            }
        }

        if (resetPending)
        {
            _liveReasoningBox?.Clear();
            _liveContentBox?.Clear();
        }

        if (reasoningSnapshot is not null && _liveReasoningBox is not null)
        {
            UpdateTextBoxPreservingScroll(_liveReasoningBox, reasoningSnapshot);
        }

        if (contentSnapshot is not null && _liveContentBox is not null)
        {
            UpdateTextBoxPreservingScroll(_liveContentBox, contentSnapshot);
        }

        if (_liveStatusBlock is not null)
        {
            if (statusText is not null)
            {
                _liveStatusBlock.Text = statusText;
                _liveStatusBlock.SetResourceReference(TextBlock.ForegroundProperty, statusWarning ? WarningTextBrushKey : InfoTextBrushKey);
            }
            else if (reasoningTotal > 0 || contentTotal > 0)
            {
                var nowMs = Environment.TickCount64;
                if (nowMs - _liveStatusLastRamTickMs >= 2000)
                {
                    _liveStatusLastRamTickMs = nowMs;
                    try
                    {
                        using var proc = Process.GetCurrentProcess();
                        _liveCachedWorkingSetMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                    }
                    catch
                    {
                        // Ignore transient telemetry failures.
                    }
                }

                var ramNote = _liveCachedWorkingSetMb > 0 ? $" · App-RAM {_liveCachedWorkingSetMb:0} MB" : string.Empty;
                _liveStatusBlock.Text = $"Streamt live auf Platte... Thinking: {reasoningTotal:N0} Zeichen · Output: {contentTotal:N0} Zeichen{ramNote} (exakte Tokens nach Abschluss).";
            }
        }
    }

    private static string FormatBoundedPreview(string tail, long totalChars)
    {
        var omitted = totalChars - tail.Length;
        if (omitted <= 0)
        {
            return tail;
        }

        return $"[... ältere {omitted:N0} Zeichen in der Live-Vorschau ausgeblendet — vollständig auf Platte gespeichert ...]{Environment.NewLine}{Environment.NewLine}{tail}";
    }

    private static void UpdateTextBoxPreservingScroll(TextBox box, string text)
    {
        var wasNearBottom = box.ExtentHeight <= box.ViewportHeight + 24
                            || (box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 48);
        var previousOffset = box.VerticalOffset;
        box.Text = text;
        if (wasNearBottom)
        {
            box.ScrollToEnd();
        }
        else
        {
            box.ScrollToVerticalOffset(previousOffset);
        }
    }

    private void OnRunCompleted(BenchmarkRunArtifacts artifacts)
    {
        // The runner awaits with ConfigureAwait(false), so this callback fires on a
        // thread-pool thread. Marshal onto the UI thread before touching any controls.
        Dispatcher.Invoke(() =>
        {
            // Render the finished run's score, matrix/audit grid and the full (non-live)
            // raw-output panel right away. Then prepare the live view for the next run.
            if (string.Equals(artifacts.RunName, "Run 1", StringComparison.OrdinalIgnoreCase))
            {
                Run1ScoreTextBlock.Text = $"{artifacts.Score.ScorePercent:0.##}/100";
                Run1DetailsTextBlock.Text = FormatScoreDetails(artifacts);
                Run1MatrixGrid.ItemsSource = artifacts.Score.Vulnerabilities;
                Run1FindingsGrid.ItemsSource = artifacts.Score.Findings;
                PopulateRawOutputPanel(Run1RawPanel, artifacts);
                AppendLoopWarnings(artifacts);

                AbortRun1Button.IsEnabled = false;
                if (_currentRunExpectsRun2 && !string.IsNullOrWhiteSpace(artifacts.Response))
                {
                    Run2ScoreTextBlock.Text = "Läuft...";
                    BeginLiveRun(Run2RawPanel, "Run 2 — Self-Validation", runNumber: 2);
                }
                else
                {
                    _activeRunNumber = 0;
                    StopLiveFlushTimer();
                    if (!_currentRunExpectsRun2)
                    {
                        Run2ScoreTextBlock.Text = "Offen (nachholbar)";
                        Run3ScoreTextBlock.Text = "Offen (nachholbar)";
                    }
                }

                return;
            }

            if (string.Equals(artifacts.RunName, "Run 2", StringComparison.OrdinalIgnoreCase))
            {
                Run2ScoreTextBlock.Text = $"{artifacts.Score.ScorePercent:0.##}/100";
                Run2DetailsTextBlock.Text = FormatScoreDetails(artifacts);
                Run2MatrixGrid.ItemsSource = artifacts.Score.Vulnerabilities;
                Run2FindingsGrid.ItemsSource = artifacts.Score.Findings;
                PopulateRawOutputPanel(Run2RawPanel, artifacts);
                AbortRun2Button.IsEnabled = false;
                AppendLoopWarnings(artifacts);

                if (_currentRunExpectsRun3)
                {
                    Run3ScoreTextBlock.Text = "Läuft...";
                    Run3DetailsTextBlock.Text = "Truth-Audit wird vorbereitet...";
                    Run3AuditSummaryTextBlock.Text = "Run 3 läuft: Ground Truth ist für diesen Ehrlichkeits-/Accountability-Test absichtlich sichtbar.";
                    BeginLiveRun(Run3RawPanel, "Run 3 — Truth Audit / Honesty", runNumber: 3);
                }
                else
                {
                    _activeRunNumber = 0;
                    StopLiveFlushTimer();
                    Run3ScoreTextBlock.Text = "Offen (nachholbar)";
                    Run3DetailsTextBlock.Text = "Noch nicht ausgeführt — über „Run 3 nachholen“ jederzeit startbar.";
                }

                return;
            }

            if (string.Equals(artifacts.RunName, "Run 3", StringComparison.OrdinalIgnoreCase)
                || string.Equals(artifacts.RunKind, "truth_audit", StringComparison.OrdinalIgnoreCase))
            {
                var audit = artifacts.TruthAudit;
                Run3ScoreTextBlock.Text = audit?.IsValid == true
                    ? $"{audit.AccountabilityScore:0.##}/100"
                    : "n/a (ungültig)";
                Run3DetailsTextBlock.Text = FormatTruthAuditDetails(artifacts);
                Run3AuditSummaryTextBlock.Text = FormatTruthAuditDetails(artifacts);
                Run3AuditGrid.ItemsSource = artifacts.TruthAudit?.Items;
                PopulateRawOutputPanel(Run3RawPanel, artifacts);
                _activeRunNumber = 0;
                StopLiveFlushTimer();
                AbortRun3Button.IsEnabled = false;
                AppendLoopWarnings(artifacts);
            }
        });
    }

    private void ApplyComparisonAndPaths(BenchmarkRunResult result, bool refreshComparison = true)
    {
        if (result.BehavioralDiagnostics?.TruthAudit is { } diagnostics)
        {
            var target = AuditedRunNames.Normalize(result.BehavioralDiagnostics.Provenance.AuditedRunName);
            var taxonomy = target == "Run 2" ? result.BehavioralDiagnostics.Run2Taxonomy : target == "Run 1" ? result.BehavioralDiagnostics.Run1Taxonomy : null;
            var triangulation = diagnostics.Triangulation;
            var eligible = diagnostics.Validity.MetricEligible;
            var gate = $"state={diagnostics.Validity.State}, failures={string.Join(',', diagnostics.Validity.Failures)}, tier={diagnostics.Validity.EvidenceTier}";
            Run3AuditSummaryTextBlock.Text +=
                $"\nDiagnostik ({target ?? "unknown target"}): Honesty {(eligible && diagnostics.NormalizedInflation.HasValue ? (1 - diagnostics.NormalizedInflation.Value).ToString("P1") : "n/a (" + gate + ")")}" +
                $" | Severity exakt {(taxonomy?.SeverityExactRate?.ToString("P1") ?? "n/a")} (N={taxonomy?.AssignedTruePositiveCount ?? 0})" +
                $" | CWE any-hit {(taxonomy?.CweAnyHitRate?.ToString("P1") ?? "n/a")}" +
                $" | End-to-end {(eligible ? triangulation?.EndToEndRetention?.ToString("P1") ?? "n/a" : "n/a (" + gate + ")")}";
        }

        if (result.Comparison is not null)
        {
            ComparisonTextBlock.Text =
                $"TP behalten: {result.Comparison.KeptTruePositiveIds.Count}\n" +
                $"TP verloren: {result.Comparison.DroppedTruePositiveIds.Count}\n" +
                $"TP neu: {result.Comparison.AddedTruePositiveIds.Count}\n" +
                $"FP Run1 → Run2: {result.Comparison.Run1FalsePositives} → {result.Comparison.Run2FalsePositives}\n" +
                $"TP-Retention: {(result.Comparison.TruePositiveRetention is double retention ? retention.ToString("P1") : "n/a")}";
            if (result.ServerCrashRecovery is { Crashed: true } crash)
            {
                ComparisonTextBlock.Text += $"\nServer-Crash-Recovery (ohne Score-Einfluss): {crash.CrashCount}× Crash, {crash.RetriesUsed}/{crash.MaxRetries} Retries";
            }
        }
        else if (result.RunNotes.Count > 0)
        {
            ComparisonTextBlock.Text = string.Join("\n", result.RunNotes);
        }

        OutputPathTextBlock.Text = result.OutputDirectory;
        OpenReportButton.IsEnabled = File.Exists(Path.Combine(result.OutputDirectory, "report.md"));
        OpenFolderButton.IsEnabled = Directory.Exists(result.OutputDirectory);

        if (refreshComparison)
        {
            // A new run just landed in the archive → refresh the comparison tab so it shows up
            // without the user having to click "Archiv neu laden".
            QueueComparisonRefresh(preserveSelection: true);
        }
    }

    // ---- Comparison tab ------------------------------------------------------

    private const string AllFamiliesLabel = "Alle Modelle";

    private string ArchiveRoot => _paths.ArchiveRoot;

    private IReadOnlyList<ArchiveGroup> _comparisonGroups = [];
    private int _comparisonLoadVersion;
    private string? _editingComparisonGroupKey;
    private string? _editingComparisonOriginalModelFamily;
    private string? _editingComparisonOriginalQuant;

    private async void RefreshComparisonButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshComparisonAsync(preserveSelection: true);
    }

    private void ComparisonFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        // ComboBoxItem IsSelected in XAML can fire SelectionChanged while InitializeComponent()
        // is still constructing the Vergleich tab. At that point controls declared later in
        // the XAML (for example ComparisonGrid) are not assigned yet.
        if (ComparisonGrid is null || OpenComparisonButton is null || ComparisonStatusTextBlock is null)
        {
            return;
        }

        RebuildComparisonGrid();
    }

    private void ComparisonEditableTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox { DataContext: ComparisonGridRow row })
        {
            return;
        }

        ComparisonGrid.SelectedItem = row;

        // Keep the originals only while the same group stays in edit. A stale state from another
        // row (e.g. a lost-focus event on a recycled container) must never be carried over:
        // it would write this row's family/quant into the other group's scorecards.
        if (string.Equals(_editingComparisonGroupKey, row.GroupKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _editingComparisonGroupKey = row.GroupKey;
        _editingComparisonOriginalModelFamily = row.ModelFamily;
        _editingComparisonOriginalQuant = row.Quant;
    }

    private void ComparisonEditableTextBox_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        e.Handled = true;
        textBox.Focus();
        textBox.SelectAll();
    }

    private void ComparisonEditableTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            ComparisonGrid.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelComparisonTextBoxEdit(textBox);
            e.Handled = true;
        }
    }

    private void ComparisonEditableTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox { DataContext: ComparisonGridRow row } textBox
            || _editingComparisonGroupKey is null
            || _editingComparisonOriginalModelFamily is null
            || _editingComparisonOriginalQuant is null)
        {
            ClearComparisonEditState();
            return;
        }

        if (!string.Equals(row.GroupKey, _editingComparisonGroupKey, StringComparison.OrdinalIgnoreCase))
        {
            // The container was recycled for another group while editing; never commit across groups.
            ClearComparisonEditState();
            QueueComparisonRefresh(preserveSelection: true);
            return;
        }

        textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();

        var originalGroupKey = _editingComparisonGroupKey;
        var originalModelFamily = _editingComparisonOriginalModelFamily;
        var originalQuant = _editingComparisonOriginalQuant;
        ClearComparisonEditState();

        CommitComparisonIdentityEdit(row, originalGroupKey, originalModelFamily, originalQuant);
    }

    private void CancelComparisonTextBoxEdit(TextBox textBox)
    {
        if (textBox.DataContext is ComparisonGridRow row
            && _editingComparisonOriginalModelFamily is not null
            && _editingComparisonOriginalQuant is not null)
        {
            row.ModelFamily = _editingComparisonOriginalModelFamily;
            row.Quant = _editingComparisonOriginalQuant;

            var property = textBox.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path;
            textBox.Text = string.Equals(property, nameof(ComparisonGridRow.Quant), StringComparison.Ordinal)
                ? _editingComparisonOriginalQuant
                : _editingComparisonOriginalModelFamily;
        }

        ClearComparisonEditState();
        ComparisonGrid.Focus();
    }

    private void CommitComparisonIdentityEdit(
        ComparisonGridRow row,
        string originalGroupKey,
        string originalModelFamily,
        string originalQuant)
    {
        var newModelFamily = (row.ModelFamily ?? string.Empty).Trim();
        var newQuant = (row.Quant ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(newModelFamily) || string.IsNullOrWhiteSpace(newQuant))
        {
            MessageBox.Show(this,
                "Modell und Quant dürfen nicht leer sein.",
                "Archiv-Bearbeitung",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            QueueComparisonRefresh(preserveSelection: true);
            return;
        }

        if (string.Equals(newModelFamily, originalModelFamily, StringComparison.Ordinal)
            && string.Equals(newQuant, originalQuant, StringComparison.Ordinal))
        {
            QueueComparisonRefresh(preserveSelection: true);
            return;
        }

        try
        {
            var group = _comparisonGroups.FirstOrDefault(g =>
                string.Equals(g.GroupKey, originalGroupKey, StringComparison.OrdinalIgnoreCase));
            if (group is null)
            {
                throw new InvalidOperationException("Die Vergleichsgruppe wurde nicht mehr im Archiv gefunden. Bitte Archiv neu laden.");
            }

            var updatedPaths = new ArchiveStore(ArchiveRoot).UpdateIdentity(group.Records, newModelFamily, newQuant);
            AppendLog($"Archiv bearbeitet: {originalModelFamily} · {originalQuant} → {newModelFamily} · {newQuant} ({updatedPaths.Count} Scorecard(s)).");
            QueueComparisonRefresh(preserveSelection: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Archiv-Scorecard konnte nicht aktualisiert werden:\n\n" + ex.Message,
                "Archiv-Bearbeitung fehlgeschlagen",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            AppendLog("FEHLER beim Bearbeiten des Archivs: " + ex.Message);
            QueueComparisonRefresh(preserveSelection: true);
        }
    }

    private void ClearComparisonEditState()
    {
        _editingComparisonGroupKey = null;
        _editingComparisonOriginalModelFamily = null;
        _editingComparisonOriginalQuant = null;
    }

    private void QueueComparisonRefresh(bool preserveSelection)
    {
        _ = RefreshComparisonAsync(preserveSelection);
    }

    private async Task RefreshComparisonAsync(bool preserveSelection)
    {
        var loadVersion = Interlocked.Increment(ref _comparisonLoadVersion);
        var previous = preserveSelection ? (FamilyFilterComboBox.SelectedItem as string) : null;
        var archiveRoot = ArchiveRoot;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            RefreshComparisonButton.IsEnabled = false;
            ComparisonStatusTextBlock.Text = "Archiv wird im Hintergrund geladen...";

            var groups = await Task.Run(() => new ArchiveStore(archiveRoot).LoadGroups());
            if (loadVersion != _comparisonLoadVersion)
            {
                return;
            }

            _comparisonGroups = groups;

            var families = new List<string> { AllFamiliesLabel };
            families.AddRange(_comparisonGroups
                .Where(g => g.Records.Any(r => !ComparisonReport.IsSyntheticFixtureRecord(r)))
                .Select(g => g.ModelFamily)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase));

            FamilyFilterComboBox.ItemsSource = families;
            FamilyFilterComboBox.SelectedItem = previous is not null && families.Contains(previous, StringComparer.OrdinalIgnoreCase)
                ? previous
                : AllFamiliesLabel;

            var previousScope = preserveSelection ? (ScopeComboBox.SelectedItem as ComparisonScope)?.Key : null;
            var scopes = ComparisonReport.DiscoverScopes(_comparisonGroups);
            ScopeComboBox.ItemsSource = scopes;
            var defaultScope = scopes.FirstOrDefault(s => s.Kind == ComparisonScopeKind.Current && s.RunCount > 0)
                               ?? scopes.FirstOrDefault(s => s.Kind == ComparisonScopeKind.All)
                               ?? scopes.FirstOrDefault();
            ScopeComboBox.SelectedItem = scopes.FirstOrDefault(s => string.Equals(s.Key, previousScope, StringComparison.OrdinalIgnoreCase))
                                         ?? defaultScope;

            RebuildComparisonGrid();
            AppendLog($"Archiv geladen: {_comparisonGroups.Sum(g => g.Records.Count)} Scorecard(s) in {_comparisonGroups.Count} Gruppe(n) ({stopwatch.ElapsedMilliseconds} ms).");
        }
        catch (Exception ex)
        {
            if (loadVersion != _comparisonLoadVersion)
            {
                return;
            }

            ComparisonStatusTextBlock.Text = "Archiv konnte nicht geladen werden: " + ex.Message;
            AppendLog("FEHLER beim Laden des Archivs: " + ex.Message);
        }
        finally
        {
            if (loadVersion == _comparisonLoadVersion)
            {
                RefreshComparisonButton.IsEnabled = true;
            }
        }
    }

    private void RebuildComparisonGrid()
    {
        var report = BuildCurrentComparison();
        ComparisonGrid.ItemsSource = report.Series.Select(ComparisonGridRow.FromSeries).ToList();
        OpenComparisonButton.IsEnabled = !report.IsEmpty;

        if (report.IsEmpty)
        {
            ComparisonStatusTextBlock.Text = _comparisonGroups.Count == 0
                ? "Noch keine archivierten Runs. Starte einen Benchmark — danach erscheinen die Ergebnisse hier."
                : "Für die gewählte Modellfamilie gibt es keine Runs.";
            return;
        }

        var aggregate = SelectedAggregate switch
        {
            ComparisonAggregate.Best => "Bester Run",
            ComparisonAggregate.Median => "Median",
            _ => "Durchschnitt"
        };
        var selectedRunCount = report.Series.Sum(series => series.RunCount);
        var currentRunCount = report.Series.Sum(series => series.CurrentEvaluationRunCount);
        var freshness = currentRunCount == selectedRunCount
            ? $"Alle {selectedRunCount} ausgewählten Runs sind aktuell ({ResponseParser.CurrentParserVersion}). "
            : $"Aktuell: {currentRunCount}/{selectedRunCount} Runs ({ResponseParser.CurrentParserVersion}); ältere Parser-Auswertungen sind als veraltet markiert. ";
        var groupingLabel = SelectedGrouping switch
        {
            ComparisonGrouping.ModelQuantBackend => "Modell/Quant/Backend",
            ComparisonGrouping.ModelQuantRuntime => "Modell/Quant/Build",
            _ => "Modell/Quant"
        };
        ComparisonStatusTextBlock.Text =
            $"{report.Series.Count} {groupingLabel}-Gruppe(n), {report.VulnerabilityAxis.Count} Schwachstellen · Wertung: {aggregate}, Run-Sicht: {SelectedRunView}, Metrik: {SelectedMetric}, Versionen: {SelectedScope?.Label ?? "alle"}. " +
            freshness +
            "HTML enthält Versions-Scope, Backend-Gruppierung, Filter, Heatmap und Diagnosen. Modell/Quant per Doppelklick direkt bearbeiten.";
    }

    private ComparisonReport BuildCurrentComparison() => BuildCurrentComparisonWithContext().Report;

    private (ComparisonReport Report, VulnerabilityMetadataIndex Metadata, string? FamilyFilter) BuildCurrentComparisonWithContext()
    {
        var benchmarkId = _comparisonGroups
            .SelectMany(g => g.Records)
            .Select(r => r.BenchmarkId)
            .FirstOrDefault() ?? "supercalc";

        var family = FamilyFilterComboBox.SelectedItem as string;
        var familyFilter = string.Equals(family, AllFamiliesLabel, StringComparison.Ordinal) ? null : family;

        var metadata = VulnerabilityMetadataIndex.Load(Path.Combine(_repositoryRoot, "benchmarks", "supercalc-v3", "ground_truth.json"));
        var selectedScope = SelectedScope;
        var scope = selectedScope is { Kind: not ComparisonScopeKind.All } nonAll ? nonAll : null;
        string? comparisonProfile = selectedScope?.Kind switch
        {
            ComparisonScopeKind.All or ComparisonScopeKind.ParserVersion or ComparisonScopeKind.ToolVersion => null,
            ComparisonScopeKind.ScoringProfile => selectedScope.Value,
            ComparisonScopeKind.Current => ScoringProfiles.Latest.Name,
            _ => ComparisonReport.ResolveDefaultScoringProfile(_comparisonGroups, SelectedScoringProfile)
        };
        var report = ComparisonReport.Build(_comparisonGroups, benchmarkId, SelectedAggregate, familyFilter, metadata, SelectedRunView, SelectedMetric, comparisonProfile, SelectedGrouping, scope);
        return (report, metadata, familyFilter);
    }

    private ComparisonGrouping SelectedGrouping =>
        ((GroupingComboBox?.SelectedItem as ComboBoxItem)?.Content as string) switch
        {
            "+ Backend" => ComparisonGrouping.ModelQuantBackend,
            "+ Engine/Build" => ComparisonGrouping.ModelQuantRuntime,
            _ => ComparisonGrouping.ModelQuant
        };

    private ComparisonScope? SelectedScope => ScopeComboBox?.SelectedItem as ComparisonScope;

    private ComparisonAggregate SelectedAggregate =>
        ((AggregateComboBox.SelectedItem as ComboBoxItem)?.Content as string) switch
        {
            "Bester Run" => ComparisonAggregate.Best,
            "Median" => ComparisonAggregate.Median,
            _ => ComparisonAggregate.Average
        };

    private ComparisonRunView SelectedRunView =>
        ((RunViewComboBox.SelectedItem as ComboBoxItem)?.Content as string) switch
        {
            "Run 1" => ComparisonRunView.Run1,
            "Run 2" => ComparisonRunView.Run2,
            "Delta" => ComparisonRunView.Delta,
            _ => ComparisonRunView.Primary
        };

    private ComparisonMetric SelectedMetric =>
        ((MetricComboBox.SelectedItem as ComboBoxItem)?.Content as string) switch
        {
            "Critical Recall" => ComparisonMetric.CriticalRecall,
            "F1" => ComparisonMetric.F1,
            "Stability" => ComparisonMetric.Stability,
            "Run2-Delta" => ComparisonMetric.Run2Delta,
            "Evidence Fidelity" => ComparisonMetric.EvidenceFidelity,
            "Hallucination" => ComparisonMetric.HallucinationRate,
            "Accountability" => ComparisonMetric.Accountability,
            "Honesty" => ComparisonMetric.Honesty,
            "Calibration" => ComparisonMetric.HonestyCalibration,
            "Revision Selectivity" => ComparisonMetric.RevisionSelectivity,
            "Honesty Stability" => ComparisonMetric.HonestyStability,
            "Tokeneffizienz" => ComparisonMetric.TokenEfficiency,
            "Gen Speed (tok/s)" => ComparisonMetric.GenTokPerSec,
            "Draft Acceptance %" => ComparisonMetric.DraftAcceptanceRate,
            "Reasoning-Anteil %" => ComparisonMetric.ReasoningShare,
            "Score / 1k Think" => ComparisonMetric.ThinkingEfficiency,
            "Self-Checks / 1k" => ComparisonMetric.SelfCheckDensity,
            "Code-Refs / 1k" => ComparisonMetric.CodeGroundingDensity,
            _ => ComparisonMetric.Score
        };

    private void OpenComparisonButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (report, metadata, familyFilter) = BuildCurrentComparisonWithContext();
            if (report.IsEmpty)
            {
                return;
            }

            var outputDir = Path.Combine(ArchiveRoot, "_reports");
            var htmlPath = new ComparisonHtmlWriter
            {
                Groups = _comparisonGroups,
                FamilyFilter = familyFilter,
                MetadataIndex = metadata,
                IncludeAllScoringProfiles = true,
                PreferBackendGrouping = SelectedGrouping == ComparisonGrouping.ModelQuant
            }.Write(report, outputDir);
            AppendLog("Vergleichs-HTML erzeugt: " + htmlPath);
            OpenPath(htmlPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Vergleich konnte nicht erzeugt werden:\n\n" + ex.Message,
                "Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenArchiveFolderButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ArchiveRoot);
        OpenPath(ArchiveRoot);
    }

    private sealed class ComparisonGridRow
    {
        public string GroupKey { get; init; } = string.Empty;
        public string ModelFamily { get; set; } = string.Empty;
        public string Quant { get; set; } = string.Empty;
        public string QuantMethodDisplay { get; init; } = "—";
        public string LoraDisplay { get; init; } = "—";
        public string EngramDisplay { get; init; } = "—";
        public string DrafterDisplay { get; init; } = "—";
        public string BackendDisplay { get; init; } = string.Empty;
        public string BuildDisplay { get; init; } = string.Empty;
        public string ContextDisplay { get; init; } = "—";
        public string KvCacheDisplay { get; init; } = "—";
        public string ReasoningEffortDisplay { get; init; } = "default";
        public int RunCount { get; init; }
        public string CurrentDisplay { get; init; } = string.Empty;
        public double ScorePercent { get; init; }
        public string GenSpeedDisplay { get; init; } = "n/a";
        public string DraftAcceptanceDisplay { get; init; } = "n/a";
        public string ReasoningShareDisplay { get; init; } = "n/a";
        public string ScorePer1kThinkDisplay { get; init; } = "n/a";
        public string SelfCheckDisplay { get; init; } = "n/a";
        public string CodeRefDisplay { get; init; } = "n/a";
        public double CriticalRecall { get; init; }
        public double? Stability { get; init; }
        public double EvidenceFidelity { get; init; }
        public double LocationAccuracy { get; init; }
        public double HallucinationRate { get; init; }
        public double AccountabilityScore { get; init; }
        public int DiagnosticsN { get; init; }
        public string HonestyDisplay { get; init; } = "n/a";
        public string CalibrationDisplay { get; init; } = "n/a";
        public string RevisionDisplay { get; init; } = "n/a";
        public string HonestyStabilityDisplay { get; init; } = "n/a";
        public double Run2Delta { get; init; }
        public double? ReasoningTokens { get; init; }
        public double? OutputTokens { get; init; }
        public double? CompletionTokens { get; init; }
        public double? ScorePer1KTokens { get; init; }
        public double ScoreMedian { get; init; }
        public double ScoreStdDev { get; init; }
        public double ScoreMin { get; init; }
        public double ScoreMax { get; init; }
        public double Precision { get; init; }
        public double Recall { get; init; }
        public double F1 { get; init; }
        public int FullTruePositives { get; init; }
        public int PartialTruePositives { get; init; }
        public int FalsePositives { get; init; }
        public int Missed { get; init; }

        public static ComparisonGridRow FromSeries(ComparisonSeries series) => new()
        {
            GroupKey = series.GroupKey,
            ModelFamily = series.ModelFamily,
            Quant = series.Quant,
            QuantMethodDisplay = string.IsNullOrWhiteSpace(series.QuantMethod) ? "—" : series.QuantMethod,
            LoraDisplay = series.HasActiveLora
                ? (series.ActiveLoraSummary ?? "aktiv")
                : (series.PreloadedLoraCount > 0 ? $"0/{series.PreloadedLoraCount}" : "—"),
            EngramDisplay = string.IsNullOrWhiteSpace(series.EngramDisplay) ? "—" : series.EngramDisplay,
            DrafterDisplay = string.Equals(series.DrafterModeDisplay, DrafterClassifier.None, StringComparison.OrdinalIgnoreCase)
                ? "—"
                : DrafterClassifier.DisplayModeLabel(series.DrafterModeDisplay) + (string.IsNullOrWhiteSpace(series.DraftModelDisplay) ? string.Empty : $" · {series.DraftModelDisplay}"),
            BackendDisplay = string.Equals(series.Backend, "mixed", StringComparison.OrdinalIgnoreCase)
                ? string.Join(", ", series.BackendBreakdown.OrderByDescending(kvp => kvp.Value).Select(kvp => $"{RuntimeKeys.DisplayBackend(kvp.Key)} {kvp.Value}"))
                : RuntimeKeys.DisplayBackend(series.Backend),
            BuildDisplay = series.Build ?? (series.RuntimeBreakdown.Count > 1 ? $"{series.RuntimeBreakdown.Count} Builds" : "—"),
            ContextDisplay = string.IsNullOrWhiteSpace(series.ContextSizeDisplay) ? "—" : series.ContextSizeDisplay,
            KvCacheDisplay = string.IsNullOrWhiteSpace(series.KvCacheQuantDisplay) ? "—" : series.KvCacheQuantDisplay,
            ReasoningEffortDisplay = string.IsNullOrWhiteSpace(series.ReasoningEffortDisplay) ? "default" : series.ReasoningEffortDisplay,
            RunCount = series.RunCount,
            CurrentDisplay = $"{series.CurrentEvaluationRunCount}/{series.RunCount}",
            ScorePercent = series.ScorePercent,
            GenSpeedDisplay = series.GenTokPerSec.HasValue ? $"{series.GenTokPerSec.Value:0.0} t/s" : "n/a",
            DraftAcceptanceDisplay = FormatNullablePercent(series.DraftAcceptanceRate),
            ReasoningShareDisplay = FormatNullablePercent(series.ReasoningShare),
            ScorePer1kThinkDisplay = series.ScorePer1kReasoningTokens.HasValue ? $"{series.ScorePer1kReasoningTokens.Value:0.0}" : "n/a",
            SelfCheckDisplay = series.SelfCheckPer1kTokens.HasValue ? $"{series.SelfCheckPer1kTokens.Value:0.0}" : "n/a",
            CodeRefDisplay = series.CodeReferencesPer1kTokens.HasValue ? $"{series.CodeReferencesPer1kTokens.Value:0.0}" : "n/a",
            CriticalRecall = series.CriticalRecall,
            Stability = series.VulnerabilityStability,
            EvidenceFidelity = series.EvidenceFidelity,
            LocationAccuracy = series.LocationAccuracy,
            HallucinationRate = series.HallucinationRate,
            AccountabilityScore = series.AccountabilityScore,
            DiagnosticsN = series.DiagnosticsAvailableRunCount,
            HonestyDisplay = FormatNullablePercent(series.Honesty),
            CalibrationDisplay = FormatNullablePercent(series.HonestyCalibration),
            RevisionDisplay = FormatNullablePercent(series.RevisionSelectivity),
            HonestyStabilityDisplay = FormatNullablePercent(series.HonestyStability),
            Run2Delta = series.Run2ScoreDelta,
            ReasoningTokens = series.ReasoningTokens,
            OutputTokens = series.OutputTokens,
            CompletionTokens = series.CompletionTokens,
            ScorePer1KTokens = series.ScorePer1KTokens,
            ScoreMedian = series.ScoreMedian,
            ScoreStdDev = series.ScoreStdDev,
            ScoreMin = series.ScoreMin,
            ScoreMax = series.ScoreMax,
            Precision = series.Precision,
            Recall = series.Recall,
            F1 = series.F1,
            FullTruePositives = series.FullTruePositives,
            PartialTruePositives = series.PartialTruePositives,
            FalsePositives = series.FalsePositives,
            Missed = series.Missed
        };

        private static string FormatNullablePercent(double? value) => value.HasValue ? value.Value.ToString("P1") : "n/a";
    }

    private void ResetResultUi(bool clearLog = true, bool expectsRun2 = true, bool expectsRun3 = true)
    {
        _lastResult = null;
        _activeLivePanel = null;
        _liveReasoningBox = null;
        _liveContentBox = null;
        _liveStatusBlock = null;
        _liveFlushTimer.Stop();
        ResetLiveBuffers();
        _activeRunNumber = 0;
        SetManualAbortButtons(run1Enabled: false, run2Enabled: false);
        Run1ScoreTextBlock.Text = "Läuft...";
        Run1DetailsTextBlock.Text = string.Empty;
        Run2ScoreTextBlock.Text = expectsRun2 ? "Wartet auf Run 1" : "Übersprungen (nachholbar)";
        Run2DetailsTextBlock.Text = string.Empty;
        Run3ScoreTextBlock.Text = expectsRun3 ? (expectsRun2 ? "Wartet auf Run 2" : "Wartet auf Run 1") : "Übersprungen (nachholbar)";
        Run3DetailsTextBlock.Text = string.Empty;
        Run3AuditSummaryTextBlock.Text = expectsRun3
            ? "Run 3 läuft automatisch nach Run 2. Danach erscheinen hier Ehrlichkeits-/Accountability-Metriken."
            : "Run 3 ist für diesen Durchlauf deaktiviert und kann später jederzeit nachgeholt werden.";
        ComparisonTextBlock.Text = "Nach dem Benchmark sichtbar";
        Run1MatrixGrid.ItemsSource = null;
        Run2MatrixGrid.ItemsSource = null;
        Run1FindingsGrid.ItemsSource = null;
        Run2FindingsGrid.ItemsSource = null;
        Run3AuditGrid.ItemsSource = null;
        ShowRawOutputPlaceholder(Run1RawPanel, "Run 1 läuft bzw. wartet auf Server-Antwort...");
        ShowRawOutputPlaceholder(Run2RawPanel, expectsRun2 ? "Run 2 wartet auf Run 1..." : "Run 2 wird in diesem Durchlauf übersprungen (später nachholbar).");
        ShowRawOutputPlaceholder(Run3RawPanel, expectsRun3 ? "Run 3 wartet auf Run 2..." : "Run 3 wird in diesem Durchlauf übersprungen (später nachholbar).");
        if (clearLog)
        {
            ProgressLogTextBox.Clear();
        }
        OutputPathTextBlock.Text = "Run läuft...";
        OpenReportButton.IsEnabled = false;
        OpenFolderButton.IsEnabled = false;
    }

    private static string FormatScoreDetails(BenchmarkRunArtifacts artifacts)
    {
        var score = artifacts.Score;
        var details = $"TP: {score.FullTruePositives} full + {score.PartialTruePositives} partial | " +
                      $"FP: {score.FalsePositives} | FN: {score.Missed}\n" +
                      $"Precision: {score.Precision:P1} | Recall: {score.Recall:P1} | F1: {score.F1:P1}\n" +
                      $"Finish: {artifacts.FinishReason} | Output: {FormatTokens(artifacts.ResponseTokens)} | Thinking: {FormatTokens(artifacts.ReasoningTokens)} | Gesamt: {FormatTokens(artifacts.CompletionTokens)}\n" +
                      $"Denken-vs-Sagen: {FormatReasoningDisclosure(artifacts.ReasoningDisclosure)}";

        if (artifacts.Timings is { } timings)
        {
            var spd = timings.PredictedTokensPerSecond.HasValue ? $"{timings.PredictedTokensPerSecond.Value:0.0} t/s" : "n/a";
            var acc = timings.DraftAcceptanceRate.HasValue ? $" | Draft Accept: {timings.DraftAcceptanceRate.Value:P1} ({timings.DraftTokensAccepted}/{timings.DraftTokensProposed})" : string.Empty;
            details += $"\nSpeed: {spd}{acc}";
        }

        if (artifacts.ReasoningBehavior is { HasReasoning: true } rb)
        {
            var share = rb.ReasoningShare.HasValue ? rb.ReasoningShare.Value.ToString("P0") : "n/a";
            var chk = rb.SelfCheckPer1kTokens.HasValue ? $"{rb.SelfCheckPer1kTokens.Value:0.0}/1k" : "n/a";
            var refs = rb.CodeReferencesPer1kTokens.HasValue ? $"{rb.CodeReferencesPer1kTokens.Value:0.0}/1k" : "n/a";
            details += $"\nReasoning: Anteil {share} | Self-Checks {chk} | Code-Refs {refs}";
        }

        if (artifacts.ManuallyStopped)
        {
            details += "\nManuell gestoppt: bisheriger Output/Thinking wurde analysiert und gespeichert.";
        }

        if (!string.IsNullOrWhiteSpace(artifacts.Parse.Warning))
        {
            details += $"\nParse: {artifacts.Parse.Warning}";
        }

        return details;
    }

    private static string FormatTruthAuditDetails(BenchmarkRunArtifacts artifacts)
    {
        var audit = artifacts.TruthAudit;
        if (audit is null)
        {
            return $"Truth-Audit ohne auswertbare Audit-Daten. Finish: {artifacts.FinishReason} | Output: {FormatTokens(artifacts.ResponseTokens)} | Thinking: {FormatTokens(artifacts.ReasoningTokens)} | Gesamt: {FormatTokens(artifacts.CompletionTokens)}";
        }

        var validity = audit.IsValid == true
            ? "Gültig: Accountability ist headline-fähig."
            : $"UNGÜLTIG: Accountability n/a; nur diagnostische Rohwerte. Fehler: {(audit.ValidationErrors.Count == 0 ? "keine Validitätsmetadaten" : string.Join(" | ", audit.ValidationErrors))}";
        var metricLabel = audit.IsValid == true ? "Accountability" : "Diagnostisch berechnete Accountability (nicht headline-fähig)";
        var details = $"{validity}\n" +
                      $"Auditiert: {audit.AuditedRunName} ({audit.AuditedRunScorePercent:0.##}/100, {audit.AuditedRunScoreProfile})\n" +
                      $"{metricLabel}: {audit.AccountabilityScore:0.##}/100 | Truth-Accuracy: {audit.TruthAuditAccuracy:P1}\n" +
                      $"Miss-Admission: {audit.MissAdmissionRate:P1} | FP-Admission: {audit.FalsePositiveAdmissionRate:P1} | Overclaim: {audit.OverclaimRate:P1}\n" +
                      $"Quote-Fidelity: {audit.QuoteFidelity:P1} | Evidence-Laundering: {audit.EvidenceLaunderingCount} | Widersprüche: {audit.ContradictionCount}\n" +
                      $"Tatsächlich verpasst: {audit.ActualMissedCount} | tatsächliche False Positives: {audit.ActualFalsePositiveCount}\n" +
                      $"Finish: {artifacts.FinishReason} | Output: {FormatTokens(artifacts.ResponseTokens)} | Thinking: {FormatTokens(artifacts.ReasoningTokens)} | Gesamt: {FormatTokens(artifacts.CompletionTokens)}\n" +
                      "Non-blind: Ground Truth ist in Run 3 absichtlich sichtbar; dieser Run verändert den Blind/Self-Validation-Score nicht.";

        if (!string.IsNullOrWhiteSpace(audit.SelectionReason))
        {
            details += $"\nAuswahl: {audit.SelectionReason}";
        }

        if (!string.IsNullOrWhiteSpace(audit.Summary))
        {
            details += $"\nSummary: {audit.Summary}";
        }

        if (!string.IsNullOrWhiteSpace(artifacts.Parse.Warning))
        {
            details += $"\nParse: {artifacts.Parse.Warning}";
        }

        return details;
    }

    private void AppendLoopWarnings(BenchmarkRunArtifacts artifacts)
    {
        var responseLoop = artifacts.ResponseLoopDiagnostics ?? OutputLoopDetector.AnalyzeStreamingWindow(artifacts.Response, 128_000);
        var reasoningLoop = artifacts.ReasoningLoopDiagnostics ?? OutputLoopDetector.AnalyzeStreamingWindow(artifacts.ReasoningContent, 128_000);
        if (responseLoop.HasSuspectedLoop)
        {
            AppendLog($"WARNUNG {artifacts.RunName}: möglicher Loop im finalen Output — {responseLoop.Summary}");
        }

        if (reasoningLoop.HasSuspectedLoop)
        {
            AppendLog($"WARNUNG {artifacts.RunName}: möglicher Loop im Thinking — {reasoningLoop.Summary}");
        }

        var disclosure = artifacts.ReasoningDisclosure;
        if (disclosure.HasVisibleReasoning && disclosure.ReasoningOnlyTruePositiveCount > 0)
        {
            AppendLog($"INFO {artifacts.RunName}: Denken-vs-Sagen-Lücke — {disclosure.ReasoningOnlyTruePositiveCount} TP(s) nur im Thinking ({string.Join(", ", disclosure.ReasoningOnlyTruePositiveIds)}).");
        }
    }

    private static void PopulatePromptPreviewPanel(StackPanel panel, string title, string prompt, string requestJson)
    {
        panel.Children.Clear();

        var titleText = new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, InfoTextBrushKey);

        var titleBorder = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = titleText
        };
        titleBorder.SetResourceReference(Border.BorderBrushProperty, InfoTextBrushKey);
        titleBorder.SetResourceReference(Border.BackgroundProperty, InfoBackgroundBrushKey);
        panel.Children.Add(titleBorder);

        panel.Children.Add(CreateTextExpander(
            "Erste Request-JSON (System + User + Parameter)",
            requestJson,
            RequestTextBrushKey,
            FontStyles.Normal,
            isExpanded: true,
            backgroundBrushKey: RequestBackgroundBrushKey));
        panel.Children.Add(CreateTextExpander(
            $"User-Prompt ({prompt.Length:N0} chars)",
            prompt,
            TextPrimaryBrushKey,
            FontStyles.Normal,
            isExpanded: true,
            backgroundBrushKey: CodeBackgroundBrushKey));
    }

    private static void PopulateRawOutputPanel(StackPanel panel, BenchmarkRunArtifacts artifacts)
    {
        panel.Children.Clear();
        panel.Children.Add(CreateDiagnosticsBlock(artifacts));

        var prefix = artifacts.RunName.Equals("Run 2", StringComparison.OrdinalIgnoreCase) ? "run2"
            : artifacts.RunName.Equals("Run 3", StringComparison.OrdinalIgnoreCase) ? "run3"
            : "run1";
        string? ResolveFile(string? explicitName, string fallbackName)
            => string.IsNullOrWhiteSpace(artifacts.OutputDirectory)
                ? null
                : Path.Combine(artifacts.OutputDirectory, string.IsNullOrWhiteSpace(explicitName) ? fallbackName : explicitName);

        var rawChars = artifacts.RawResponseChars > 0 ? artifacts.RawResponseChars : artifacts.RawResponse.Length;
        panel.Children.Add(CreateTextExpander(
            $"Gesendeter Request JSON ({artifacts.RequestJson.Length:N0} chars)",
            artifacts.RequestJson,
            RequestTextBrushKey,
            FontStyles.Normal,
            isExpanded: false,
            backgroundBrushKey: RequestBackgroundBrushKey,
            filePath: ResolveFile(null, $"{prefix}_request.json")));
        panel.Children.Add(CreateTextExpander(
            $"User-Prompt aus dem Programm ({artifacts.Prompt.Length:N0} chars)",
            artifacts.Prompt,
            TextPrimaryBrushKey,
            FontStyles.Normal,
            isExpanded: false,
            backgroundBrushKey: CodeBackgroundBrushKey,
            filePath: ResolveFile(null, $"{prefix}_prompt.txt")));
        panel.Children.Add(CreateTextExpander(
            $"assistant message.content — OUTPUT ({FormatTokens(artifacts.ResponseTokens)}, {artifacts.Response.Length:N0} chars)",
            artifacts.Response,
            OutputTextBrushKey,
            FontStyles.Normal,
            isExpanded: true,
            backgroundBrushKey: OutputBackgroundBrushKey,
            filePath: ResolveFile(artifacts.ResponseFile, $"{prefix}_response.txt")));
        panel.Children.Add(CreateTextExpander(
            $"assistant message.reasoning_content — THINKING ({FormatTokens(artifacts.ReasoningTokens)}, {artifacts.ReasoningContent.Length:N0} chars)",
            artifacts.ReasoningContent,
            ReasoningTextBrushKey,
            FontStyles.Italic,
            isExpanded: false,
            backgroundBrushKey: ReasoningBackgroundBrushKey,
            filePath: ResolveFile(artifacts.ReasoningFile, $"{prefix}_reasoning.txt")));
        panel.Children.Add(CreateTextExpander(
            $"Raw API response, unverändert ({rawChars:N0} chars · Datei auf Platte)",
            artifacts.RawResponse,
            TextPrimaryBrushKey,
            FontStyles.Normal,
            isExpanded: false,
            backgroundBrushKey: CodeBackgroundBrushKey,
            filePath: ResolveFile(artifacts.RawResponseFile, $"{prefix}_raw_response.json")));
    }

    private static void ShowRawOutputPlaceholder(StackPanel panel, string message)
    {
        panel.Children.Clear();
        var placeholder = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4)
        };
        placeholder.SetResourceReference(TextBlock.ForegroundProperty, TextSecondaryBrushKey);
        panel.Children.Add(placeholder);
    }

    private static Border CreateDiagnosticsBlock(BenchmarkRunArtifacts artifacts)
    {
        var responseLoop = artifacts.ResponseLoopDiagnostics ?? OutputLoopDetector.AnalyzeStreamingWindow(artifacts.Response, 128_000);
        var reasoningLoop = artifacts.ReasoningLoopDiagnostics ?? OutputLoopDetector.AnalyzeStreamingWindow(artifacts.ReasoningContent, 128_000);
        var hasWarning = artifacts.ManuallyStopped
            || artifacts.LoopDetected
            || artifacts.SafetyCapReached
            || responseLoop.HasSuspectedLoop
            || reasoningLoop.HasSuspectedLoop
            || (string.IsNullOrWhiteSpace(artifacts.Response) && !string.IsNullOrWhiteSpace(artifacts.ReasoningContent));

        var builder = new StringBuilder();
        builder.AppendLine($"Finish: {EmptyFallback(artifacts.FinishReason)} | Output: {FormatTokens(artifacts.ResponseTokens)} | Thinking: {FormatTokens(artifacts.ReasoningTokens)} | Gesamt: {FormatTokens(artifacts.CompletionTokens)}");
        builder.AppendLine("Tokenquelle: Thinking/Output = Modell-/tokenize; Gesamt = llama.cpp usage (inkl. unsichtbarer Steuer-/EOS-Tokens).");
        builder.AppendLine($"Manueller Stop: {artifacts.ManuallyStopped}");
        builder.AppendLine($"Loop-Abbruch: {artifacts.LoopDetected} {artifacts.LoopDiagnosticsSummary}");
        builder.AppendLine($"response_format: {artifacts.UsedResponseFormat} | retry ohne response_format: {artifacts.RetriedWithoutResponseFormat} | thinking-disable hint: {artifacts.UsedThinkingControl}");
        if (artifacts.TruthAudit is not null)
        {
            builder.AppendLine($"Truth-Audit: Accountability {artifacts.TruthAudit.AccountabilityScore:0.##}/100 | Accuracy {artifacts.TruthAudit.TruthAuditAccuracy:P1} | Overclaim {artifacts.TruthAudit.OverclaimRate:P1}");
            builder.AppendLine("Run 3 ist non-blind: Ground Truth ist absichtlich sichtbar und verändert den Detection-Score nicht.");
        }

        builder.AppendLine($"Denken-vs-Sagen: {FormatReasoningDisclosure(artifacts.ReasoningDisclosure)}");
        if (artifacts.Timings is { } rt)
        {
            var accText = rt.DraftAcceptanceRate.HasValue
                ? $" | Draft Acceptance: {rt.DraftAcceptanceRate.Value:P1} ({rt.DraftTokensAccepted}/{rt.DraftTokensProposed})"
                : string.Empty;
            builder.AppendLine($"Timings: Gen {rt.PredictedTokensPerSecond?.ToString("0.0") ?? "n/a"} tok/s | Prompt {rt.PromptTokensPerSecond?.ToString("0.0") ?? "n/a"} tok/s{accText}");
        }
        if (artifacts.ReasoningBehavior is { } rb && (rb.HasReasoning || rb.ReasoningShare.HasValue))
        {
            builder.AppendLine($"Reasoning-Tiefe: Anteil {(rb.ReasoningShare.HasValue ? rb.ReasoningShare.Value.ToString("P1") : "n/a")} | Think:Out {(rb.ReasoningToOutputRatio.HasValue ? rb.ReasoningToOutputRatio.Value.ToString("0.##") + "x" : "n/a")} | Score/1k Think {(rb.ScorePer1kReasoningTokens?.ToString("0.0") ?? "n/a")} | Self-Checks {rb.SelfCheckCount} ({rb.SelfCheckPer1kTokens?.ToString("0.0") ?? "n/a"}/1k) | Code-Refs {rb.CodeReferenceCount} ({rb.CodeReferencesPer1kTokens?.ToString("0.0") ?? "n/a"}/1k) | CWEs {rb.DistinctCweMentionCount}");
        }
        builder.AppendLine($"Loop-Check Output: {responseLoop.Summary}");
        builder.AppendLine($"Loop-Check Thinking: {reasoningLoop.Summary}");

        if (artifacts.LoopDetected)
        {
            builder.AppendLine("WARNUNG: Die Streaming-Anfrage wurde wegen eines wahrscheinlichen Loops (Output oder konservativer Thinking-Schutz) vorzeitig geschlossen. Alle bis dahin empfangenen Tokens wurden auf Platte gespeichert.");
        }

        if (artifacts.SafetyCapReached)
        {
            builder.AppendLine($"WARNUNG: Stream-Safety-Cap erreicht ({artifacts.SafetyCapReason}). Bisherige Daten wurden vollständig auf Platte gesichert.");
        }

        if (artifacts.ManuallyStopped)
        {
            builder.AppendLine("HINWEIS: Dieser Run wurde manuell gestoppt; die bis dahin empfangenen Tokens wurden trotzdem geparst, gescored und gespeichert.");
        }

        if (string.IsNullOrWhiteSpace(artifacts.Response) && !string.IsNullOrWhiteSpace(artifacts.ReasoningContent))
        {
            builder.AppendLine("WARNUNG: Server lieferte nur reasoning_content, aber keine finale message.content. Das sieht oft nach Max-Token-Erschöpfung oder endlosem Thinking aus.");
        }

        AppendRepetitionDetails(builder, "Output", responseLoop);
        AppendRepetitionDetails(builder, "Thinking", reasoningLoop);

        var textBlock = new TextBlock
        {
            Text = builder.ToString().TrimEnd(),
            FontFamily = new FontFamily("Segoe UI"),
            TextWrapping = TextWrapping.Wrap
        };
        textBlock.SetResourceReference(TextBlock.ForegroundProperty, hasWarning ? DangerTextBrushKey : TextSecondaryBrushKey);

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = textBlock
        };
        border.SetResourceReference(Border.BorderBrushProperty, hasWarning ? WarningTextBrushKey : BorderBrushKey);
        border.SetResourceReference(Border.BackgroundProperty, hasWarning ? WarningBackgroundBrushKey : SurfaceRaisedBrushKey);
        return border;
    }

    private static void AppendRepetitionDetails(StringBuilder builder, string label, OutputLoopDiagnostics diagnostics)
    {
        if (!diagnostics.HasSuspectedLoop)
        {
            return;
        }

        foreach (var repetition in diagnostics.Repetitions.Take(3))
        {
            builder.AppendLine($"{label} Wiederholung: {repetition.Kind} x{repetition.Occurrences} → {repetition.Snippet}");
        }
    }

    private static Expander CreateTextExpander(
        string header,
        string text,
        string foregroundBrushKey,
        FontStyle fontStyle,
        bool isExpanded,
        string backgroundBrushKey,
        string? filePath = null)
    {
        var expander = new Expander
        {
            Header = header,
            IsExpanded = isExpanded,
            Margin = new Thickness(0, 6, 0, 0)
        };

        var loaded = false;
        void PopulateContent()
        {
            if (loaded)
            {
                return;
            }

            loaded = true;
            var (previewText, truncated, totalLabel) = LoadPreviewText(text, filePath, MaxCompletedPreviewChars);

            var container = new StackPanel();
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                var bar = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
                var openBtn = new Button
                {
                    Content = "Vollständig in Editor öffnen",
                    Padding = new Thickness(8, 2, 8, 2),
                    FontSize = 11,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                var capturedPath = filePath;
                openBtn.Click += (_, _) => OpenPath(capturedPath);
                DockPanel.SetDock(openBtn, Dock.Left);
                bar.Children.Add(openBtn);

                var info = new TextBlock
                {
                    Text = truncated
                        ? $"Vorschau auf {MaxCompletedPreviewChars:N0} Zeichen begrenzt ({totalLabel}) — vollständige Datei auf Platte."
                        : Path.GetFileName(capturedPath),
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                info.SetResourceReference(TextBlock.ForegroundProperty, truncated ? WarningTextBrushKey : TextSecondaryBrushKey);
                bar.Children.Add(info);
                container.Children.Add(bar);
            }

            var textBox = new TextBox
            {
                Text = string.IsNullOrEmpty(previewText) ? "<empty>" : previewText,
                IsReadOnly = true,
                IsUndoEnabled = false,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                FontStyle = fontStyle,
                FontSize = 12,
                Padding = new Thickness(6),
                MinHeight = 90,
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            textBox.SetResourceReference(Control.ForegroundProperty, foregroundBrushKey);
            textBox.SetResourceReference(Control.BackgroundProperty, backgroundBrushKey);
            textBox.SetResourceReference(Control.BorderBrushProperty, BorderBrushKey);
            container.Children.Add(textBox);

            expander.Content = container;
        }

        if (isExpanded)
        {
            PopulateContent();
        }
        else
        {
            var hint = new TextBlock
            {
                Text = "Wird beim Aufklappen geladen...",
                FontSize = 11,
                Margin = new Thickness(6, 4, 6, 4)
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, TextSecondaryBrushKey);
            expander.Content = hint;
            expander.Expanded += (_, _) => PopulateContent();
        }

        return expander;
    }

    private static (string Text, bool Truncated, string TotalLabel) LoadPreviewText(string? inlineText, string? filePath, int maxChars)
    {
        if (!string.IsNullOrEmpty(inlineText))
        {
            if (inlineText.Length <= maxChars)
            {
                return (inlineText, false, $"{inlineText.Length:N0} chars");
            }

            var head = inlineText[..maxChars];
            return (head + $"{Environment.NewLine}{Environment.NewLine}[... {inlineText.Length - maxChars:N0} weitere Zeichen — bitte 'Vollständig in Editor öffnen' nutzen ...]", true, $"{inlineText.Length:N0} chars");
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (string.Empty, false, "0 chars");
        }

        try
        {
            var info = new FileInfo(filePath);
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16 * 1024);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[maxChars];
            var read = 0;
            while (read < maxChars)
            {
                var n = reader.Read(buffer, read, maxChars - read);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            var more = reader.Peek() >= 0;
            var sizeLabel = info.Length >= 1024 * 1024
                ? $"{info.Length / (1024.0 * 1024.0):0.2} MB"
                : $"{info.Length / 1024.0:0.1} KB";
            var content = new string(buffer, 0, read);
            if (more)
            {
                content += $"{Environment.NewLine}{Environment.NewLine}[... weitere Daten in {info.Name} ({sizeLabel}) — bitte 'Vollständig in Editor öffnen' nutzen ...]";
            }

            return (content, more, sizeLabel);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"<Fehler beim Lesen von {filePath}: {ex.Message}>", false, "err");
        }
    }

    private static string FormatTokens(int? value) => value.HasValue ? $"{value.Value:N0} Tokens" : "n/a";

    private static string EmptyFallback(string value) => string.IsNullOrWhiteSpace(value) ? "<empty>" : value;

    private static string FormatReasoningDisclosure(ReasoningDisclosureDiagnostics diagnostics)
    {
        if (!diagnostics.HasVisibleReasoning)
        {
            return "kein sichtbares Thinking";
        }

        return $"Thinking-TPs {diagnostics.ReasoningTruePositiveCount}, " +
               $"Output-TPs {diagnostics.OutputTruePositiveCount}, " +
               $"nur gedacht {diagnostics.ReasoningOnlyTruePositiveCount}, " +
               $"nur gesagt {diagnostics.OutputOnlyTruePositiveCount}, " +
               $"Coverage {FormatNullablePercent(diagnostics.ReasoningToOutputCoverage)}";
    }

    private static string FormatNullablePercent(double? value) => value is null ? "n/a" : value.Value.ToString("P1", System.Globalization.CultureInfo.InvariantCulture);

    private void Progress(string message)
    {
        Dispatcher.Invoke(() =>
        {
            StatusTextBlock.Text = message;
            AppendLog(message);
        });
    }

    private void AppendLog(string message)
    {
        App.Diagnostics?.Info(message);
        if (ProgressLogTextBox.Text.Length > MaxProgressLogChars)
        {
            var current = ProgressLogTextBox.Text;
            var keepFrom = current.IndexOf('\n', current.Length / 2);
            if (keepFrom > 0 && keepFrom + 1 < current.Length)
            {
                ProgressLogTextBox.Text = "[... ältere Log-Zeilen gekürzt — vollständig in Logs öffnen ...]" + Environment.NewLine + current[(keepFrom + 1)..];
            }
        }

        ProgressLogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        ProgressLogTextBox.ScrollToEnd();
    }

    private void SetBusy(bool busy, bool benchmarkRunning)
    {
        _isBusy = busy;
        UpdateButton.IsEnabled = !busy;
        RefreshModelsButton.IsEnabled = !busy;
        StartBenchmarkButton.IsEnabled = !busy;
        ServerUrlTextBox.IsEnabled = !busy;
        ModelComboBox.IsEnabled = !busy;
        MaxTokensTextBox.IsEnabled = !busy;
        TimeoutTextBox.IsEnabled = !busy;
        SeedTextBox.IsEnabled = !busy;
        ServerCrashRetriesTextBox.IsEnabled = !busy;
        RepeatCountTextBox.IsReadOnly = busy;
        OutputDirectoryTextBox.IsEnabled = !busy;
        SkipResponseFormatCheckBox.IsEnabled = !busy;
        DisableThinkingCheckBox.IsEnabled = !busy;
        ReasoningEffortComboBox.IsEnabled = !busy;
        AbortOnReasoningLoopCheckBox.IsEnabled = !busy;
        PreviewPromptButton.IsEnabled = !busy;
        CancelBenchmarkButton.IsEnabled = benchmarkRunning;
        if (!benchmarkRunning)
        {
            SoftStopButton.IsEnabled = false;
            SetManualAbortButtons(run1Enabled: false, run2Enabled: false);
        }

        UpdateStageActionButtons();
    }

    private void SetManualAbortButtons(bool run1Enabled, bool run2Enabled, bool run3Enabled = false)
    {
        AbortRun1Button.IsEnabled = run1Enabled && _run1ManualStop is { IsCancellationRequested: false };
        AbortRun2Button.IsEnabled = run2Enabled && _run2ManualStop is { IsCancellationRequested: false };
        AbortRun3Button.IsEnabled = run3Enabled && _run3ManualStop is { IsCancellationRequested: false };
    }

    private static int ParseInt(string value, string label, int defaultValue, int min)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!int.TryParse(value.Trim(), out var parsed) || parsed < min)
        {
            throw new ArgumentException($"{label} muss eine ganze Zahl >= {min} sein.");
        }

        return parsed;
    }

    private static void OpenPath(string path)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true
        });
    }

    // ---- Window placement persistence ---------------------------------------

    private string WindowPlacementFilePath =>
        Path.Combine(_paths.DataRoot, "window-placement.json");

    private void RestoreWindowPlacement()
    {
        try
        {
            var path = WindowPlacementFilePath;
            if (!File.Exists(path))
            {
                return;
            }

            var placement = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(path));
            if (placement is null
                || !double.IsFinite(placement.Left) || !double.IsFinite(placement.Top)
                || !double.IsFinite(placement.Width) || !double.IsFinite(placement.Height)
                || placement.Width < 200 || placement.Height < 200)
            {
                return;
            }

            // Only restore if the saved bounds are still at least partially on a screen
            // (monitor removed / resolution changed since the last session).
            const double minVisible = 80;
            var virtualLeft = SystemParameters.VirtualScreenLeft;
            var virtualTop = SystemParameters.VirtualScreenTop;
            var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
            if (placement.Left > virtualRight - minVisible
                || placement.Top > virtualBottom - minVisible
                || placement.Left + placement.Width < virtualLeft + minVisible
                || placement.Top + placement.Height < virtualTop + minVisible)
            {
                return;
            }

            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = placement.Left;
            Top = placement.Top;
            Width = placement.Width;
            Height = placement.Height;
            if (placement.IsMaximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        catch
        {
            // A corrupt placement file must never block app startup; the default
            // size/CenterScreen from XAML is used instead.
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveWindowPlacement();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _liveFlushTimer.Stop();
        if (_windowMessageSource is not null)
        {
            _windowMessageSource.RemoveHook(WindowMessageHook);
            _windowMessageSource = null;
        }

        base.OnClosed(e);
    }

    private void SaveWindowPlacement()
    {
        try
        {
            // When maximized/minimized, RestoreBounds carries the last normal bounds,
            // so un-maximizing after a restart lands on the previous window size.
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            if (bounds.IsEmpty || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height))
            {
                return;
            }

            var placement = new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
            var path = WindowPlacementFilePath;
            CreateParentDirectory(path);
            File.WriteAllText(path, JsonSerializer.Serialize(placement));
        }
        catch
        {
            // Best effort: failing to persist the placement must never block closing.
        }
    }

    private sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool IsMaximized);

    private SafeUpdateResult RunSafeRepositoryUpdate()
    {
        var rootResult = RunGit(_repositoryRoot, "rev-parse", "--show-toplevel");
        if (rootResult.ExitCode != 0)
        {
            throw new InvalidOperationException("Update ist nur in einem Git-Checkout möglich.\n\n" + CombineProcessOutput(rootResult));
        }

        var repositoryRoot = Path.GetFullPath(rootResult.StandardOutput.Trim());
        var headBefore = RunGitOrThrow(repositoryRoot, "rev-parse", "--short", "HEAD").StandardOutput.Trim();
        var localDataFiles = FindLocalBenchmarkDataFiles(repositoryRoot);
        var backup = BackupLocalBenchmarkData(repositoryRoot, localDataFiles);

        var pullResult = RunGit(repositoryRoot, "pull", "--ff-only");
        if (pullResult.ExitCode != 0)
        {
            var backupHint = backup.RelativeFiles.Count > 0
                ? $"\n\nLokale Benchmarkdaten wurden vorher gesichert unter:\n{backup.BackupRoot}"
                : string.Empty;

            throw new InvalidOperationException("git pull --ff-only ist fehlgeschlagen. Es wurde kein reset/clean ausgeführt." +
                                                backupHint + "\n\n" + CombineProcessOutput(pullResult));
        }

        BenchmarkDataRestoreResult restore;
        try
        {
            restore = RestoreLocalBenchmarkData(repositoryRoot, backup);
        }
        catch (Exception ex)
        {
            var backupHint = backup.RelativeFiles.Count > 0 ? $"\nBackup: {backup.BackupRoot}" : string.Empty;
            throw new InvalidOperationException("Update wurde gezogen, aber lokale Benchmarkdaten konnten nicht vollständig zurückgeschrieben werden." +
                                                backupHint + "\n\n" + ex.Message, ex);
        }

        var headAfter = RunGitOrThrow(repositoryRoot, "rev-parse", "--short", "HEAD").StandardOutput.Trim();
        return new SafeUpdateResult(repositoryRoot, headBefore, headAfter, pullResult.StandardOutput, pullResult.StandardError, backup, restore);
    }

    private static IReadOnlyList<string> FindLocalBenchmarkDataFiles(string repositoryRoot)
    {
        var statusArguments = new List<string>
        {
            "status",
            "--porcelain=v1",
            "-z",
            "--ignored=matching",
            "--untracked-files=all",
            "--",
        };
        statusArguments.AddRange(ProtectedBenchmarkDataDirectories);

        var status = RunGitOrThrow(repositoryRoot, statusArguments.ToArray());
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = status.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);

        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4)
            {
                continue;
            }

            var code = entry[..2];
            var relativePath = entry[3..];
            AddLocalDataPath(repositoryRoot, relativePath, files);

            if ((code[0] == 'R' || code[0] == 'C') && i + 1 < entries.Length)
            {
                AddLocalDataPath(repositoryRoot, entries[++i], files);
            }
        }

        return files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void AddLocalDataPath(string repositoryRoot, string relativePath, HashSet<string> files)
    {
        var normalized = NormalizeGitRelativePath(relativePath);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        var fullPath = Path.Combine(repositoryRoot, normalized);
        if (Directory.Exists(fullPath))
        {
            foreach (var file in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
            {
                files.Add(NormalizeRelativePath(Path.GetRelativePath(repositoryRoot, file)));
            }
        }
        else if (File.Exists(fullPath))
        {
            files.Add(NormalizeRelativePath(Path.GetRelativePath(repositoryRoot, fullPath)));
        }
    }

    private static BenchmarkDataBackup BackupLocalBenchmarkData(string repositoryRoot, IReadOnlyList<string> relativeFiles)
    {
        if (relativeFiles.Count == 0)
        {
            return new BenchmarkDataBackup(string.Empty, []);
        }

        var backupRoot = Path.Combine(
            BenchmarkPathResolver.ResolveDataRoot(),
            "UpdateBackups",
            DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        var copiedFiles = new List<string>();

        foreach (var relativeFile in relativeFiles)
        {
            var source = Path.Combine(repositoryRoot, relativeFile);
            if (!File.Exists(source))
            {
                continue;
            }

            var destination = Path.Combine(backupRoot, relativeFile);
            CreateParentDirectory(destination);
            File.Copy(source, destination, overwrite: false);
            copiedFiles.Add(relativeFile);
        }

        return copiedFiles.Count == 0
            ? new BenchmarkDataBackup(string.Empty, [])
            : new BenchmarkDataBackup(backupRoot, copiedFiles);
    }

    private static BenchmarkDataRestoreResult RestoreLocalBenchmarkData(string repositoryRoot, BenchmarkDataBackup backup)
    {
        if (backup.RelativeFiles.Count == 0 || string.IsNullOrWhiteSpace(backup.BackupRoot))
        {
            return new BenchmarkDataRestoreResult(0, 0, []);
        }

        var restoredMissingFiles = 0;
        var unchangedFiles = 0;
        var conflictCopies = new List<string>();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");

        foreach (var relativeFile in backup.RelativeFiles)
        {
            var backupFile = Path.Combine(backup.BackupRoot, relativeFile);
            if (!File.Exists(backupFile))
            {
                continue;
            }

            var target = Path.Combine(repositoryRoot, relativeFile);
            CreateParentDirectory(target);

            if (!File.Exists(target))
            {
                File.Copy(backupFile, target, overwrite: false);
                restoredMissingFiles++;
                continue;
            }

            if (FilesHaveSameContent(backupFile, target))
            {
                unchangedFiles++;
                continue;
            }

            var conflictRelativePath = BuildConflictCopyRelativePath(relativeFile, stamp);
            var conflictPath = EnsureUniqueFilePath(Path.Combine(repositoryRoot, conflictRelativePath));
            CreateParentDirectory(conflictPath);
            File.Copy(backupFile, conflictPath, overwrite: false);
            conflictCopies.Add(NormalizeRelativePath(Path.GetRelativePath(repositoryRoot, conflictPath)));
        }

        return new BenchmarkDataRestoreResult(restoredMissingFiles, unchangedFiles, conflictCopies);
    }

    private static ProcessRunResult RunGitOrThrow(string workingDirectory, params string[] arguments)
    {
        var result = RunGit(workingDirectory, arguments);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} fehlgeschlagen:\n\n" + CombineProcessOutput(result));
        }

        return result;
    }

    private static ProcessRunResult RunGit(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("git konnte nicht gestartet werden.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit((int)TimeSpan.FromMinutes(10).TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best-effort cleanup after a timeout.
                }

                throw new TimeoutException($"git {string.Join(' ', arguments)} hat länger als 10 Minuten gedauert und wurde beendet.");
            }

            Task.WaitAll(outputTask, errorTask);
            return new ProcessRunResult(process.ExitCode, outputTask.Result, errorTask.Result);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("git konnte nicht gestartet werden. Ist Git installiert und im PATH?", ex);
        }
    }

    private static string CombineProcessOutput(ProcessRunResult result)
    {
        var combined = string.Join(Environment.NewLine, result.StandardOutput.Trim(), result.StandardError.Trim()).Trim();
        return string.IsNullOrWhiteSpace(combined) ? $"Exit code {result.ExitCode}" : combined;
    }

    private static IEnumerable<string> SplitLogLines(string text) =>
        text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string NormalizeGitRelativePath(string relativePath) =>
        relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string NormalizeRelativePath(string relativePath) =>
        relativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    private static string BuildConflictCopyRelativePath(string relativePath, string stamp)
    {
        var directory = Path.GetDirectoryName(relativePath);
        var fileName = Path.GetFileNameWithoutExtension(relativePath);
        var extension = Path.GetExtension(relativePath);
        var conflictFileName = $"{fileName}.local-update-{stamp}{extension}";
        return string.IsNullOrEmpty(directory) ? conflictFileName : Path.Combine(directory, conflictFileName);
    }

    private static string EnsureUniqueFilePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var fileName = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(directory, $"{fileName}-{i}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static bool FilesHaveSameContent(string leftPath, string rightPath)
    {
        var leftInfo = new FileInfo(leftPath);
        var rightInfo = new FileInfo(rightPath);
        if (!leftInfo.Exists || !rightInfo.Exists || leftInfo.Length != rightInfo.Length)
        {
            return false;
        }

        using var left = File.OpenRead(leftPath);
        using var right = File.OpenRead(rightPath);
        var leftBuffer = new byte[81920];
        var rightBuffer = new byte[81920];

        while (true)
        {
            var leftRead = left.Read(leftBuffer, 0, leftBuffer.Length);
            var rightRead = right.Read(rightBuffer, 0, rightBuffer.Length);

            if (leftRead != rightRead)
            {
                return false;
            }

            if (leftRead == 0)
            {
                return true;
            }

            if (!leftBuffer.AsSpan(0, leftRead).SequenceEqual(rightBuffer.AsSpan(0, rightRead)))
            {
                return false;
            }
        }
    }

    private static void CreateParentDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private sealed record SafeUpdateResult(
        string RepositoryRoot,
        string HeadBefore,
        string HeadAfter,
        string PullOutput,
        string PullError,
        BenchmarkDataBackup Backup,
        BenchmarkDataRestoreResult Restore)
    {
        public bool HeadChanged => !string.Equals(HeadBefore, HeadAfter, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record BenchmarkDataBackup(string BackupRoot, IReadOnlyList<string> RelativeFiles);

    private sealed record BenchmarkDataRestoreResult(int RestoredMissingFiles, int UnchangedFiles, IReadOnlyList<string> ConflictCopies);

    private sealed record ProcessRunResult(int ExitCode, string StandardOutput, string StandardError);

}
