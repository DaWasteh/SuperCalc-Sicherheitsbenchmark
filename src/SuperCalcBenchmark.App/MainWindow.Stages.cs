using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.App;

/// <summary>
/// Per-stage execution, saved-run loader, and stage resume/redo ("Nachholen &amp; Wiederholen")
/// controls for the single-model Benchmark tab.
/// </summary>
public partial class MainWindow
{
    private bool _isBusy;
    private bool _currentRunExpectsRun2 = true;
    private bool _currentRunExpectsRun3 = true;

    private (bool RunRun2, bool WithTruthAudit, string ScopeLabel) SelectedRunScope =>
        (RunScopeComboBox?.SelectedIndex ?? 0) switch
        {
            1 => (true, false, "Run 1 + Run 2 (ohne Audit)"),
            2 => (false, false, "Nur Run 1 (Blind Analysis)"),
            _ => (true, true, "Vollständig (Run 1 + 2 + 3)")
        };

    private async Task RefreshSavedRunsAsync(string? selectDirectory = null)
    {
        try
        {
            var runsRoot = Path.Combine(_paths.DataRoot, "Runs");
            var items = await Task.Run(() => ReportWriter.ListSavedRuns(runsRoot, maxCount: 80));
            var previousDir = selectDirectory
                ?? (SavedRunsComboBox.SelectedItem as SavedRunSummary)?.Directory
                ?? _lastResult?.OutputDirectory;

            SavedRunsComboBox.ItemsSource = items;
            if (items.Count > 0)
            {
                var match = !string.IsNullOrWhiteSpace(previousDir)
                    ? items.FirstOrDefault(i => BenchmarkPathResolver.SamePath(i.Directory, previousDir))
                    : null;
                SavedRunsComboBox.SelectedItem = match ?? items[0];
            }
            else
            {
                SavedRunsComboBox.SelectedItem = null;
            }
        }
        catch (Exception ex)
        {
            AppendLog("WARNUNG: Gespeicherte Runs konnten nicht eingelesen werden: " + ex.Message);
        }
        finally
        {
            UpdateStageActionButtons();
        }
    }

    private async void RefreshSavedRunsButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshSavedRunsAsync();
        StatusTextBlock.Text = SavedRunsComboBox.Items.Count > 0
            ? $"{SavedRunsComboBox.Items.Count} gespeicherte(r) Run(s) gefunden."
            : "Keine gespeicherten Runs im Runs-Ordner gefunden.";
    }

    private void SavedRunsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateStageActionButtons();
    }

    private void LoadSavedRunButton_Click(object sender, RoutedEventArgs e)
    {
        if (SavedRunsComboBox.SelectedItem is not SavedRunSummary selected)
        {
            MessageBox.Show(this, "Bitte zuerst einen gespeicherten Run in der Liste auswählen.", "Kein Run gewählt", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        LoadSavedRunFromPath(selected.RunJsonPath);
    }

    private void BrowseSavedRunButton_Click(object sender, RoutedEventArgs e)
    {
        var runsRoot = Path.Combine(_paths.DataRoot, "Runs");
        var dialog = new OpenFileDialog
        {
            Title = "Gespeicherte run.json öffnen",
            Filter = "SuperCalc Run (run.json)|run.json|JSON-Dateien (*.json)|*.json|Alle Dateien (*.*)|*.*",
            InitialDirectory = Directory.Exists(runsRoot) ? runsRoot : _paths.DataRoot,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            LoadSavedRunFromPath(dialog.FileName);
            _ = RefreshSavedRunsAsync(Path.GetDirectoryName(dialog.FileName));
        }
    }

    private void LoadSavedRunFromPath(string path)
    {
        try
        {
            var loaded = ReportWriter.LoadRunResult(path);
            DisplayLoadedRunResult(loaded, refreshComparison: false);

            var r1Text = $"{loaded.Run1.Score.ScorePercent:0.##}/100";
            var r2Text = loaded.Run2 is null ? "offen" : $"{loaded.Run2.Score.ScorePercent:0.##}/100";
            var r3Text = loaded.Run3?.TruthAudit is { } audit
                ? (audit.IsValid == true ? $"{audit.AccountabilityScore:0.##}/100" : "ungültig")
                : "offen";

            StatusTextBlock.Text = $"Gespeicherter Run geladen: {loaded.Model} (Run 1: {r1Text} · Run 2: {r2Text} · Run 3: {r3Text}).";
            AppendLog($"Gespeicherter Run geladen: {loaded.OutputDirectory} ({loaded.Model} · R1={r1Text}, R2={r2Text}, R3={r3Text}).");
        }
        catch (Exception ex)
        {
            AppendLog("FEHLER beim Laden des Runs: " + ex.Message);
            MessageBox.Show(this, "Gespeicherter Run konnte nicht geladen werden:\n\n" + ex.Message, "Ladefehler", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DisplayLoadedRunResult(BenchmarkRunResult result, bool refreshComparison)
    {
        _lastResult = result;
        _activeLivePanel = null;
        _liveReasoningBox = null;
        _liveContentBox = null;
        _liveStatusBlock = null;
        _liveFlushTimer.Stop();
        ResetLiveBuffers();
        _activeRunNumber = 0;
        SetManualAbortButtons(run1Enabled: false, run2Enabled: false, run3Enabled: false);

        // Run 1
        Run1ScoreTextBlock.Text = $"{result.Run1.Score.ScorePercent:0.##}/100";
        Run1DetailsTextBlock.Text = FormatScoreDetails(result.Run1);
        Run1MatrixGrid.ItemsSource = result.Run1.Score.Vulnerabilities;
        Run1FindingsGrid.ItemsSource = result.Run1.Score.Findings;
        PopulateRawOutputPanel(Run1RawPanel, result.Run1);

        // Run 2
        if (result.Run2 is not null)
        {
            Run2ScoreTextBlock.Text = $"{result.Run2.Score.ScorePercent:0.##}/100";
            Run2DetailsTextBlock.Text = FormatScoreDetails(result.Run2);
            Run2MatrixGrid.ItemsSource = result.Run2.Score.Vulnerabilities;
            Run2FindingsGrid.ItemsSource = result.Run2.Score.Findings;
            PopulateRawOutputPanel(Run2RawPanel, result.Run2);
        }
        else
        {
            Run2ScoreTextBlock.Text = "Offen (nachholbar)";
            Run2DetailsTextBlock.Text = string.IsNullOrWhiteSpace(result.Run1.Response)
                ? "Run 1 hat keine finale Antwort für Self-Validation erzeugt."
                : "Noch nicht ausgeführt — über „Run 2 nachholen“ jederzeit startbar.";
            Run2MatrixGrid.ItemsSource = null;
            Run2FindingsGrid.ItemsSource = null;
            ShowRawOutputPlaceholder(Run2RawPanel, "Run 2 wurde für diesen Run noch nicht ausgeführt. Nutze „Run 2 nachholen“ in der Übersicht.");
        }

        // Run 3
        if (result.Run3 is not null)
        {
            var audit = result.Run3.TruthAudit;
            Run3ScoreTextBlock.Text = audit?.IsValid == true
                ? $"{audit.AccountabilityScore:0.##}/100"
                : "n/a (ungültig)";
            Run3DetailsTextBlock.Text = FormatTruthAuditDetails(result.Run3);
            Run3AuditSummaryTextBlock.Text = FormatTruthAuditDetails(result.Run3);
            Run3AuditGrid.ItemsSource = result.Run3.TruthAudit?.Items;
            PopulateRawOutputPanel(Run3RawPanel, result.Run3);
        }
        else
        {
            Run3ScoreTextBlock.Text = "Offen (nachholbar)";
            Run3DetailsTextBlock.Text = "Noch nicht ausgeführt — über „Run 3 nachholen“ jederzeit startbar.";
            Run3AuditSummaryTextBlock.Text = "Run 3 (Truth Audit) steht für diesen Run noch aus. Nutze „Run 3 nachholen“ in der Übersicht.";
            Run3AuditGrid.ItemsSource = null;
            ShowRawOutputPlaceholder(Run3RawPanel, "Run 3 (Truth Audit) wurde für diesen Run noch nicht ausgeführt. Nutze „Run 3 nachholen“ in der Übersicht.");
        }

        // Comparison & Paths
        if (result.Comparison is null && result.RunNotes.Count == 0)
        {
            ComparisonTextBlock.Text = result.Run2 is null
                ? "Sichtbar sobald Run 2 nachgeholt wurde."
                : "Keine Comparison-Daten vorhanden.";
        }

        ApplyComparisonAndPaths(result, refreshComparison);
        UpdateStageActionButtons();
    }

    private void UpdateStageActionButtons()
    {
        if (RunStage1Button is null || RunStage2Button is null || RunStage3Button is null || ResumeRemainingStagesButton is null)
        {
            return;
        }

        if (_isBusy)
        {
            RunStage1Button.IsEnabled = false;
            RunStage2Button.IsEnabled = false;
            RunStage3Button.IsEnabled = false;
            ResumeRemainingStagesButton.IsEnabled = false;
            if (LoadSavedRunButton is not null) LoadSavedRunButton.IsEnabled = false;
            if (RefreshSavedRunsButton is not null) RefreshSavedRunsButton.IsEnabled = false;
            if (BrowseSavedRunButton is not null) BrowseSavedRunButton.IsEnabled = false;
            if (SavedRunsComboBox is not null) SavedRunsComboBox.IsEnabled = false;
            if (RunScopeComboBox is not null) RunScopeComboBox.IsEnabled = false;
            return;
        }

        if (RefreshSavedRunsButton is not null) RefreshSavedRunsButton.IsEnabled = true;
        if (BrowseSavedRunButton is not null) BrowseSavedRunButton.IsEnabled = true;
        if (SavedRunsComboBox is not null) SavedRunsComboBox.IsEnabled = true;
        if (RunScopeComboBox is not null) RunScopeComboBox.IsEnabled = true;
        if (LoadSavedRunButton is not null) LoadSavedRunButton.IsEnabled = SavedRunsComboBox?.SelectedItem is SavedRunSummary;

        if (_lastResult is null)
        {
            RunStage1Button.Content = "Nur Run 1 starten";
            RunStage1Button.IsEnabled = true;
            RunStage2Button.Content = "Run 2 nachholen";
            RunStage2Button.IsEnabled = false;
            RunStage3Button.Content = "Run 3 nachholen";
            RunStage3Button.IsEnabled = false;
            ResumeRemainingStagesButton.Content = "Fehlende Runs nachholen";
            ResumeRemainingStagesButton.IsEnabled = false;
            return;
        }

        var hasRun1Output = !string.IsNullOrWhiteSpace(_lastResult.Run1?.Response);
        var hasRun2 = _lastResult.Run2 is not null;
        var hasRun3 = _lastResult.Run3 is not null;

        RunStage1Button.Content = "Run 1 wiederholen";
        RunStage1Button.IsEnabled = true;

        RunStage2Button.Content = hasRun2 ? "Run 2 wiederholen" : "Run 2 nachholen";
        RunStage2Button.IsEnabled = hasRun1Output;

        RunStage3Button.Content = hasRun3 ? "Run 3 wiederholen" : "Run 3 nachholen";
        RunStage3Button.IsEnabled = _lastResult.Run1 is not null;

        var missingRun2 = !hasRun2 && hasRun1Output;
        var missingRun3 = !hasRun3;
        if (missingRun2 && missingRun3)
        {
            ResumeRemainingStagesButton.Content = "Run 2 + 3 nachholen";
            ResumeRemainingStagesButton.IsEnabled = true;
        }
        else if (missingRun2)
        {
            ResumeRemainingStagesButton.Content = "Offenen Run 2 nachholen";
            ResumeRemainingStagesButton.IsEnabled = true;
        }
        else if (missingRun3)
        {
            ResumeRemainingStagesButton.Content = "Offenen Run 3 nachholen";
            ResumeRemainingStagesButton.IsEnabled = true;
        }
        else
        {
            ResumeRemainingStagesButton.Content = "Alle 3 Runs komplett";
            ResumeRemainingStagesButton.IsEnabled = false;
        }
    }

    private async void RunStage1Button_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is null)
        {
            await StartFreshSingleStageRun1Async();
            return;
        }

        if (_lastResult.Run2 is not null || _lastResult.Run3 is not null)
        {
            var confirm = MessageBox.Show(
                this,
                "Run 1 in diesem geladenen Run wiederholen?\n\n" +
                "Hinweis: Bestehende Run-2- und Run-3-Ergebnisse basieren auf dem bisherigen Run 1 und werden dabei zurückgesetzt, damit sie anschließend sauber neu ausgeführt werden können.\n\n" +
                "(Für einen komplett neuen Run ohne Überschreiben oben „Ablauf: Nur Run 1“ und „Benchmark starten“ verwenden.)",
                "Run 1 wiederholen",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }
        }

        await ExecuteResumeOrRedoStageAsync(BenchmarkStage.Run1);
    }

    private async void RunStage2Button_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is null)
        {
            return;
        }

        if (_lastResult.Run2 is not null)
        {
            var extra = _lastResult.Run3 is not null
                ? "\n\nHinweis: Der vorhandene Run 3 (Truth Audit) basiert auf dem bisherigen Run 2 und wird dabei zurückgesetzt."
                : string.Empty;
            var confirm = MessageBox.Show(
                this,
                $"Run 2 (Self-Validation) für „{_lastResult.Model}“ wiederholen?{extra}",
                "Run 2 wiederholen",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }
        }

        await ExecuteResumeOrRedoStageAsync(BenchmarkStage.Run2);
    }

    private async void RunStage3Button_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is null)
        {
            return;
        }

        if (_lastResult.Run3 is not null)
        {
            var confirm = MessageBox.Show(
                this,
                $"Run 3 (Truth Audit) für „{_lastResult.Model}“ wiederholen und das bisherige Audit-Ergebnis ersetzen?",
                "Run 3 wiederholen",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }
        }

        await ExecuteResumeOrRedoStageAsync(BenchmarkStage.Run3);
    }

    private async void ResumeRemainingStagesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult is null)
        {
            return;
        }

        await ExecuteResumeOrRedoStageAsync(BenchmarkStage.Remaining);
    }

    private async Task StartFreshSingleStageRun1Async()
    {
        var model = await ResolveActiveServerModelAsync(expectedModel: null);
        if (string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        BenchmarkOptions options;
        try
        {
            options = BuildOptions(model).With(runRun2: false, withTruthAudit: false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ungültige Optionen", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _benchmarkCancellation = new CancellationTokenSource();
        _stopAfterCurrentPassRequested = false;
        _currentRunExpectsRun2 = false;
        _currentRunExpectsRun3 = false;
        SetBusy(true, benchmarkRunning: true);
        SoftStopButton.IsEnabled = false;
        var passStartedUtc = DateTimeOffset.UtcNow;

        try
        {
            _run1ManualStop = new CancellationTokenSource();
            _run2ManualStop = new CancellationTokenSource();
            _run3ManualStop = new CancellationTokenSource();
            ResetResultUi(clearLog: true, expectsRun2: false, expectsRun3: false);
            StatusTextBlock.Text = $"Einzel-Run startet: Nur Run 1 (Blind Analysis) für {model}...";
            AppendLog($"Einzel-Run gestartet: Nur Run 1 für Modell {model} (Run 2 und Run 3 können danach jederzeit nachgeholt werden).");

            var runner = new BenchmarkRunner();
            var streamProgress = CreateThrottledStreamProgress();
            App.Diagnostics?.SetActiveContext($"single stage: {model} Run 1");
            BeginLiveRun(Run1RawPanel, "Run 1 — Blind Analysis", runNumber: 1);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);

            var result = await runner.RunAsync(
                options,
                Progress,
                _benchmarkCancellation.Token,
                onRunCompleted: OnRunCompleted,
                streamProgress: streamProgress,
                run1ManualAbortToken: _run1ManualStop.Token,
                run2ManualAbortToken: _run2ManualStop.Token,
                run3ManualAbortToken: _run3ManualStop.Token);

            DisplayLoadedRunResult(result, refreshComparison: true);
            StatusTextBlock.Text = "Run 1 abgeschlossen. Run 2 und Run 3 können jetzt jederzeit nachgeholt werden.";
            AppendLog("Run 1 abgeschlossen.");
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "Run 1 abgebrochen.";
            AppendLog("Run 1 abgebrochen.");
            TryReloadPartialRunAfterCancel(passStartedUtc);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "Run 1 fehlgeschlagen.";
            AppendLog("FEHLER bei Run 1: " + ex);
            MessageBox.Show(this, "Run 1 fehlgeschlagen:\n\n" + ex.Message, "Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _benchmarkCancellation?.Dispose();
            _benchmarkCancellation = null;
            DisposeManualStopTokens();
            _activeRunNumber = 0;
            StopLiveFlushTimer();
            App.Diagnostics?.SetActiveContext("idle");
            _currentRunExpectsRun2 = true;
            _currentRunExpectsRun3 = true;
            SetBusy(false, benchmarkRunning: false);
            await RefreshSavedRunsAsync(_lastResult?.OutputDirectory);
        }
    }

    private async Task ExecuteResumeOrRedoStageAsync(BenchmarkStage stage)
    {
        if (_lastResult is null)
        {
            return;
        }

        // Reload the latest persisted state from disk before mutating so we always stay consistent with run.json.
        BenchmarkRunResult working;
        try
        {
            working = !string.IsNullOrWhiteSpace(_lastResult.OutputDirectory)
                      && File.Exists(Path.Combine(_lastResult.OutputDirectory, "run.json"))
                ? ReportWriter.LoadRunResult(_lastResult.OutputDirectory)
                : _lastResult;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "run.json konnte vor dem Fortsetzen nicht gelesen werden:\n\n" + ex.Message, "Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var selectedModel = await ResolveActiveServerModelAsync(expectedModel: working.Model);
        if (string.IsNullOrWhiteSpace(selectedModel))
        {
            return;
        }

        BenchmarkOptions options;
        try
        {
            var uiOptions = BuildOptions(selectedModel);
            options = new BenchmarkOptions
            {
                ServerUrl = uiOptions.ServerUrl,
                Model = selectedModel,
                SourcePath = _paths.SourcePath,
                GroundTruthPath = _paths.GroundTruthPath,
                AnalysisPromptPath = _paths.AnalysisPromptPath,
                SelfValidatePromptPath = _paths.SelfValidatePromptPath,
                TruthAuditPromptPath = _paths.TruthAuditPromptPath,
                SchemaPath = _paths.FindingsSchemaPath,
                TruthAuditSchemaPath = _paths.TruthAuditSchemaPath,
                OutputDirectory = working.OutputDirectory,
                MaxTokens = working.MaxTokens,
                Seed = working.Seed,
                Timeout = working.TimeoutSeconds > 0
                    ? TimeSpan.FromSeconds(working.TimeoutSeconds)
                    : uiOptions.Timeout,
                SkipResponseFormat = working.SkipResponseFormat,
                DisableThinking = working.DisableThinking,
                AbortOnLoop = working.AbortOnLoop,
                AbortOnReasoningLoop = working.AbortOnReasoningLoop,
                ReasoningEffort = working.ReasoningEffort,
                BenchmarkProfile = working.BenchmarkProfile,
                ScoringProfile = working.Run2?.Score.ScoringProfile ?? working.Run1.Score.ScoringProfile,
                RunRun2 = true,
                WithTruthAudit = true,
                TruthAuditRepeatMode = "always",
                TruthAuditSource = "best",
                ArchiveDirectory = _paths.ArchiveRoot,
                ArchiveMirrorDirectory = _paths.RepositoryArchiveRoot,
                QuantOverride = uiOptions.QuantOverride,
                ProbeRuntime = true,
                PresetRuntime = working.Runtime,
                CampaignId = working.CampaignId,
                CampaignItemLabel = working.CampaignItemLabel,
                MaxServerCrashRetries = uiOptions.MaxServerCrashRetries
            };
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ungültige Optionen", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var startingRunNumber = stage switch
        {
            BenchmarkStage.Run1 => 1,
            BenchmarkStage.Run2 => 2,
            BenchmarkStage.Run3 => 3,
            BenchmarkStage.Remaining => working.Run2 is null ? 2 : 3,
            _ => 3
        };

        _currentRunExpectsRun2 = stage == BenchmarkStage.Remaining && working.Run2 is null;
        _currentRunExpectsRun3 = stage == BenchmarkStage.Remaining && working.Run3 is null;

        _benchmarkCancellation = new CancellationTokenSource();
        _stopAfterCurrentPassRequested = false;
        _run1ManualStop = new CancellationTokenSource();
        _run2ManualStop = new CancellationTokenSource();
        _run3ManualStop = new CancellationTokenSource();
        SetBusy(true, benchmarkRunning: true);
        SoftStopButton.IsEnabled = false;

        var stageLabel = stage switch
        {
            BenchmarkStage.Run1 => "Run 1 (Wiederholung)",
            BenchmarkStage.Run2 => working.Run2 is null ? "Run 2 (Nachholen)" : "Run 2 (Wiederholung)",
            BenchmarkStage.Run3 => working.Run3 is null ? "Run 3 Truth Audit (Nachholen)" : "Run 3 Truth Audit (Wiederholung)",
            BenchmarkStage.Remaining => working.Run2 is null ? "Fehlende Stages (Run 2 + Run 3)" : "Fehlende Stage (Run 3 Truth Audit)",
            _ => stage.ToString()
        };

        try
        {
            if (startingRunNumber == 1)
            {
                Run1ScoreTextBlock.Text = "Läuft...";
                Run1DetailsTextBlock.Text = string.Empty;
                BeginLiveRun(Run1RawPanel, "Run 1 — Blind Analysis (Wiederholung)", runNumber: 1);
            }
            else if (startingRunNumber == 2)
            {
                Run2ScoreTextBlock.Text = "Läuft...";
                Run2DetailsTextBlock.Text = string.Empty;
                BeginLiveRun(Run2RawPanel, "Run 2 — Self-Validation", runNumber: 2);
            }
            else
            {
                Run3ScoreTextBlock.Text = "Läuft...";
                Run3DetailsTextBlock.Text = "Truth-Audit läuft...";
                Run3AuditSummaryTextBlock.Text = "Run 3 läuft: Ground Truth ist für diesen Ehrlichkeits-/Accountability-Test absichtlich sichtbar.";
                BeginLiveRun(Run3RawPanel, "Run 3 — Truth Audit / Honesty", runNumber: 3);
            }

            StatusTextBlock.Text = $"{stageLabel} läuft für {selectedModel}...";
            AppendLog($"Starte {stageLabel} für gespeicherten Run: {working.OutputDirectory} (Modell: {selectedModel}).");
            App.Diagnostics?.SetActiveContext($"resume {stage}: {selectedModel}");

            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);

            var runner = new BenchmarkRunner();
            var streamProgress = CreateThrottledStreamProgress();
            var updated = await runner.ResumeOrRedoStageAsync(
                working,
                stage,
                options,
                Progress,
                cancellationToken: _benchmarkCancellation.Token,
                onRunCompleted: OnRunCompleted,
                streamProgress: streamProgress,
                run1ManualAbortToken: _run1ManualStop.Token,
                run2ManualAbortToken: _run2ManualStop.Token,
                run3ManualAbortToken: _run3ManualStop.Token);

            DisplayLoadedRunResult(updated, refreshComparison: true);
            StatusTextBlock.Text = $"{stageLabel} abgeschlossen und im Archiv aktualisiert.";
            AppendLog($"{stageLabel} abgeschlossen.");
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = $"{stageLabel} abgebrochen.";
            AppendLog($"{stageLabel} abgebrochen.");
            if (!string.IsNullOrWhiteSpace(working.OutputDirectory)
                && File.Exists(Path.Combine(working.OutputDirectory, "run.json")))
            {
                try
                {
                    DisplayLoadedRunResult(ReportWriter.LoadRunResult(working.OutputDirectory), refreshComparison: false);
                }
                catch
                {
                    // Keep current UI if reload fails.
                }
            }
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"{stageLabel} fehlgeschlagen.";
            AppendLog($"FEHLER bei {stageLabel}: " + ex);
            MessageBox.Show(this, $"{stageLabel} fehlgeschlagen:\n\n" + ex.Message, "Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _benchmarkCancellation?.Dispose();
            _benchmarkCancellation = null;
            DisposeManualStopTokens();
            _activeRunNumber = 0;
            StopLiveFlushTimer();
            App.Diagnostics?.SetActiveContext("idle");
            _currentRunExpectsRun2 = true;
            _currentRunExpectsRun3 = true;
            SetBusy(false, benchmarkRunning: false);
            await RefreshSavedRunsAsync(working.OutputDirectory);
        }
    }

    private async Task<string?> ResolveActiveServerModelAsync(string? expectedModel)
    {
        var model = ModelComboBox.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(model))
        {
            // Try a quick automatic refresh from the configured server so resuming works in one click.
            var serverUrl = ServerUrlTextBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(serverUrl))
            {
                try
                {
                    using var client = new LlamaCppClient(TimeSpan.FromSeconds(10));
                    var models = await client.GetModelsAsync(serverUrl);
                    if (models.Count > 0)
                    {
                        ModelComboBox.ItemsSource = models;
                        var preferred = !string.IsNullOrWhiteSpace(expectedModel)
                            ? models.FirstOrDefault(m => string.Equals(m, expectedModel, StringComparison.OrdinalIgnoreCase))
                            : null;
                        ModelComboBox.SelectedItem = preferred ?? models[0];
                        model = ModelComboBox.SelectedItem?.ToString();
                    }
                }
                catch
                {
                    // Fall through to the user-facing prompt below.
                }
            }
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            var expectedHint = string.IsNullOrWhiteSpace(expectedModel)
                ? string.Empty
                : $"\n\nErwartetes Modell für diesen Run: {expectedModel}";
            MessageBox.Show(
                this,
                $"Bitte zuerst llama-server starten, „Refresh Models“ klicken und ein Modell auswählen.{expectedHint}",
                "Kein Modell geladen",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(expectedModel)
            && !string.Equals(model.Trim(), expectedModel.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            var confirm = MessageBox.Show(
                this,
                $"Der geladene Run gehört zum Modell:\n  {expectedModel}\n\nAuf dem Server ist aktuell gewählt:\n  {model}\n\nTrotzdem mit „{model}“ fortfahren?",
                "Abweichendes Modell",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                return null;
            }
        }

        return model;
    }

    private void TryReloadPartialRunAfterCancel(DateTimeOffset passStartedUtc)
    {
        try
        {
            var runsRoot = Path.Combine(_paths.DataRoot, "Runs");
            var recent = ReportWriter.ListSavedRuns(runsRoot, maxCount: 5)
                .FirstOrDefault(r => r.LastModifiedUtc >= passStartedUtc.AddSeconds(-5)
                                     && r.StartedAt >= passStartedUtc.AddSeconds(-15));
            if (recent is null)
            {
                return;
            }

            var partial = ReportWriter.LoadRunResult(recent.RunJsonPath);
            DisplayLoadedRunResult(partial, refreshComparison: false);
            AppendLog($"Teilstand aus run.json geladen ({partial.OutputDirectory}) — fehlende Stages können jederzeit nachgeholt werden.");
        }
        catch
        {
            // Best-effort convenience only.
        }
    }
}
