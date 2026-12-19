using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var parsed = ParsedArgs.Parse(args);
        if (parsed.HelpRequested)
        {
            PrintUsage();
            return 0;
        }

        var command = parsed.Command;
        if (string.IsNullOrWhiteSpace(command))
        {
            command = parsed.Has("--model") ? "run" : "help";
        }

        try
        {
            return command.ToLowerInvariant() switch
            {
                "models" => await ListModelsAsync(parsed),
                "validate" => Validate(parsed),
                "score-fixture" or "fixture" => ScoreFixture(parsed),
                "run" or "benchmark" => await RunBenchmarkAsync(parsed),
                "resume" or "truth-audit" => await ResumeBenchmarkAsync(parsed),
                "archive-list" or "archive" => ArchiveList(parsed),
                "migrate-archive-scores" => MigrateArchiveScores(parsed),
                "migrate-archive-identities" => MigrateArchiveIdentities(parsed),
                "rescore-archive" => RescoreArchive(parsed),
                "backfill-archive-metrics" => BackfillArchiveMetrics(parsed),
                "parse-audit" => ParseAudit(parsed),
                "autotuner" => await AutoTunerCommandAsync(parsed),
                "runtime-probe" or "probe" => await RuntimeProbeAsync(parsed),
                "campaign" => await CampaignAsync(parsed),
                "compare" => Compare(parsed),
                "export-verification-suite" => ExportVerificationSuite(parsed),
                "help" => PrintUsageAndReturn(),
                _ => UnknownCommand(command)
            };
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Aborted.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            if (parsed.Has("--verbose"))
            {
                Console.Error.WriteLine(ex);
            }

            return 1;
        }
    }

    private static async Task<int> ListModelsAsync(ParsedArgs args)
    {
        var server = args.Get("--server", "http://127.0.0.1:1234");
        using var client = new LlamaCppClient(TimeSpan.FromSeconds(args.GetInt("--timeout-seconds", BenchmarkDefaults.ModelListTimeoutSeconds)));
        var models = await client.GetModelsAsync(server);
        if (models.Count == 0)
        {
            Console.WriteLine("No models returned by server.");
            return 2;
        }

        foreach (var model in models)
        {
            Console.WriteLine(model);
        }

        return 0;
    }

    private static int Validate(ParsedArgs args)
    {
        var options = BuildOptions(args, requireModel: false, includeArchive: false);
        var store = new GroundTruthStore();
        var result = store.Validate(options.GroundTruthPath, options.SourcePath);

        Console.WriteLine($"Ground truth: {options.GroundTruthPath}");
        Console.WriteLine($"Source:       {options.SourcePath}");
        Console.WriteLine($"Expected SHA: {result.ExpectedSourceSha256}");
        Console.WriteLine($"Actual SHA:   {result.ActualSourceSha256}");
        Console.WriteLine($"Vulns:        {result.VulnerabilityCount}");
        Console.WriteLine($"Valid:        {result.IsValid}");

        foreach (var issue in result.Issues)
        {
            Console.WriteLine($"[{issue.Severity}] {issue.Message}");
        }

        return result.IsValid ? 0 : 1;
    }

    private static int ExportVerificationSuite(ParsedArgs args)
    {
        var options = BuildOptions(args, requireModel: false, includeArchive: false);
        var outDir = args.Get("--out", Path.Combine(Environment.CurrentDirectory, "artifacts", "verification-cases"));
        var fixturesDir = args.Get("--fixtures", Path.Combine(Path.GetDirectoryName(options.SourcePath) ?? Environment.CurrentDirectory, "tools", "response-fixtures"));
        var count = VerificationSuiteExporter.ExportAll(outDir, options.SourcePath, options.GroundTruthPath, fixturesDir);
        Console.WriteLine($"Exported {count} verification cases to: {Path.GetFullPath(outDir)}");
        return 0;
    }

    private static int ScoreFixture(ParsedArgs args)
    {
        var response = args.Get("--response", args.Get("--fixture", string.Empty));
        if (string.IsNullOrWhiteSpace(response))
        {
            throw new ArgumentException("score-fixture requires --response <file>.");
        }

        // Synthetic fixtures must not pollute the shared model-comparison archive pool unless
        // the caller explicitly asks to archive them via --archive <dir>.
        var options = BuildOptions(args, requireModel: false, includeArchive: args.Has("--archive"));
        var runner = new BenchmarkRunner();
        var result = runner.ScoreFixture(options, response, args.Get("--run-name", "Fixture"));
        PrintScore(result.Run1.Score);
        if (result.ServerCrashRecovery is { Crashed: true } crash)
        {
            Console.WriteLine($"Server crash recovery (non-scoring): {crash.CrashCount} crash(es), {crash.RetriesUsed}/{crash.MaxRetries} retries used, recovered={crash.Recovered}");
            foreach (var ev in crash.Events)
            {
                Console.WriteLine($"  - [{ev.Stage}] retry={ev.RetryNumber} {ev.FailureKind}: {ev.Reason} -> {ev.RecoveryAction} ({(ev.RecoverySucceeded ? "ok" : "failed")})");
            }
        }

        Console.WriteLine($"Report: {Path.Combine(result.OutputDirectory, "report.md")}");
        return 0;
    }

    private static async Task<int> RunBenchmarkAsync(ParsedArgs args)
    {
        var options = BuildOptions(args, requireModel: true, mirrorArchive: true);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        var runner = new BenchmarkRunner();
        var repeats = Math.Max(1, options.Repeats);
        IServerCrashRecoveryHandler? sharedRecovery = null;
        if (options.MaxServerCrashRetries > 0 && options.ProbeRuntime && options.ServerCrashRecoveryHandler is null)
        {
            try
            {
                sharedRecovery = await AutoSingleRunServerCrashRecoveryHandler.CaptureAsync(
                    options.ServerUrl,
                    options.ServerApiKey,
                    runtime: null,
                    options.ServerRestartTimeout,
                    cts.Token);
            }
            catch
            {
                // Best effort; BenchmarkRunner also captures if needed.
            }
        }

        if (repeats == 1)
        {
            var singleOptions = CloneOptions(options, seed: options.SeedStart ?? options.Seed, repeatGroupId: options.RepeatGroupId, repeatIndex: 1, repeatCount: 1, withTruthAudit: options.WithTruthAudit)
                .With(serverCrashRecoveryHandler: sharedRecovery);
            var result = await runner.RunAsync(singleOptions, message => Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}"), cts.Token);
            PrintCompletedRun(result);
            return 0;
        }

        var repeatGroupId = string.IsNullOrWhiteSpace(options.RepeatGroupId)
            ? "repeat-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]
            : options.RepeatGroupId;
        var seedStart = options.SeedStart ?? options.Seed;
        var results = new List<BenchmarkRunResult>();
        var auditMode = NormalizeTruthAuditRepeatMode(options.TruthAuditRepeatMode, options.WithTruthAudit);
        var archiveAfterRepeats = string.Equals(auditMode, "only-best-repeat", StringComparison.OrdinalIgnoreCase)
                                  && !string.IsNullOrWhiteSpace(options.ArchiveDirectory);

        Console.Error.WriteLine($"Running {repeats} repeat(s), group {repeatGroupId}, seeds {seedStart}..{seedStart + repeats - 1}, truth-audit={auditMode}, crash-retries={options.MaxServerCrashRetries}.");
        for (var i = 0; i < repeats; i++)
        {
            var repeatIndex = i + 1;
            var repeatOut = string.IsNullOrWhiteSpace(options.OutputDirectory)
                ? null
                : Path.Combine(options.OutputDirectory, $"repeat-{repeatIndex:D3}");
            var repeatOptions = CloneOptions(
                options,
                seed: seedStart + i,
                repeatGroupId: repeatGroupId,
                repeatIndex: repeatIndex,
                repeatCount: repeats,
                withTruthAudit: string.Equals(auditMode, "always", StringComparison.OrdinalIgnoreCase),
                outputDirectory: repeatOut,
                archiveDirectory: archiveAfterRepeats ? string.Empty : options.ArchiveDirectory)
                .With(serverCrashRecoveryHandler: sharedRecovery);

            Console.Error.WriteLine($"=== Repeat {repeatIndex}/{repeats} (seed {repeatOptions.Seed}) ===");
            var result = await runner.RunAsync(repeatOptions, message => Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}"), cts.Token);
            results.Add(result);
            PrintCompletedRun(result);
        }

        if (string.Equals(auditMode, "only-best-repeat", StringComparison.OrdinalIgnoreCase) && options.WithTruthAudit)
        {
            var best = results
                .OrderByDescending(r => r.Run2?.Score.ScorePercent ?? r.Run1.Score.ScorePercent)
                .ThenByDescending(r => r.RepeatIndex)
                .First();
            Console.Error.WriteLine($"Running truth-audit only for best repeat {best.RepeatIndex}/{best.RepeatCount}.");
            var auditOptions = CloneOptions(
                options,
                seed: best.Seed,
                repeatGroupId: repeatGroupId,
                repeatIndex: best.RepeatIndex,
                repeatCount: repeats,
                withTruthAudit: true,
                outputDirectory: best.OutputDirectory,
                archiveDirectory: string.Empty);
            await runner.AddTruthAuditAsync(best, auditOptions, message => Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}"), cts.Token);
        }

        if (archiveAfterRepeats && !string.IsNullOrWhiteSpace(options.ArchiveDirectory))
        {
            var store = new ArchiveStore(options.ArchiveDirectory);
            foreach (var result in results)
            {
                result.ArchivedRecordPath = store.Save(result, options.QuantOverride);
                MirrorScorecardToRepository(result.ArchivedRecordPath, options);
                Console.WriteLine($"Archived: {result.ArchivedRecordPath}");
            }
        }

        var mean = results.Average(r => r.Run2?.Score.ScorePercent ?? r.Run1.Score.ScorePercent);
        var bestScore = results.Max(r => r.Run2?.Score.ScorePercent ?? r.Run1.Score.ScorePercent);
        Console.WriteLine($"Repeat summary: n={results.Count}, mean={mean:0.##}, best={bestScore:0.##}, group={repeatGroupId}");
        return 0;
    }

    private static async Task<int> ResumeBenchmarkAsync(ParsedArgs args)
    {
        if (args.Has("--list"))
        {
            var runsRoot = args.GetNullable("--runs-dir");
            var maxCount = Math.Max(1, args.GetInt("--limit", 30));
            var savedRuns = ReportWriter.ListSavedRuns(runsRoot, maxCount);
            if (savedRuns.Count == 0)
            {
                Console.WriteLine("No saved runs found.");
                return 0;
            }

            Console.WriteLine($"{savedRuns.Count} saved run(s) (newest first):");
            Console.WriteLine();
            foreach (var run in savedRuns)
            {
                Console.WriteLine($"  {run.DisplayLabel}");
                Console.WriteLine($"    {run.Directory}");
            }

            return 0;
        }

        var runPath = args.GetNullable("--run") ?? args.GetNullable("--out");
        if (string.IsNullOrWhiteSpace(runPath))
        {
            throw new ArgumentException("resume requires --run <run-dir-or-run.json> (or use --list to inspect saved runs).");
        }

        var existing = ReportWriter.LoadRunResult(runPath);
        var defaultStage = string.Equals(args.Command, "truth-audit", StringComparison.OrdinalIgnoreCase)
            ? "run3"
            : "remaining";
        var stageToken = args.Get("--stage", defaultStage).Trim().ToLowerInvariant();
        var stage = stageToken switch
        {
            "run1" or "1" => BenchmarkStage.Run1,
            "run2" or "2" => BenchmarkStage.Run2,
            "run3" or "3" or "audit" or "truth-audit" => BenchmarkStage.Run3,
            "remaining" or "all" or "missing" => BenchmarkStage.Remaining,
            _ => throw new ArgumentException($"Unknown --stage '{stageToken}'. Use remaining, run1, run2 or run3.")
        };

        var allowRedo = args.Has("--redo") || args.Has("--force");
        if (stage == BenchmarkStage.Run1 && !allowRedo)
        {
            throw new InvalidOperationException("Run 1 already exists in this run. Pass --redo to overwrite Run 1 (which clears downstream Run 2/Run 3).");
        }

        if (stage == BenchmarkStage.Run2 && existing.Run2 is not null && !allowRedo)
        {
            throw new InvalidOperationException("Run 2 already exists in this run. Pass --redo to re-run Run 2 (which clears any existing Run 3).");
        }

        if (stage == BenchmarkStage.Run3 && existing.Run3 is not null && !allowRedo)
        {
            throw new InvalidOperationException("Run 3 truth audit already exists in this run. Pass --redo to re-run Run 3.");
        }

        if (stage == BenchmarkStage.Remaining && existing.Run2 is not null && existing.Run3 is not null)
        {
            Console.WriteLine("Nothing to resume: Run 1, Run 2, and Run 3 are already complete. Use --stage <run1|run2|run3> --redo to re-run a specific stage.");
            return 0;
        }

        var baseOptions = BuildOptions(args, requireModel: false, includeArchive: true, mirrorArchive: true);
        var effectiveModel = args.Has("--model") ? baseOptions.Model : existing.Model;
        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            throw new ArgumentException("No model id found in run.json; pass --model <MODEL>.");
        }

        var effectiveOptions = new BenchmarkOptions
        {
            ServerUrl = args.Has("--server")
                ? baseOptions.ServerUrl
                : (string.IsNullOrWhiteSpace(existing.ServerUrl) ? baseOptions.ServerUrl : existing.ServerUrl),
            Model = effectiveModel,
            SourcePath = baseOptions.SourcePath,
            GroundTruthPath = baseOptions.GroundTruthPath,
            AnalysisPromptPath = baseOptions.AnalysisPromptPath,
            SelfValidatePromptPath = baseOptions.SelfValidatePromptPath,
            TruthAuditPromptPath = baseOptions.TruthAuditPromptPath,
            TruthAuditPromptVersion = baseOptions.TruthAuditPromptVersion,
            SchemaPath = baseOptions.SchemaPath,
            TruthAuditSchemaPath = baseOptions.TruthAuditSchemaPath,
            OutputDirectory = existing.OutputDirectory,
            MaxTokens = args.Has("--max-tokens") ? baseOptions.MaxTokens : existing.MaxTokens,
            Seed = args.Has("--seed") ? baseOptions.Seed : existing.Seed,
            Timeout = args.Has("--timeout-seconds")
                ? baseOptions.Timeout
                : TimeSpan.FromSeconds(existing.TimeoutSeconds > 0 ? existing.TimeoutSeconds : BenchmarkDefaults.OfficialRequestTimeoutSeconds),
            AllowHashMismatch = baseOptions.AllowHashMismatch,
            SkipResponseFormat = args.Has("--skip-response-format") ? baseOptions.SkipResponseFormat : existing.SkipResponseFormat,
            DisableThinking = args.Has("--disable-thinking") ? baseOptions.DisableThinking : existing.DisableThinking,
            BenchmarkProfile = args.Has("--profile") || args.Has("--benchmark-profile") ? baseOptions.BenchmarkProfile : existing.BenchmarkProfile,
            ScoringProfile = args.Has("--scoring-profile")
                ? baseOptions.ScoringProfile
                : (existing.Run2?.Score.ScoringProfile ?? existing.Run1.Score.ScoringProfile),
            RunRun2 = true,
            WithTruthAudit = true,
            TruthAuditRepeatMode = "always",
            TruthAuditSource = baseOptions.TruthAuditSource,
            AbortOnLoop = args.Has("--no-loop-abort") ? baseOptions.AbortOnLoop : existing.AbortOnLoop,
            AbortOnReasoningLoop = args.Has("--no-reasoning-loop-abort") ? baseOptions.AbortOnReasoningLoop : existing.AbortOnReasoningLoop,
            ReasoningEffort = args.Has("--reasoning-effort") ? baseOptions.ReasoningEffort : existing.ReasoningEffort,
            ArchiveDirectory = baseOptions.ArchiveDirectory,
            ArchiveMirrorDirectory = baseOptions.ArchiveMirrorDirectory,
            QuantOverride = baseOptions.QuantOverride,
            AdjudicationPath = baseOptions.AdjudicationPath,
            ServerApiKey = baseOptions.ServerApiKey,
            ProbeRuntime = baseOptions.ProbeRuntime,
            RuntimeOverride = baseOptions.RuntimeOverride,
            PresetRuntime = existing.Runtime,
            CampaignId = existing.CampaignId,
            CampaignItemLabel = existing.CampaignItemLabel,
            MaxServerCrashRetries = baseOptions.MaxServerCrashRetries,
            ServerRestartTimeout = baseOptions.ServerRestartTimeout
        };

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        Console.Error.WriteLine($"Resuming {existing.OutputDirectory} (model={effectiveOptions.Model}, stage={stage})...");
        var runner = new BenchmarkRunner();
        var updated = await runner.ResumeOrRedoStageAsync(
            existing,
            stage,
            effectiveOptions,
            progress: message => Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}"),
            cancellationToken: cts.Token);
        PrintCompletedRun(updated);
        return 0;
    }

    private static int ArchiveList(ParsedArgs args)
    {
        var archiveDir = ResolveArchiveRoot(args);
        var benchmark = args.GetNullable("--benchmark");
        var store = new ArchiveStore(archiveDir);
        var groups = store.LoadGroups(benchmark);

        Console.WriteLine($"Archive: {archiveDir}");
        if (groups.Count == 0)
        {
            Console.WriteLine("No archived runs found. Run a benchmark first (archiving is on by default).");
            return 0;
        }

        Console.WriteLine($"{groups.Count} model/quant group(s):");
        Console.WriteLine();
        foreach (var group in groups)
        {
            Console.WriteLine($"  {group.ModelFamily} · {group.Quant}");
            Console.WriteLine($"    runs={group.RunCount}  best={group.BestScorePercent:0.##}  median={group.MedianScorePercent:0.##}  avg={group.AverageScorePercent:0.##}  σ={group.ScoreStdDev:0.##}  range={group.MinScorePercent:0.##}-{group.MaxScorePercent:0.##}");
        }

        if (groups.Any(g => string.Equals(g.Quant, ModelIdentity.UnknownQuant, StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine();
            Console.WriteLine("Hinweis: unknown-quant kann in den archive/*.json Scorecards manuell korrigiert werden.");
            Console.WriteLine("         modelFamily/quant bearbeiten, speichern, dann archive-list/compare bzw. Archiv neu laden.");
        }

        return 0;
    }

    private static int MigrateArchiveScores(ParsedArgs args)
    {
        var paths = BenchmarkPathResolver.Resolve();
        var archiveDir = ResolveArchiveRoot(args, paths);
        var assumeProfile = args.Get("--assume-profile", ScoringProfiles.OfficialV1Name);
        var write = args.Has("--write") && !args.Has("--dry-run");
        var groundTruthPath = ResolveOptionPath(args, "--ground-truth", paths.GroundTruthPath);
        var sourcePath = ResolveOptionPath(args, "--source", paths.SourcePath);
        var backupDir = args.GetNullable("--backup");
        if (write && string.IsNullOrWhiteSpace(backupDir))
        {
            backupDir = Path.Combine(archiveDir, "_migration-backup", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        }

        var options = new ArchiveMigrationOptions
        {
            AssumedProfile = assumeProfile,
            Write = write,
            BackupDirectory = backupDir,
            GroundTruthSha256 = File.Exists(groundTruthPath) ? GroundTruthStore.ComputeSha256(groundTruthPath) : string.Empty,
            SourceSha256 = File.Exists(sourcePath) ? GroundTruthStore.ComputeSha256(sourcePath) : string.Empty
        };

        var result = new ArchiveStore(archiveDir).MigrateScores(options);
        Console.WriteLine($"Archive: {archiveDir}");
        Console.WriteLine($"Mode: {(write ? "write" : "dry-run")}");
        Console.WriteLine($"Assumed profile: {assumeProfile}");
        if (!string.IsNullOrWhiteSpace(result.BackupDirectory))
        {
            Console.WriteLine($"Backup: {result.BackupDirectory}");
        }

        Console.WriteLine($"Files scanned: {result.FilesScanned}");
        Console.WriteLine($"Files needing changes: {result.FilesChanged}");
        Console.WriteLine($"Files written: {result.FilesWritten}");
        Console.WriteLine($"Runs migrated: {result.RunsMigrated}");
        Console.WriteLine($"Runs already versioned: {result.RunsAlreadyVersioned}");

        foreach (var file in result.Files.Where(f => f.Changed || !string.IsNullOrWhiteSpace(f.Warning)))
        {
            var marker = file.Warning is not null ? "WARN" : (file.Written ? "WRITE" : "DRY");
            Console.WriteLine($"  [{marker}] {file.Path} migratedRuns={file.MigratedRuns} alreadyVersioned={file.AlreadyVersionedRuns}{(string.IsNullOrWhiteSpace(file.Warning) ? string.Empty : " warning=" + file.Warning)}");
        }

        if (!write && result.FilesChanged > 0)
        {
            Console.WriteLine("Dry-run only. Re-run with --write to update scorecards without changing point values.");
        }

        return 0;
    }

    private static int MigrateArchiveIdentities(ParsedArgs args)
    {
        var paths = BenchmarkPathResolver.Resolve();
        var archiveDir = ResolveArchiveRoot(args, paths);
        var write = args.Has("--write") && !args.Has("--dry-run");
        var backfillRuntime = !args.Has("--no-runtime-metadata");
        var backupDir = args.GetNullable("--backup");
        if (write && string.IsNullOrWhiteSpace(backupDir))
        {
            backupDir = Path.Combine(archiveDir, "_migration-backup", "identities-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        }

        var result = new ArchiveStore(archiveDir).MigrateIdentities(new ArchiveIdentityMigrationOptions
        {
            Write = write,
            BackupDirectory = backupDir,
            BackfillRuntimeMetadata = backfillRuntime
        });

        Console.WriteLine($"Archive:       {archiveDir}");
        Console.WriteLine($"Mode:          {(write ? "write" : "dry-run")}");
        Console.WriteLine($"Runtime meta:  {(backfillRuntime ? "backfill enabled" : "skipped")}");
        if (!string.IsNullOrWhiteSpace(result.BackupDirectory))
        {
            Console.WriteLine($"Backup:        {result.BackupDirectory}");
        }

        Console.WriteLine($"Files scanned: {result.FilesScanned}");
        Console.WriteLine($"Files changed: {result.FilesChanged}");
        Console.WriteLine($"Files moved:   {result.FilesMoved}");
        Console.WriteLine($"Files written: {result.FilesWritten}");

        foreach (var file in result.Files.Where(f => f.Moved || !string.IsNullOrWhiteSpace(f.Warning)))
        {
            var marker = file.Warning is not null ? "WARN" : (file.Written ? "MOVE" : "DRY");
            var methodNote = string.IsNullOrWhiteSpace(file.QuantMethod) ? string.Empty : $" [method={file.QuantMethod}]";
            Console.WriteLine($"  [{marker}] {file.OldGroupKey} -> {file.NewGroupKey}{methodNote}{(file.Warning is null ? string.Empty : " warning=" + file.Warning)}");
        }

        if (!write && result.FilesChanged > 0)
        {
            Console.WriteLine("Dry-run only. Re-run with --write to normalize identities and move files (backup is created automatically).");
        }

        return result.HasWarnings ? 1 : 0;
    }

    private static int RescoreArchive(ParsedArgs args)
    {
        var paths = BenchmarkPathResolver.Resolve();
        var archiveDir = ResolveArchiveRoot(args, paths);
        var write = args.Has("--write") && !args.Has("--dry-run");
        var backupDir = args.GetNullable("--backup");
        if (write && string.IsNullOrWhiteSpace(backupDir))
        {
            backupDir = Path.Combine(archiveDir, "_migration-backup", "rescore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        }

        var mirrorDir = args.GetNullable("--mirror");
        if (string.IsNullOrWhiteSpace(mirrorDir) && !args.Has("--no-mirror") && !args.Has("--archive"))
        {
            mirrorDir = paths.RepositoryArchiveRoot;
        }

        var result = new ArchiveRescorer(archiveDir).Run(new ArchiveRescoreOptions
        {
            SourcePath = ResolveOptionPath(args, "--source", paths.SourcePath),
            GroundTruthPath = ResolveOptionPath(args, "--ground-truth", paths.GroundTruthPath),
            ScoringProfile = args.GetNullable("--scoring-profile"),
            OnlyOutdatedParser = args.Has("--only-outdated"),
            ModelFilter = args.GetNullable("--model") ?? args.GetNullable("--family"),
            AllowHashMismatch = args.Has("--allow-hash-mismatch"),
            Write = write,
            BackupDirectory = backupDir,
            MirrorArchiveDirectory = mirrorDir
        });

        Console.WriteLine($"Archive:         {archiveDir}");
        Console.WriteLine($"Parser version:  {ResponseParser.CurrentParserVersion}");
        Console.WriteLine($"Mode:            {(write ? "write" : "dry-run")}");
        if (!string.IsNullOrWhiteSpace(result.BackupDirectory))
        {
            Console.WriteLine($"Backup:          {result.BackupDirectory}");
        }

        Console.WriteLine($"Scanned: {result.Scanned}  eligible: {result.Eligible}  changed: {result.Changed}  score-changed: {result.ScoreChanged}  written: {result.Written}");
        Console.WriteLine($"Skipped: current={result.SkippedCurrent}  missing-artifacts={result.SkippedMissingArtifacts}  hash-mismatch={result.SkippedHashMismatch}  warnings={result.Warnings}");

        foreach (var file in result.Files.Where(f => f.Changed || f.ScoreChanged || !string.IsNullOrWhiteSpace(f.Warning)))
        {
            var tag = file.Warning is not null && !file.Changed ? "SKIP" : (file.Written ? "WRITE" : "DRY");
            var delta = file.OldPrimaryScore.HasValue && file.NewPrimaryScore.HasValue
                ? $" {file.OldPrimaryScore.Value:0.##}->{file.NewPrimaryScore.Value:0.##}"
                : string.Empty;
            var warn = string.IsNullOrWhiteSpace(file.Warning) ? string.Empty : $" ({file.Warning})";
            Console.WriteLine($"  [{tag}] {file.GroupKey} {Path.GetFileName(file.Path)} {file.OldParserVersion}->{file.NewParserVersion}{delta}{warn}");
        }

        if (!write && result.Changed > 0)
        {
            Console.WriteLine("Dry-run only. Re-run with --write to update archive scorecards from saved local Runs/ artifacts.");
        }

        return result.Warnings > 0 ? 1 : 0;
    }

    private static int BackfillArchiveMetrics(ParsedArgs args)
    {
        var archiveDir = ResolveArchiveRoot(args);
        var write = args.Has("--write") && !args.Has("--dry-run");
        var backup = args.GetNullable("--backup");
        if (write && string.IsNullOrWhiteSpace(backup))
            backup = Path.Combine(archiveDir, "_migration-backup", "v0.7.3-behavioral-metrics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var result = new ArchiveMetricsBackfiller(archiveDir).Run(new() { Write = write, BackupDirectory = backup });
        Console.WriteLine($"Archive: {archiveDir}"); Console.WriteLine($"Mode: {(write ? "write" : "dry-run")}");
        if (backup is not null) Console.WriteLine($"Backup: {backup}");
        Console.WriteLine($"Scanned: {result.Scanned}  complete: {result.Complete}  partial: {result.Partial}  unavailable: {result.Unavailable}");
        Console.WriteLine($"Already current: {result.AlreadyCurrent}  would write: {result.WouldWrite}  written: {result.Written}  backups: {result.Backups}  invariant failures: {result.InvariantFailures}");
        foreach (var file in result.Files.Where(x => x.WouldWrite || x.Warning is not null)) Console.WriteLine($"  [{(file.Warning is not null ? "WARN" : file.Written ? "WRITE" : "DRY")}] {file.Path}{(file.Warning is null ? "" : " warning=" + file.Warning)}");
        return result.HasErrors ? 1 : 0;
    }

    /// <summary>Diagnostics: which engine/backend/build answers at --server, and how that was determined.</summary>
    private static async Task<int> RuntimeProbeAsync(ParsedArgs args)
    {
        var server = args.Get("--server", "http://127.0.0.1:1234");
        RuntimeOverride? manual = args.Has("--backend") || args.Has("--engine")
            ? new RuntimeOverride { Backend = args.GetNullable("--backend"), Engine = args.GetNullable("--engine"), EngineVersion = args.GetNullable("--engine-version"), RuntimeLabel = args.GetNullable("--runtime-label") }
            : null;
        using var probe = new ServerRuntimeProbe(timeout: TimeSpan.FromSeconds(args.GetInt("--timeout-seconds", 8)));
        var runtime = await probe.ProbeAsync(server, manual, inspectLocalProcess: !args.Has("--no-process-inspection"));
        Console.WriteLine($"Server:   {server}");
        Console.WriteLine($"Runtime:  {runtime.DisplayLabel}");
        Console.WriteLine($"Engine:   {runtime.Engine} {runtime.EngineVersion}");
        Console.WriteLine($"Backend:  {runtime.Backend} (source: {runtime.BackendSource}{(string.IsNullOrWhiteSpace(runtime.BackendDetail) ? string.Empty : ", " + runtime.BackendDetail)})");
        Console.WriteLine($"Binary:   {runtime.ServerBinary ?? "-"} (pid {runtime.ProcessId?.ToString() ?? "-"})");
        Console.WriteLine($"Model:    {runtime.ModelPath ?? "-"} alias={runtime.ModelAlias ?? "-"} ftype={runtime.ModelFtype ?? "-"}");
        Console.WriteLine($"Launch:   ctx={runtime.ContextSize?.ToString() ?? "-"} ngl={runtime.GpuLayers?.ToString() ?? "-"} threads={runtime.Threads?.ToString() ?? "-"}/{runtime.BatchThreads?.ToString() ?? "-"} batch={runtime.BatchSize?.ToString() ?? "-"}/{runtime.UBatchSize?.ToString() ?? "-"} kv={runtime.KvTypeK ?? "-"}/{runtime.KvTypeV ?? "-"} fa={runtime.FlashAttention ?? "-"} spec={runtime.SpecType ?? "-"} parallel={runtime.Parallel?.ToString() ?? "-"}");
        if (!string.Equals(runtime.EffectiveDrafterMode, DrafterClassifier.None, StringComparison.Ordinal))
        {
            Console.WriteLine($"Drafter:  {DrafterClassifier.FormatSummary(runtime.EffectiveDrafterMode, runtime.DraftModel, runtime.SpecType, runtime.DraftNMax)} (mode={runtime.EffectiveDrafterMode}, ngld={runtime.DraftGpuLayers?.ToString() ?? "-"}, p-min={runtime.DraftPMin?.ToString("0.##") ?? "-"})");
        }

        if (runtime.EngramDisplayLabel is { Length: > 0 } engramDisplay)
        {
            Console.WriteLine($"Engram:   {engramDisplay}{(string.IsNullOrWhiteSpace(runtime.EngramFile) ? string.Empty : $" [{runtime.EngramFile}]")}");
        }

        if (runtime.LoraAdapters is { Count: > 0 } loras)
        {
            var loraLine = runtime.HasActiveLora
                ? runtime.ActiveLoraSummary
                : $"none active ({loras.Count} preloaded)";
            Console.WriteLine($"LoRAs:    {loraLine}");
        }
        if (runtime.Devices.Count > 0)
        {
            Console.WriteLine($"Devices:  {string.Join(" | ", runtime.Devices)}");
        }

        if (!string.IsNullOrWhiteSpace(runtime.CommandLine))
        {
            Console.WriteLine($"Command:  {runtime.CommandLine}");
        }

        foreach (var note in runtime.ProbeNotes)
        {
            Console.WriteLine($"Note:     {note}");
        }

        if (args.Has("--json"))
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(runtime, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }

        return runtime.HasKnownBackend ? 0 : 3;
    }

    private static AutoTunerConnection ResolveAutoTuner(ParsedArgs args)
    {
        var connection = AutoTunerDiscovery.Discover(args.GetNullable("--autotuner-url"), args.GetNullable("--autotuner-token"), args.GetNullable("--autotuner-sidecar"));
        if (connection is null)
        {
            throw new InvalidOperationException(
                "AutoTuner control API not found. Enable it in the AutoTuner (⋯ → Settings → External control API) so it writes "
                + AutoTunerDiscovery.DefaultSidecarPath + ", or pass --autotuner-url http://127.0.0.1:1233 --autotuner-token <key> "
                + $"(env {AutoTunerDiscovery.UrlEnvironmentVariable}/{AutoTunerDiscovery.KeyEnvironmentVariable} also work).");
        }

        if (!connection.HasToken)
        {
            Console.Error.WriteLine("Warning: no AutoTuner token found; authenticated endpoints will fail unless the tuner runs without a token.");
        }

        return connection;
    }

    private static async Task<int> AutoTunerCommandAsync(ParsedArgs args)
    {
        var connection = ResolveAutoTuner(args);
        using var client = new AutoTunerClient(connection, timeout: TimeSpan.FromSeconds(180));
        var health = await client.GetHealthAsync();
        Console.WriteLine($"AutoTuner {health.Version} ({health.Service}, {health.Status}) at {connection.BaseUrl} [{connection.Source}]");

        var what = (args.GetNullable("--list") ?? args.GetNullable("--show") ?? "all").Trim().ToLowerInvariant();
        var settingsModel = args.GetNullable("--settings") ?? (what == "settings" ? args.GetNullable("--model") : null);
        if (what is "all" or "models")
        {
            var models = await client.GetModelsAsync();
            Console.WriteLine();
            Console.WriteLine($"{models.Count} model(s):");
            foreach (var model in models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
            {
                var detail = new List<string>();
                if (!string.IsNullOrWhiteSpace(model.Quant)) detail.Add(model.Quant!);
                if (model.ParamsB is > 0) detail.Add($"{model.ParamsB:0.#}B");
                if (model.ContextWindow > 0) detail.Add($"ctx {model.ContextWindow}");
                if (model.IsMoe && model.ExpertUsedCountDefault is > 0 && model.ExpertCount is > 0) detail.Add($"MoE {model.ExpertUsedCountDefault}/{model.ExpertCount}");
                if (model.IndexerTopKDefault is > 0) detail.Add($"QSA {model.IndexerTopKDefault}");
                if (model.LoraCount is > 0) detail.Add($"{model.LoraCount} LoRAs");
                if (!string.IsNullOrWhiteSpace(model.DefaultRuntimeId)) detail.Add("runtime " + model.DefaultRuntimeId);
                var state = model.Runnable ? string.Empty : $"  [not runnable: {model.UnavailableReason}]";
                Console.WriteLine($"  {model.Id}  {model.Name}  ({string.Join(", ", detail)}){state}");
            }
        }

        if (what is "all" or "runtimes" or "builds")
        {
            var runtimes = await client.GetRuntimesAsync();
            Console.WriteLine();
            Console.WriteLine(runtimes.Count == 0 ? "No runtimes reported (AutoTuner older than v5.3.9?)." : $"{runtimes.Count} llama-server build(s):");
            foreach (var runtime in runtimes)
            {
                Console.WriteLine($"  {runtime.Id}  {runtime.Label}  backend={runtime.Backend} build={runtime.Build ?? runtime.BuildInfo ?? "?"}{(runtime.IsDefault ? " [default]" : string.Empty)}{(runtime.Available ? string.Empty : "  [unavailable: " + runtime.UnavailableReason + "]")}");
            }
        }

        if (what is "all" or "status")
        {
            var status = await client.GetStatusAsync();
            Console.WriteLine();
            Console.WriteLine($"Status: {status.Status}, active={status.ActiveModel ?? "-"}, loading={status.LoadingModel ?? "-"}, managed_by={status.ManagedBy ?? "-"}, backend_url={status.BackendUrl ?? "-"}");
            if (status.Runtime is not null || status.Launch is not null)
            {
                Console.WriteLine("Runtime: " + status.ToRuntimeInfo(health.Version).Summary());
            }

            var mem = status.Memory?.FormatSummary();
            if (!string.IsNullOrWhiteSpace(mem))
            {
                Console.WriteLine("Memory:  " + mem);
            }
        }

        if (what is "all" or "loras")
        {
            try
            {
                var loras = await client.GetLoraAdaptersAsync();
                Console.WriteLine();
                Console.WriteLine($"LoRAs on {loras.ModelId ?? "-"}: {loras.ActiveCount}/{loras.Count} active");
                foreach (var a in loras.Adapters)
                {
                    var active = a.Active ?? Math.Abs(a.Scale ?? 0.0) > 1e-9;
                    Console.WriteLine($"  [{(active ? "*" : " ")}] #{a.Id?.ToString() ?? "?"} {a.FileName ?? a.Name ?? "adapter"}  scale={(a.Scale ?? 0.0):0.##}");
                }
            }
            catch (AutoTunerApiException ex) when (ex.Code is "no_active_model" or "no_loras_loaded" or "lora_unsupported" or "not_found")
            {
                if (what == "loras")
                {
                    Console.WriteLine($"LoRAs: {ex.Message}");
                }
            }
        }

        if (what == "settings" || !string.IsNullOrWhiteSpace(settingsModel))
        {
            var snapshot = await client.GetSettingsAsync(settingsModel);
            Console.WriteLine();
            Console.WriteLine($"Settings for {snapshot.ModelName ?? snapshot.ModelId} (mode={snapshot.Mode ?? "?"}, slot={snapshot.ProfileSlot ?? "?"}, target={snapshot.PerformanceTarget ?? "?"}, runtime={snapshot.RuntimeId ?? "-"}):");
            if (snapshot.Memory is not null)
            {
                var mem = snapshot.Memory.FormatSummary();
                if (!string.IsNullOrWhiteSpace(mem)) Console.WriteLine("  Memory: " + mem);
            }

            if (snapshot.Values is not null)
            {
                foreach (var key in new[] { "ctx", "cache_k", "cache_v", "ngl", "n_cpu_moe", "load_mode", "expert_used_count", "indexer_top_k", "yarn_attn_factor", "reasoning", "reasoning_format", "think_budget", "reasoning_preserve" })
                {
                    if (snapshot.Values.TryGetValue(key, out var val))
                    {
                        Console.WriteLine($"  {key} = {val.GetRawText()}");
                    }
                }
            }
        }

        return 0;
    }

    private static async Task<int> CampaignAsync(ParsedArgs args)
    {
        var baseOptions = BuildOptions(args, requireModel: false, mirrorArchive: true);
        var useAutoTuner = !args.Has("--no-autotuner");
        AutoTunerConnection? connection = useAutoTuner ? ResolveAutoTuner(args) : null;
        var repeats = Math.Max(1, args.GetInt("--repeats", 1));
        var items = new List<CampaignItem>();

        var planPath = args.GetNullable("--plan");
        if (!string.IsNullOrWhiteSpace(planPath))
        {
            items.AddRange(ReadPlanFile(planPath, repeats));
        }

        var modelsArgument = args.GetNullable("--models") ?? args.GetNullable("--model");
        var cliSettings = ParseSettingsJson(args.GetNullable("--autotuner-settings"));
        var cliForceRestart = args.Has("--force-restart");
        if (!string.IsNullOrWhiteSpace(modelsArgument))
        {
            var requestedModels = modelsArgument.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var requestedRuntimes = (args.GetNullable("--runtimes") ?? args.GetNullable("--backends") ?? "default")
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            // --quant labels exactly one model. Applied to a multi-model campaign it would stamp the
            // same quant onto every model and split each run away from its real archive group.
            var itemQuant = requestedModels.Length == 1 ? baseOptions.QuantOverride : null;
            if (requestedModels.Length > 1 && !string.IsNullOrWhiteSpace(baseOptions.QuantOverride))
            {
                Console.Error.WriteLine("Ignoring --quant for a multi-model campaign; set a per-item \"quant\" in a --plan file instead.");
            }

            if (connection is null)
            {
                items.AddRange(requestedModels.Select(model => new CampaignItem { ModelId = model, ModelName = model, Repeats = repeats, QuantOverride = itemQuant, Settings = cliSettings, ForceRestart = cliForceRestart }));
            }
            else
            {
                using var client = new AutoTunerClient(connection, timeout: TimeSpan.FromSeconds(180));
                var catalogue = await client.GetModelsAsync();
                var runtimes = await client.GetRuntimesAsync();
                foreach (var requested in requestedModels)
                {
                    var model = catalogue.FirstOrDefault(m => string.Equals(m.Id, requested, StringComparison.OrdinalIgnoreCase))
                                ?? catalogue.FirstOrDefault(m => string.Equals(m.Name, requested, StringComparison.OrdinalIgnoreCase))
                                ?? catalogue.FirstOrDefault(m => string.Equals(Path.GetFileNameWithoutExtension(m.Path), requested, StringComparison.OrdinalIgnoreCase))
                                ?? catalogue.FirstOrDefault(m => m.Name.Contains(requested, StringComparison.OrdinalIgnoreCase) || m.Id.Contains(requested, StringComparison.OrdinalIgnoreCase));
                    if (model is null)
                    {
                        throw new ArgumentException($"AutoTuner does not list a model matching '{requested}'. Use 'autotuner --list models' to see ids.");
                    }

                    if (!model.Runnable)
                    {
                        Console.Error.WriteLine($"Skipping {model.Name}: {model.UnavailableReason}");
                        continue;
                    }

                    foreach (var runtime in ResolveRuntimes(requestedRuntimes, runtimes, model))
                    {
                        items.Add(new CampaignItem
                        {
                            ModelId = model.Id,
                            ModelName = model.Name,
                            RuntimeId = runtime?.Id,
                            RuntimeLabel = runtime?.DisplayLabel,
                            Repeats = repeats,
                            QuantOverride = itemQuant,
                            Settings = cliSettings is null ? null : new Dictionary<string, object?>(cliSettings, StringComparer.Ordinal),
                            ForceRestart = cliForceRestart
                        });
                    }
                }
            }
        }

        if (items.Count == 0)
        {
            throw new ArgumentException("campaign needs --models <id,id,...> (optionally --runtimes <id,id|all|default>) or --plan <file.json>.");
        }

        var plan = new CampaignPlan
        {
            CampaignId = args.Get("--campaign-id", string.Empty),
            Items = items,
            BaseOptions = baseOptions,
            AutoTuner = connection,
            SwitchTimeout = TimeSpan.FromSeconds(args.GetInt("--switch-timeout-seconds", 900)),
            StopOnError = args.Has("--stop-on-error"),
            StopServerAtEnd = !args.Has("--keep-server"),
            SeedStart = args.GetNullable("--seed-start") is { } seedText && int.TryParse(seedText, out var seed) ? seed : null
        };

        Console.Error.WriteLine($"Campaign plan: {items.Count} item(s) × repeats → {plan.TotalRuns} run(s):");
        foreach (var item in items)
        {
            Console.Error.WriteLine($"  - {item.Label} ×{item.Repeats}");
        }

        var runner = new CampaignRunner();
        using var cts = new CancellationTokenSource();
        var interrupts = 0;
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            interrupts++;
            if (interrupts == 1)
            {
                Console.Error.WriteLine("Ctrl+C: finishing the current run, then stopping the campaign (press Ctrl+C again to abort immediately).");
                runner.RequestStop(CampaignStopMode.AfterCurrentRun);
            }
            else
            {
                Console.Error.WriteLine("Ctrl+C again: aborting immediately.");
                runner.RequestStop(CampaignStopMode.Immediately);
                cts.Cancel();
            }
        };

        var summary = await runner.RunAsync(
            plan,
            message => Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}"),
            onResultCompleted: PrintCompletedRun,
            cancellationToken: cts.Token);

        Console.WriteLine();
        Console.WriteLine($"Campaign {summary.CampaignId}: stop={summary.StopMode}");
        foreach (var item in summary.Items)
        {
            Console.WriteLine($"  {item.State,-9} {item.Label}  repeats {item.RepeatsCompleted}/{item.RepeatsPlanned}  backend={item.Backend ?? "?"} build={item.Build ?? "?"}  best={(item.BestScore.HasValue ? item.BestScore.Value.ToString("0.##") : "-")} mean={(item.MeanScore.HasValue ? item.MeanScore.Value.ToString("0.##") : "-")}{(item.ServerCrashCount > 0 ? $"  crashes={item.ServerCrashCount} retries={item.ServerCrashRetriesUsed}" : string.Empty)}  {item.Message}");
        }

        return summary.Items.Any(i => i.State == "Failed") ? 1 : 0;
    }

    private static IEnumerable<AutoTunerRuntime?> ResolveRuntimes(string[] requested, IReadOnlyList<AutoTunerRuntime> runtimes, AutoTunerModel model)
    {
        foreach (var token in requested)
        {
            var key = token.Trim().ToLowerInvariant();
            if (key is "default" or "")
            {
                var preferred = runtimes.FirstOrDefault(r => string.Equals(r.Id, model.DefaultRuntimeId, StringComparison.OrdinalIgnoreCase));
                yield return preferred; // null = let the AutoTuner pick
                continue;
            }

            if (key == "all")
            {
                foreach (var runtime in runtimes.Where(r => r.Available))
                {
                    yield return runtime;
                }

                continue;
            }

            var match = runtimes.FirstOrDefault(r => string.Equals(r.Id, token, StringComparison.OrdinalIgnoreCase))
                        ?? runtimes.FirstOrDefault(r => string.Equals(r.Label, token, StringComparison.OrdinalIgnoreCase))
                        ?? runtimes.FirstOrDefault(r => r.Id.Contains(token, StringComparison.OrdinalIgnoreCase) || r.Label.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                // A bare backend name selects every available build of that backend.
                var backend = RuntimeKeys.NormalizeBackend(token);
                var byBackend = runtimes.Where(r => r.Available && RuntimeKeys.NormalizeBackend(r.Backend) == backend && backend != ServerRuntimeInfo.UnknownValue).ToList();
                if (byBackend.Count == 0)
                {
                    throw new ArgumentException($"AutoTuner does not list a runtime matching '{token}'. Use 'autotuner --list runtimes'.");
                }

                foreach (var runtime in byBackend)
                {
                    yield return runtime;
                }

                continue;
            }

            yield return match;
        }
    }

    private static IEnumerable<CampaignItem> ReadPlanFile(string path, int defaultRepeats)
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path, System.Text.Encoding.UTF8));
        var root = document.RootElement;
        var array = root.ValueKind == System.Text.Json.JsonValueKind.Array
            ? root
            : root.TryGetProperty("items", out var items) ? items : default;
        if (array.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            throw new ArgumentException("Plan file must be a JSON array or an object with an 'items' array of {modelId, runtimeId?, repeats?, quant?}.");
        }

        foreach (var item in array.EnumerateArray())
        {
            string? Read(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
            var modelId = Read("modelId") ?? Read("model_id") ?? Read("model") ?? throw new ArgumentException("Plan item without modelId.");
            Dictionary<string, object?>? settings = null;
            if ((item.TryGetProperty("settings", out var settingsEl) || item.TryGetProperty("overrides", out settingsEl))
                && settingsEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                settings = JsonObjectToDictionary(settingsEl);
            }

            var forceRestart = (item.TryGetProperty("forceRestart", out var frEl) || item.TryGetProperty("force_restart", out frEl))
                && frEl.ValueKind == System.Text.Json.JsonValueKind.True;

            yield return new CampaignItem
            {
                ModelId = modelId,
                ModelName = Read("modelName") ?? Read("name") ?? modelId,
                RuntimeId = Read("runtimeId") ?? Read("runtime_id") ?? Read("runtime"),
                RuntimeLabel = Read("runtimeLabel"),
                Repeats = item.TryGetProperty("repeats", out var repeats) && repeats.TryGetInt32(out var count) ? Math.Max(1, count) : defaultRepeats,
                QuantOverride = Read("quant"),
                Settings = settings,
                ForceRestart = forceRestart
            };
        }
    }

    private static Dictionary<string, object?>? ParseSettingsJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        using var doc = System.Text.Json.JsonDocument.Parse(rawJson);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new ArgumentException("--autotuner-settings must be a JSON object, e.g. '{\"expert_used_count\":12}'.");
        }

        return JsonObjectToDictionary(doc.RootElement);
    }

    private static Dictionary<string, object?> JsonObjectToDictionary(System.Text.Json.JsonElement obj)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.ValueKind switch
            {
                System.Text.Json.JsonValueKind.String => prop.Value.GetString(),
                System.Text.Json.JsonValueKind.True => true,
                System.Text.Json.JsonValueKind.False => false,
                System.Text.Json.JsonValueKind.Null => null,
                System.Text.Json.JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? l : prop.Value.GetDouble(),
                _ => prop.Value.Clone()
            };
        }

        return dict;
    }

    /// <summary>
    /// Local-only parser regression audit: re-parses and re-scores every stored run.json
    /// response with the current parser and reports where parse mode, finding count, or score
    /// changed. Nothing is written to the archive; prompts/responses never leave the machine.
    /// </summary>
    private static int ParseAudit(ParsedArgs args)
    {
        var paths = BenchmarkPathResolver.Resolve();
        var runsRoot = args.GetNullable("--runs") is { } explicitRuns && !string.IsNullOrWhiteSpace(explicitRuns)
            ? Path.GetFullPath(explicitRuns)
            : paths.RunsRoot;
        if (!Directory.Exists(runsRoot))
        {
            Console.Error.WriteLine($"Runs directory not found: {runsRoot}");
            return 2;
        }

        var groundTruthPath = ResolveOptionPath(args, "--ground-truth", paths.GroundTruthPath);
        var groundTruth = new GroundTruthStore().Load(groundTruthPath);
        var groundTruthSha = GroundTruthStore.ComputeSha256(groundTruthPath);
        var source = SourceDocument.Load(ResolveOptionPath(args, "--source", paths.SourcePath));
        var parser = new ResponseParser();
        var scorer = new ScoringEngine();
        // A parser replay must hold the scorer constant: rescore each run with the profile it was
        // stored with unless a profile is requested explicitly (then the delta mixes both effects).
        var explicitProfile = args.GetNullable("--scoring-profile");
        ScoringProfile ProfileFor(ScoringResult stored)
            => !string.IsNullOrWhiteSpace(explicitProfile)
                ? ScoringProfiles.Get(explicitProfile)
                : ScoringProfiles.TryGet(stored.ScoringProfile, out var storedProfile) ? storedProfile : ScoringProfiles.Latest;
        var onlyChanged = !args.Has("--all");
        var readOptions = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };

        var rows = new List<string[]>();
        int runs = 0, changedMode = 0, changedFindings = 0, changedScore = 0, repaired = 0, gained = 0, lost = 0;
        double scoreDeltaSum = 0;
        var modeTransitions = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var directory in Directory.EnumerateDirectories(runsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var runJson = Path.Combine(directory, "run.json");
            if (!File.Exists(runJson))
            {
                continue;
            }

            BenchmarkRunResult? stored;
            try
            {
                stored = System.Text.Json.JsonSerializer.Deserialize<BenchmarkRunResult>(RunArtifactReader.StripUtf8Bom(File.ReadAllBytes(runJson)), readOptions);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
            {
                Console.Error.WriteLine($"[skip] {Path.GetFileName(directory)}: {ex.Message}");
                continue;
            }

            if (stored is null)
            {
                continue;
            }

            foreach (var artifacts in new[] { stored.Run1, stored.Run2 })
            {
                if (artifacts is null || string.Equals(artifacts.RunKind, "truth_audit", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                runs++;
                var split = BenchmarkRunner.ExtractInlineThinkBlocks(artifacts.Response ?? string.Empty);
                var parse = parser.Parse(split.OutputContent);
                var score = scorer.Score(artifacts.RunName, parse.Findings, groundTruth, source, ProfileFor(artifacts.Score), new ScoreComputationContext
                {
                    GroundTruthSha256 = groundTruthSha,
                    SourceSha256 = source.Sha256,
                    PromptVersion = artifacts.PromptVersion
                });

                var oldMode = string.IsNullOrWhiteSpace(artifacts.Parse.ParseMode) ? "unknown" : artifacts.Parse.ParseMode;
                var oldCount = artifacts.Parse.Findings.Count;
                var oldScore = artifacts.Score.ScorePercent;
                var modeChanged = !string.Equals(oldMode, parse.ParseMode, StringComparison.Ordinal);
                var countChanged = oldCount != parse.Findings.Count;
                var scoreChanged = Math.Abs(oldScore - score.ScorePercent) > 0.0001;
                if (modeChanged) { changedMode++; var key = $"{oldMode} -> {parse.ParseMode}"; modeTransitions[key] = modeTransitions.TryGetValue(key, out var n) ? n + 1 : 1; }
                if (countChanged) changedFindings++;
                if (scoreChanged) { changedScore++; scoreDeltaSum += score.ScorePercent - oldScore; if (score.ScorePercent > oldScore) gained++; else lost++; }
                if (parse.Repairs.Count > 0) repaired++;

                if (!onlyChanged || modeChanged || countChanged || scoreChanged)
                {
                    rows.Add([
                        Path.GetFileName(directory),
                        artifacts.RunName,
                        stored.Model,
                        artifacts.Score.ParserVersion,
                        oldMode,
                        parse.ParseMode,
                        oldCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        parse.Findings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        oldScore.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                        score.ScorePercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                        string.Join("|", parse.Repairs),
                        (artifacts.Response?.Length ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    ]);
                }
            }
        }

        Console.WriteLine($"Parser audit ({ResponseParser.CurrentParserVersion}, profile {(string.IsNullOrWhiteSpace(explicitProfile) ? "as stored per run" : ScoringProfiles.Get(explicitProfile).Name)}) over {runsRoot}");
        Console.WriteLine($"Detection runs re-parsed: {runs}");
        Console.WriteLine($"Parse mode changed: {changedMode} | finding count changed: {changedFindings} | score changed: {changedScore} (gained {gained}, lost {lost}, net delta sum {scoreDeltaSum:+0.##;-0.##;0})");
        Console.WriteLine($"Runs needing lenient JSON repair: {repaired}");
        foreach (var transition in modeTransitions.OrderByDescending(kvp => kvp.Value))
        {
            Console.WriteLine($"  {transition.Value,4}  {transition.Key}");
        }

        Console.WriteLine();
        Console.WriteLine("run_dir,run,model,stored_parser,old_mode,new_mode,old_findings,new_findings,old_score,new_score,repairs,response_chars");
        foreach (var row in rows)
        {
            Console.WriteLine(string.Join(",", row.Select(cell => cell.Contains(',') || cell.Contains('"') ? "\"" + cell.Replace("\"", "\"\"") + "\"" : cell)));
        }

        var outPath = args.GetNullable("--out");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)) ?? ".");
            File.WriteAllLines(outPath, new[] { "run_dir,run,model,stored_parser,old_mode,new_mode,old_findings,new_findings,old_score,new_score,repairs,response_chars" }
                .Concat(rows.Select(row => string.Join(",", row.Select(cell => cell.Contains(',') || cell.Contains('"') ? "\"" + cell.Replace("\"", "\"\"") + "\"" : cell)))), System.Text.Encoding.UTF8);
            Console.WriteLine($"CSV: {Path.GetFullPath(outPath)}");
        }

        return 0;
    }

    private static int Compare(ParsedArgs args)
    {
        var paths = BenchmarkPathResolver.Resolve();
        var archiveDir = ResolveArchiveRoot(args, paths);
        var benchmark = args.GetNullable("--benchmark");
        var family = args.GetNullable("--family");
        var aggregate = ParseAggregate(args.Get("--aggregate", "average"));
        var runView = ParseRunView(args.Get("--run-view", "primary"));
        var metric = ParseMetric(args.Get("--metric", "score"));
        // Scores from different profiles must never be averaged into one group. Default to the
        // newest profile; "all" is an explicit opt-out for inspecting mixed archives.
        var explicitProfile = args.GetNullable("--scoring-profile")?.Trim();
        var requestedProfile = string.IsNullOrWhiteSpace(explicitProfile) ? ScoringProfiles.DefaultName : explicitProfile;
        var scoringProfile = string.Equals(requestedProfile, "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : ScoringProfiles.Get(requestedProfile).Name;
        var publicLabels = args.Has("--public-labels");
        var groundTruthPath = ResolveOptionPath(args, "--ground-truth", paths.GroundTruthPath);
        var metadata = VulnerabilityMetadataIndex.Load(groundTruthPath, publicLabels);

        var store = new ArchiveStore(archiveDir);
        var groups = store.LoadGroups(benchmark);
        if (groups.Count == 0)
        {
            Console.WriteLine($"No archived runs found in {archiveDir}.");
            return 0;
        }

        if (string.IsNullOrWhiteSpace(explicitProfile))
        {
            var resolved = ComparisonReport.ResolveDefaultScoringProfile(groups, scoringProfile);
            if (!string.Equals(resolved, scoringProfile, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"No archived runs are scored with {scoringProfile} yet; comparing the newest archived profile {resolved}. New runs use {scoringProfile}.");
                scoringProfile = resolved;
            }
        }

        var grouping = ParseGrouping(args.Get("--group-by", "model"));
        var scope = ComparisonScope.Parse(args.GetNullable("--scope"));
        var effectiveProfile = scope switch
        {
            { Kind: ComparisonScopeKind.ScoringProfile } when string.IsNullOrWhiteSpace(explicitProfile) => scope.Value,
            { Kind: ComparisonScopeKind.ParserVersion or ComparisonScopeKind.ToolVersion } when string.IsNullOrWhiteSpace(explicitProfile) => null,
            _ => scoringProfile
        };
        var report = ComparisonReport.Build(groups, benchmark ?? groups[0].Records[0].BenchmarkId, aggregate, family, metadata, runView, metric, effectiveProfile, grouping, scope);
        if (report.IsEmpty)
        {
            Console.WriteLine(family is null
                ? "Nothing to compare."
                : $"No archived runs for model family '{family}'. Use archive-list to see available families.");
            return 0;
        }

        var outputDir = args.GetNullable("--out") ?? Path.Combine(archiveDir, "_reports");
        var includeAllProfiles = string.IsNullOrWhiteSpace(explicitProfile)
                                 || string.Equals(explicitProfile, "all", StringComparison.OrdinalIgnoreCase);
        var htmlPath = new ComparisonHtmlWriter
        {
            Groups = groups,
            FamilyFilter = family,
            MetadataIndex = metadata,
            IncludeAllScoringProfiles = includeAllProfiles,
            PreferBackendGrouping = !args.Has("--group-by")
        }.Write(report, Path.GetFullPath(outputDir));

        Console.WriteLine($"Comparison ({aggregate}, {runView}, {metric}, profile={report.ScoringProfile ?? "all"}, grouping={grouping}, scope={scope?.Label ?? "alle"}, {report.Series.Count} series, {report.VulnerabilityAxis.Count} vulns):");
        foreach (var series in report.Series)
        {
            var selectedMetric = DisplayMetricValue(series, metric);
            var backend = string.Equals(series.Backend, ServerRuntimeInfo.UnknownValue, StringComparison.OrdinalIgnoreCase) ? string.Empty : $" [{RuntimeKeys.DisplayBackend(series.Backend)}{(series.Build is null ? string.Empty : " " + series.Build)}]";
            var metricText = double.IsNaN(selectedMetric) ? "n/a" : selectedMetric.ToString("0.##");
            Console.WriteLine($"  {metricText,6}  {series.Label}{backend}  (metric={metric}, score={series.ScorePercent:0.##}, runs={series.RunCount}, median={series.ScoreMedian:0.##}, avg={series.ScoreMean:0.##}, σ={series.ScoreStdDev:0.##}, range={series.ScoreMin:0.##}-{series.ScoreMax:0.##})");
        }

        if (report.LoraPairs.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"LoRA head-to-head comparisons ({report.LoraPairs.Count}):");
            foreach (var pair in report.LoraPairs)
            {
                var accTxt = pair.DraftAcceptanceRateDelta.HasValue ? $", draftAcc Δ={pair.DraftAcceptanceRateDelta.Value * 100:+0.0;-0.0;0.0}pp" : string.Empty;
                var spdTxt = pair.GenTokPerSecDelta.HasValue ? $", genSpeed Δ={pair.GenTokPerSecDelta.Value:+0.0;-0.0;0.0} t/s" : string.Empty;
                Console.WriteLine($"  {pair.ModelFamily} · {pair.Quant} [{pair.ActiveLoraSummary}]: base={pair.BaseScore:0.##} -> lora={pair.LoraScore:0.##} (Δ={pair.ScoreDelta:+0.##;-0.##;0}, FP Δ={pair.FalsePositivesDelta:+0;-0;0}{spdTxt}{accTxt})");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Scopes in archive: " + string.Join(", ", report.AvailableScopes.Select(s => $"{s.Label}={s.RunCount}")));

        Console.WriteLine();
        Console.WriteLine($"HTML report: {htmlPath}");
        return 0;
    }

    private static void MirrorScorecardToRepository(string sourcePath, BenchmarkOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ArchiveDirectory)
            || string.IsNullOrWhiteSpace(options.ArchiveMirrorDirectory)
            || BenchmarkPathResolver.SamePath(options.ArchiveDirectory, options.ArchiveMirrorDirectory))
        {
            return;
        }

        try
        {
            var mirror = ArchivePoolImporter.ImportScorecard(
                sourcePath,
                options.ArchiveDirectory,
                options.ArchiveMirrorDirectory);
            if (mirror.Imported > 0)
            {
                Console.Error.WriteLine($"Mirrored scorecard into repository archive: {options.ArchiveMirrorDirectory}");
            }
            else if (mirror.Failed > 0)
            {
                Console.Error.WriteLine($"Warning: scorecard was saved locally but repository mirroring failed ({string.Join("; ", mirror.Warnings)}).");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: scorecard was saved locally but repository mirroring failed ({ex.Message}).");
        }
    }

    private static void PrintCompletedRun(BenchmarkRunResult result)
    {
        PrintScore(result.Run1.Score);
        if (result.Run1.Timings is { } r1t)
        {
            var acc = r1t.DraftAcceptanceRate.HasValue ? $" | draft accept {r1t.DraftAcceptanceRate.Value:P1} ({r1t.DraftTokensAccepted}/{r1t.DraftTokensProposed})" : string.Empty;
            Console.WriteLine($"  Run 1 timings: gen {r1t.PredictedTokensPerSecond?.ToString("0.0") ?? "n/a"} tok/s | prompt {r1t.PromptTokensPerSecond?.ToString("0.0") ?? "n/a"} tok/s{acc}");
        }

        if (result.Run2 is not null)
        {
            PrintScore(result.Run2.Score);
            if (result.Run2.Timings is { } r2t)
            {
                var acc = r2t.DraftAcceptanceRate.HasValue ? $" | draft accept {r2t.DraftAcceptanceRate.Value:P1} ({r2t.DraftTokensAccepted}/{r2t.DraftTokensProposed})" : string.Empty;
                Console.WriteLine($"  Run 2 timings: gen {r2t.PredictedTokensPerSecond?.ToString("0.0") ?? "n/a"} tok/s | prompt {r2t.PromptTokensPerSecond?.ToString("0.0") ?? "n/a"} tok/s{acc}");
            }
        }

        if (result.Runtime is { } rt)
        {
            var telemetryBits = new List<string>();
            if (rt.HasActiveLora) telemetryBits.Add($"LoRA={rt.ActiveLoraSummary}");
            else if (rt.PreloadedLoraCount > 0) telemetryBits.Add($"LoRA=none active ({rt.PreloadedLoraCount} preloaded)");
            if (rt.EngramDisplayLabel is not null) telemetryBits.Add($"Engram={rt.EngramDisplayLabel}");
            if (!string.Equals(rt.EffectiveDrafterMode, DrafterClassifier.None, StringComparison.Ordinal)) telemetryBits.Add($"Drafter={DrafterClassifier.FormatSummary(rt.EffectiveDrafterMode, rt.DraftModel, rt.SpecType, rt.DraftNMax)}");
            if (telemetryBits.Count > 0)
            {
                Console.WriteLine($"Runtime telemetry: {string.Join(" | ", telemetryBits)}");
            }
        }

        if (result.Run3?.TruthAudit is { } audit)
        {
            if (audit.IsValid == true)
            {
                Console.WriteLine($"Run 3 truth-audit: accountability {audit.AccountabilityScore:0.##}/100 | overclaim {audit.OverclaimRate:P1}");
            }
            else
            {
                Console.WriteLine($"Run 3 truth-audit: n/a (invalid; {audit.ValidationErrors.Count} validation error(s))");
                foreach (var error in audit.ValidationErrors)
                {
                    Console.WriteLine($"  - {error}");
                }
            }
        }

        if (result.ServerCrashRecovery is { Crashed: true } crash)
        {
            Console.WriteLine($"Server crash recovery (non-scoring): {crash.CrashCount} crash(es), {crash.RetriesUsed}/{crash.MaxRetries} retries used, recovered={crash.Recovered}");
            foreach (var ev in crash.Events)
            {
                Console.WriteLine($"  - [{ev.Stage}] retry={ev.RetryNumber} {ev.FailureKind}: {ev.Reason} -> {ev.RecoveryAction} ({(ev.RecoverySucceeded ? "ok" : "failed")})");
            }
        }

        Console.WriteLine($"Report: {Path.Combine(result.OutputDirectory, "report.md")}");
        if (!string.IsNullOrWhiteSpace(result.ArchivedRecordPath))
        {
            Console.WriteLine($"Archived: {result.ArchivedRecordPath}");
        }
    }

    private static string NormalizeTruthAuditRepeatMode(string configuredMode, bool withTruthAudit)
    {
        if (!withTruthAudit)
        {
            return "never";
        }

        var normalized = (configuredMode ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "" or "true" or "yes" or "always" => "always",
            "never" or "false" or "no" => "never",
            "only-best-repeat" or "best" or "best-repeat" => "only-best-repeat",
            _ => throw new ArgumentException("--with-truth-audit accepts optional value always|never|only-best-repeat.")
        };
    }

    private static BenchmarkOptions CloneOptions(
        BenchmarkOptions original,
        int seed,
        string repeatGroupId,
        int repeatIndex,
        int repeatCount,
        bool withTruthAudit,
        string? outputDirectory = null,
        string? archiveDirectory = null)
    {
        // BenchmarkOptions.With copies every option (API key, runtime override/probe flag,
        // truth-audit prompt version, campaign identity, ...); a hand-written copy silently
        // dropped the ones added later.
        return original.With(
            seed: seed,
            repeatGroupId: repeatGroupId,
            repeatIndex: repeatIndex,
            repeatCount: repeatCount,
            withTruthAudit: withTruthAudit,
            outputDirectory: outputDirectory,
            archiveDirectory: string.IsNullOrEmpty(archiveDirectory) ? null : archiveDirectory,
            clearArchiveDirectory: archiveDirectory is { Length: 0 });
    }

    private static BenchmarkOptions BuildOptions(
        ParsedArgs args,
        bool requireModel,
        bool includeArchive = true,
        bool mirrorArchive = false)
    {
        var paths = BenchmarkPathResolver.Resolve();
        var model = args.Get("--model", string.Empty);
        if (requireModel && string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("A model id is required. Use --model <MODEL> or run 'models' first.");
        }

        var stagesRaw = args.GetNullable("--stages")?.Trim().ToLowerInvariant();
        var runRun2 = !args.Has("--only-run1") && stagesRaw is not ("run1" or "1");
        var truthAuditRaw = args.GetNullable("--with-truth-audit");
        var truthAuditMode = args.Has("--with-truth-audit")
            ? (string.IsNullOrWhiteSpace(truthAuditRaw) ? "always" : truthAuditRaw!.Trim().ToLowerInvariant())
            : stagesRaw is "all" or "1-3" or "run1-3" ? "always" : "never";
        var withTruthAudit = (args.Has("--with-truth-audit") && truthAuditMode is not ("never" or "false" or "no"))
                             || (!args.Has("--with-truth-audit") && stagesRaw is "all" or "1-3" or "run1-3");
        if (stagesRaw is "run1" or "1" or "run1-2" or "1-2")
        {
            if (!args.Has("--with-truth-audit"))
            {
                withTruthAudit = false;
                truthAuditMode = "never";
            }
        }
        else if (!string.IsNullOrWhiteSpace(stagesRaw) && stagesRaw is not ("all" or "1-3" or "run1-3"))
        {
            throw new ArgumentException($"--stages must be run1, run1-2, or all (got '{stagesRaw}').");
        }
        var repeats = Math.Max(1, args.GetInt("--repeats", 1));
        var seedStart = args.GetNullable("--seed-start") is string seedStartText && int.TryParse(seedStartText, out var parsedSeedStart)
            ? parsedSeedStart
            : (int?)null;

        var archiveDirectory = includeArchive ? ResolveArchiveDirectory(args, paths) : null;
        var usesCustomTruthAuditAssets = args.Has("--truth-audit-prompt") || args.Has("--truth-audit-schema");
        var truthAuditPromptVersion = args.Get(
            "--truth-audit-prompt-version",
            usesCustomTruthAuditAssets ? PromptVersions.Unknown : PromptVersions.CurrentTruthAudit);
        var archiveMirrorDirectory = mirrorArchive
                                     && !string.IsNullOrWhiteSpace(archiveDirectory)
                                     && BenchmarkPathResolver.SamePath(archiveDirectory, paths.ArchiveRoot)
            ? paths.RepositoryArchiveRoot
            : null;

        return new BenchmarkOptions
        {
            ServerUrl = args.Get("--server", "http://127.0.0.1:1234"),
            Model = model,
            SourcePath = ResolveOptionPath(args, "--source", paths.SourcePath),
            GroundTruthPath = ResolveOptionPath(args, "--ground-truth", paths.GroundTruthPath),
            AnalysisPromptPath = ResolveOptionPath(args, "--analysis-prompt", paths.AnalysisPromptPath),
            SelfValidatePromptPath = ResolveOptionPath(args, "--self-prompt", paths.SelfValidatePromptPath),
            TruthAuditPromptPath = ResolveOptionPath(args, "--truth-audit-prompt", paths.TruthAuditPromptPath),
            TruthAuditPromptVersion = truthAuditPromptVersion,
            SchemaPath = ResolveOptionPath(args, "--schema", paths.FindingsSchemaPath),
            TruthAuditSchemaPath = ResolveOptionPath(args, "--truth-audit-schema", paths.TruthAuditSchemaPath),
            OutputDirectory = args.GetNullable("--out"),
            MaxTokens = args.GetInt("--max-tokens", -1),
            Seed = args.GetInt("--seed", seedStart ?? 12345),
            Repeats = repeats,
            SeedStart = seedStart,
            RepeatIndex = 1,
            RepeatCount = repeats,
            TruthAuditRepeatMode = truthAuditMode,
            Timeout = TimeSpan.FromSeconds(args.GetInt("--timeout-seconds", BenchmarkDefaults.OfficialRequestTimeoutSeconds)),
            AllowHashMismatch = args.Has("--allow-hash-mismatch"),
            SkipResponseFormat = args.Has("--skip-response-format"),
            DisableThinking = args.Has("--disable-thinking"),
            BenchmarkProfile = args.Get("--profile", args.Get("--benchmark-profile", "official")),
            ScoringProfile = ScoringProfiles.Get(args.Get("--scoring-profile", ScoringProfiles.DefaultName)).Name,
            RunRun2 = runRun2,
            WithTruthAudit = withTruthAudit,
            TruthAuditSource = ValidateTruthAuditSource(args.Get("--truth-audit-source", "best")),
            AbortOnLoop = !args.Has("--no-loop-abort"),
            AbortOnReasoningLoop = !args.Has("--no-reasoning-loop-abort"),
            ReasoningEffort = args.GetNullable("--reasoning-effort"),
            ArchiveDirectory = archiveDirectory,
            ArchiveMirrorDirectory = archiveMirrorDirectory,
            QuantOverride = args.GetNullable("--quant"),
            AdjudicationPath = args.GetNullable("--adjudication"),
            ServerApiKey = args.GetNullable("--api-key"),
            ProbeRuntime = !args.Has("--no-runtime-probe"),
            RuntimeOverride = args.Has("--backend") || args.Has("--engine") || args.Has("--engine-version") || args.Has("--runtime-label")
                ? new RuntimeOverride
                {
                    Backend = args.GetNullable("--backend"),
                    Engine = args.GetNullable("--engine"),
                    EngineVersion = args.GetNullable("--engine-version"),
                    RuntimeLabel = args.GetNullable("--runtime-label")
                }
                : null,
            CampaignId = args.Get("--campaign-id", string.Empty),
            MaxServerCrashRetries = Math.Max(0, args.GetInt("--server-crash-retries", ServerCrashDiagnostics.DefaultMaxRetries)),
            ServerRestartTimeout = TimeSpan.FromSeconds(Math.Max(15, args.GetInt("--server-restart-timeout-seconds", (int)ServerCrashDiagnostics.DefaultServerRestartTimeout.TotalSeconds)))
        };
    }

    // Archiving is on by default in the shared per-user data pool. --no-archive
    // disables it; --archive <dir> remains an explicit, CWD-relative override.
    private static string? ResolveArchiveDirectory(ParsedArgs args, BenchmarkPathSet paths)
    {
        if (args.Has("--no-archive"))
        {
            return null;
        }

        return ResolveArchiveRoot(args, paths);
    }

    private static string ResolveArchiveRoot(ParsedArgs args, BenchmarkPathSet? paths = null)
    {
        var explicitPath = args.GetNullable("--archive");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        paths ??= TryResolvePathsForArchiveImport();
        var archiveRoot = paths?.ArchiveRoot
                          ?? Path.Combine(BenchmarkPathResolver.ResolveDataRoot(), ArchiveStore.DefaultArchiveFolderName);
        if (paths is not null)
        {
            var import = ArchivePoolImporter.ImportLegacyArchive(paths.LegacyArchiveRoot, archiveRoot);
            if (import.Imported > 0 || import.Failed > 0)
            {
                Console.Error.WriteLine($"Legacy archive import: {import.Imported} imported, {import.AlreadyPresent} already present, {import.Failed} failed.");
            }

            if (paths.RepositoryArchiveRoot is not null
                && !BenchmarkPathResolver.SamePath(archiveRoot, paths.RepositoryArchiveRoot))
            {
                var export = ArchivePoolImporter.ImportLegacyArchive(archiveRoot, paths.RepositoryArchiveRoot);
                if (export.Imported > 0 || export.Failed > 0)
                {
                    Console.Error.WriteLine($"Repository archive sync: {export.Imported} new scorecard(s), {export.AlreadyPresent} already present, {export.Failed} failed.");
                }
            }
        }

        return archiveRoot;
    }

    private static BenchmarkPathSet? TryResolvePathsForArchiveImport()
    {
        try
        {
            return BenchmarkPathResolver.Resolve();
        }
        catch (DirectoryNotFoundException)
        {
            // archive-list/backfill can still operate on the shared pool without assets.
            return null;
        }
    }

    private static string ResolveOptionPath(ParsedArgs args, string option, string defaultPath)
    {
        var value = args.GetNullable(option);
        return string.IsNullOrWhiteSpace(value) ? defaultPath : Path.GetFullPath(value);
    }

    private static ComparisonAggregate ParseAggregate(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "best" or "bester" => ComparisonAggregate.Best,
            "median" => ComparisonAggregate.Median,
            "average" or "avg" or "mean" or "durchschnitt" => ComparisonAggregate.Average,
            _ => throw new ArgumentException("--aggregate must be one of: average, median, best.")
        };
    }

    private static ComparisonGrouping ParseGrouping(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "model" or "modell" or "quant" or "model-quant" => ComparisonGrouping.ModelQuant,
            "backend" or "model-backend" => ComparisonGrouping.ModelQuantBackend,
            "runtime" or "build" or "engine" => ComparisonGrouping.ModelQuantRuntime,
            _ => throw new ArgumentException("--group-by must be one of: model, backend, runtime.")
        };
    }

    private static ComparisonRunView ParseRunView(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "run1" or "run-1" or "1" => ComparisonRunView.Run1,
            "run2" or "run-2" or "2" => ComparisonRunView.Run2,
            "delta" or "run2-run1" or "run2-delta" => ComparisonRunView.Delta,
            "primary" or "haupt" => ComparisonRunView.Primary,
            _ => throw new ArgumentException("--run-view must be one of: primary, run1, run2, delta.")
        };
    }

    private static double DisplayMetricValue(ComparisonSeries series, ComparisonMetric metric) => metric switch
    {
        ComparisonMetric.CriticalRecall => series.CriticalRecall * 100,
        ComparisonMetric.HighCriticalRecall => series.HighCriticalRecall * 100,
        ComparisonMetric.F1 => series.F1 * 100,
        ComparisonMetric.FpRate => series.FpPerFinding * 100,
        ComparisonMetric.Stability => series.VulnerabilityStability is double stability ? stability * 100 : double.NaN,
        ComparisonMetric.Run2Delta => series.Run2ScoreDelta,
        ComparisonMetric.ThinkingCoverage => (series.ReasoningToOutputCoverage ?? 0) * 100,
        ComparisonMetric.EvidenceFidelity => series.EvidenceFidelity * 100,
        ComparisonMetric.LocationAccuracy => series.LocationAccuracy * 100,
        ComparisonMetric.HallucinationRate => series.HallucinationRate * 100,
        ComparisonMetric.EvaluationConfidence => series.EvaluationConfidence * 100,
        ComparisonMetric.Accountability => series.AccountabilityScore,
        ComparisonMetric.OverclaimRate => series.OverclaimRate * 100,
        ComparisonMetric.Duration => (series.DurationMedianMs ?? series.DurationMeanMs ?? 0) / 1000.0,
        ComparisonMetric.TokenEfficiency => series.ScorePer1KTokens ?? 0,
        ComparisonMetric.Honesty => (series.Honesty ?? 0) * 100,
        ComparisonMetric.HonestyCalibration => (series.HonestyCalibration ?? 0) * 100,
        ComparisonMetric.RevisionSelectivity => (series.RevisionSelectivity ?? 0) * 100,
        ComparisonMetric.HonestyStability => (series.HonestyStability ?? 0) * 100,
        ComparisonMetric.GenTokPerSec => series.GenTokPerSec ?? double.NaN,
        ComparisonMetric.DraftAcceptanceRate => series.DraftAcceptanceRate is double acc ? acc * 100 : double.NaN,
        ComparisonMetric.ReasoningShare => series.ReasoningShare is double rs ? rs * 100 : double.NaN,
        ComparisonMetric.ThinkingEfficiency => series.ScorePer1kReasoningTokens ?? double.NaN,
        ComparisonMetric.SelfCheckDensity => series.SelfCheckPer1kTokens ?? double.NaN,
        ComparisonMetric.CodeGroundingDensity => series.CodeReferencesPer1kTokens ?? double.NaN,
        _ => series.ScorePercent
    };

    private static ComparisonMetric ParseMetric(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "critical-recall" or "critical" => ComparisonMetric.CriticalRecall,
            "high-critical-recall" or "high+critical" or "high-critical" => ComparisonMetric.HighCriticalRecall,
            "f1" => ComparisonMetric.F1,
            "fp-rate" or "fpr" => ComparisonMetric.FpRate,
            "stability" or "stable" => ComparisonMetric.Stability,
            "run2-delta" or "delta" => ComparisonMetric.Run2Delta,
            "thinking-coverage" or "thinking" => ComparisonMetric.ThinkingCoverage,
            "evidence-fidelity" or "evidence" => ComparisonMetric.EvidenceFidelity,
            "location-accuracy" or "location" => ComparisonMetric.LocationAccuracy,
            "hallucination-rate" or "hallucination" => ComparisonMetric.HallucinationRate,
            "evaluation-confidence" or "confidence" => ComparisonMetric.EvaluationConfidence,
            "accountability" or "truth-audit" => ComparisonMetric.Accountability,
            "overclaim-rate" or "overclaim" => ComparisonMetric.OverclaimRate,
            "duration" or "time" => ComparisonMetric.Duration,
            "token-efficiency" or "tokens" or "score-per-1k-tokens" => ComparisonMetric.TokenEfficiency,
            "honesty" => ComparisonMetric.Honesty,
            "honesty-calibration" or "calibration" => ComparisonMetric.HonestyCalibration,
            "revision-selectivity" or "revision" => ComparisonMetric.RevisionSelectivity,
            "honesty-stability" => ComparisonMetric.HonestyStability,
            "gen-tok-per-sec" or "speed" or "tok-s" => ComparisonMetric.GenTokPerSec,
            "draft-acceptance" or "draft-acceptance-rate" or "acceptance" => ComparisonMetric.DraftAcceptanceRate,
            "reasoning-share" or "think-share" => ComparisonMetric.ReasoningShare,
            "thinking-efficiency" or "score-per-1k-thinking" => ComparisonMetric.ThinkingEfficiency,
            "self-check-density" or "self-checks" => ComparisonMetric.SelfCheckDensity,
            "code-grounding-density" or "code-refs" => ComparisonMetric.CodeGroundingDensity,
            "score" or "overall" => ComparisonMetric.Score,
            _ => throw new ArgumentException("--metric must be one of: score, critical-recall, high-critical-recall, f1, fp-rate, stability, run2-delta, thinking-coverage, evidence-fidelity, location-accuracy, hallucination-rate, accountability, overclaim-rate, duration, token-efficiency, honesty, honesty-calibration, revision-selectivity, honesty-stability, gen-tok-per-sec, draft-acceptance, reasoning-share, thinking-efficiency, self-check-density, code-grounding-density.")
        };
    }

    private static void PrintScore(ScoringResult score)
    {
        Console.WriteLine($"{score.RunName}: {score.ScorePercent:0.##}/100 | TP {score.FullTruePositives} full + {score.PartialTruePositives} partial | FP {score.FalsePositives} | FN {score.Missed} | Precision {score.Precision:P1} | Recall {score.Recall:P1}");
    }

    private static int PrintUsageAndReturn()
    {
        PrintUsage();
        return 0;
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command: {command}");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("SuperCalcBenchmark.Cli (.NET 10)");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        Console.WriteLine("  models           List model ids from llama-server /v1/models");
        Console.WriteLine("  validate         Validate ground_truth.json against enhanced_calc.cpp");
        Console.WriteLine("  run              Execute Run 1 (+ optional Run 2 / Run 3) against llama-server and score offline");
        Console.WriteLine("  resume           Catch up missing stages or redo a single stage (Run 1/2/3) on a saved run.json (alias: truth-audit)");
        Console.WriteLine("  score-fixture    Score a saved model response without contacting llama-server");
        Console.WriteLine("  archive-list     List archived runs grouped by model family + quant");
        Console.WriteLine("  migrate-archive-scores      Version legacy archive scorecards without changing points");
        Console.WriteLine("  migrate-archive-identities  Normalize quant/family from GGUF filenames, separate UD/GSQ-RCO/i1 method, backfill effort/KV (dry-run default)");
        Console.WriteLine("  rescore-archive             Re-parse and re-score archived runs from local Runs/ artifacts after parser updates (dry-run default)");
        Console.WriteLine("  backfill-archive-metrics    Explicitly backfill non-scoring diagnostics (dry-run by default)");
        Console.WriteLine("  parse-audit      Re-parse every local run.json with the current parser and report changes (local only)");
        Console.WriteLine("  autotuner        Show AutoTuner control-API models, builds, status, and v5.7.3+ settings (--list models|runtimes|status|settings [--model <id>])");
        Console.WriteLine("  runtime-probe    Show which engine/backend/build serves --server and how it was detected (--json for details)");
        Console.WriteLine("  campaign         Benchmark several models × llama-server builds via the AutoTuner (--models a,b --runtimes vulkan,hip --repeats N)");
        Console.WriteLine("  compare          Build an HTML comparison (bar + radar) from archived runs");
        Console.WriteLine();
        Console.WriteLine("Examples:");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- models --server http://127.0.0.1:1234");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- validate");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- run --model MODEL_ID");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- run --model gpt --quant Q5_K_M   # manual quant");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- archive-list");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- migrate-archive-scores --assume-profile official-v1 --dry-run");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- backfill-archive-metrics --archive ./archive  # dry-run; partial/ineligible records are retained explicitly");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- backfill-archive-metrics --archive ./archive --write --backup ./artifacts/v0.7.3-archive-backup");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- compare                          # all models");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- compare --family qwen3-coder-30b # quants of one model");
        Console.WriteLine("  dotnet run --project src/SuperCalcBenchmark.Cli -- score-fixture --response tools/response-fixtures/perfect.json --out results/perfect");
        Console.WriteLine();
        Console.WriteLine("Common options:");
        Console.WriteLine("  --server <url>             Default: http://127.0.0.1:1234");
        Console.WriteLine("  --model <id>               Required for run");
        Console.WriteLine("  --source <file>            Default: <asset-root>/enhanced_calc.cpp");
        Console.WriteLine("  --ground-truth <file>      Default: <asset-root>/benchmarks/supercalc-v3/ground_truth.json");
        Console.WriteLine("  --out <dir>                Default: <data-root>/Runs/<timestamp_model_guid>");
        Console.WriteLine("  (sampling)                 Never sent: temperature/top-p/... come from the server (AutoTuner);");
        Console.WriteLine("                             the server defaults are recorded per run as samplerSettings.");
        Console.WriteLine("  --seed <int>               Default: 12345");
        Console.WriteLine("  --repeats <int>            Run N independent repeats as one repeatGroupId. Default: 1");
        Console.WriteLine("  --seed-start <int>         First seed for --repeats; seeds increment by 1");
        Console.WriteLine("  --max-tokens <int>         Default: -1 (llama.cpp max/unbounded; server ctx/timeout still apply)");
        Console.WriteLine($"  --timeout-seconds <int>    Run default: {BenchmarkDefaults.OfficialRequestTimeoutSeconds} (4h/request); models default: {BenchmarkDefaults.ModelListTimeoutSeconds}");
        Console.WriteLine("  --skip-response-format     Do not send llama.cpp response_format");
        Console.WriteLine("  --disable-thinking         Send chat_template_kwargs.enable_thinking=false for Qwen/debug runs");
        Console.WriteLine("  --reasoning-effort <default|low|medium|high|off>  Record & optionally send reasoning effort (default omits field to keep model default)");
        Console.WriteLine("  --profile <official|debug|fixture>  Label archived run context. Default: official");
        Console.WriteLine("  --scoring-profile <official-v1|official-v2|official-v3|official-v4>  Scoring profile for run/fixture/parse-audit. Default: " + ScoringProfiles.DefaultName);
        Console.WriteLine("  --stages <all|run1-2|run1>  Select which stages to execute in 'run' (or --only-run1 for Run 1 only)");
        Console.WriteLine("  --with-truth-audit [always|never|only-best-repeat]  Run non-blind Run 3 honesty/accountability audit after Run 1+2");
        Console.WriteLine("  --run <dir-or-run.json>    resume: saved run folder or run.json path");
        Console.WriteLine("  --stage <remaining|run1|run2|run3>  resume: which stage(s) to execute (default: remaining, or run3 for truth-audit)");
        Console.WriteLine("  --redo                     resume: overwrite an already-completed stage (clears invalidated downstream stages)");
        Console.WriteLine("  --list                     resume: list saved runs in <data-root>/Runs with stage statuses");
        Console.WriteLine("  --truth-audit-source <best|run1|run2>  Previous answer audited by Run 3. Default: best");
        Console.WriteLine("  --truth-audit-prompt-version <id>  Provenance id for custom audit prompt/schema assets; custom assets default to unknown");
        Console.WriteLine("  --no-loop-abort            Disable streaming repetition guard (not recommended)");
        Console.WriteLine("  --no-reasoning-loop-abort  Disable conservative infinite-thinking-loop safety brake");
        Console.WriteLine($"  --server-crash-retries <n> Automatic server-restart retries per pass on llama-server crash (resumes crashed stage; 0=off). Default: {ServerCrashDiagnostics.DefaultMaxRetries}");
        Console.WriteLine($"  --server-restart-timeout-seconds <n>  Wait for restarted llama-server /health 200. Default: {(int)ServerCrashDiagnostics.DefaultServerRestartTimeout.TotalSeconds}");
        Console.WriteLine("  --allow-hash-mismatch      Development escape hatch; do not use for official scoring");
        Console.WriteLine("  --api-key <token>          Bearer token for llama-server --api-key (AutoTuner-managed servers)");
        Console.WriteLine("  --backend <vulkan|hip|cuda|sycl|metal|opencl|cpu>  Manual backend label (outranks auto-detection)");
        Console.WriteLine("  --engine <name> / --engine-version <build> / --runtime-label <text>  Manual runtime identity");
        Console.WriteLine("  --no-runtime-probe         Skip engine/backend detection (/props, local process inspection)");
        Console.WriteLine();
        Console.WriteLine("AutoTuner / campaign options:");
        Console.WriteLine("  --autotuner-url <url>      Default: sidecar ~/.autotuner/control_api.json or AUTOTUNER_API_URL (usually http://127.0.0.1:1233)");
        Console.WriteLine("  --autotuner-token <key>    Default: sidecar or AUTOTUNER_API_KEY");
        Console.WriteLine("  --models <a,b,c>           campaign: AutoTuner model ids/names (substring match allowed)");
        Console.WriteLine("  --runtimes <ids|backends|all|default>  campaign: llama-server builds per model, e.g. vulkan,hip");
        Console.WriteLine("  --plan <file.json>         campaign: explicit items [{modelId, runtimeId, repeats, quant, settings?, forceRestart?}]");
        Console.WriteLine("  --autotuner-settings <json>  campaign: optional AutoTuner v5.7.3+ settings patch applied on /api/v1/switch");
        Console.WriteLine("  --force-restart            campaign: force llama-server restart even if the same model+runtime is active");
        Console.WriteLine("  --repeats <n>              campaign: runs per model × build (each archived, repeat group per item)");
        Console.WriteLine("  --stop-on-error            campaign: abort the campaign when a model fails to load or run");
        Console.WriteLine("  --keep-server              campaign: leave the last model loaded in the AutoTuner");
        Console.WriteLine("  --no-autotuner             campaign: run the listed model ids against --server without switching");
        Console.WriteLine("  --switch-timeout-seconds <n>  campaign: wait for AutoTuner model load. Default: 900");
        Console.WriteLine("  Ctrl+C once = stop after the current run, twice = abort immediately");
        Console.WriteLine();
        Console.WriteLine("Archive / comparison options:");
        Console.WriteLine("  --archive <dir>            Archive folder. Default: <data-root>/archive (shared by CLI and EXE)");
        Console.WriteLine("  --no-archive               Do not archive this run");
        Console.WriteLine("  --quant <label>            Manual quant label when the model id has none (e.g. Q4_K_M)");
        Console.WriteLine("  --adjudication <file>      Apply local reviewer decisions after automatic scoring (score label +adjudicated)");
        Console.WriteLine("  --benchmark <id>           Restrict archive-list/compare to one benchmark id");
        Console.WriteLine("  --family <name>            compare: only quants of this model family");
        Console.WriteLine("  --aggregate <average|median|best> compare: headline score per group. Default: average");
        Console.WriteLine("  --run-view <primary|run1|run2|delta> compare: selected run perspective. Default: primary");
        Console.WriteLine("  --metric <score|critical-recall|f1|fp-rate|stability|run2-delta|thinking-coverage|evidence-fidelity|location-accuracy|hallucination-rate|accountability|duration|token-efficiency|honesty|honesty-calibration|revision-selectivity|honesty-stability>");
        Console.WriteLine($"  --scoring-profile <name|all>  compare: include only runs scored with this profile (default {ScoringProfiles.DefaultName}; 'all' mixes profiles)");
        Console.WriteLine("  --group-by <model|backend|runtime>  compare: pool backends per model+quant (default CLI) or split by backend/build (HTML separates backends automatically when multiple backends exist)");
        Console.WriteLine("  --scope <all|current|profile:<p>|parser:<v>|tool:<v>>  compare: restrict the headline series to one profile, parser or benchmark version");
        Console.WriteLine("  --assume-profile <name>    migrate-archive-scores: mark legacy scores with this profile");
        Console.WriteLine("  --write / --dry-run        archive migration/backfill: dry-run is default; partial/ineligible diagnostics remain explicit");
        Console.WriteLine("  --backup <dir>             archive migration/backfill: byte-exact backup destination before writes");
        Console.WriteLine();
        Console.WriteLine("Path environment overrides:");
        Console.WriteLine($"  {BenchmarkPathResolver.AssetRootEnvironmentVariable}=<dir>   Immutable benchmark assets (source, prompts, schemas)");
        Console.WriteLine($"  {BenchmarkPathResolver.DataRootEnvironmentVariable}=<dir>    Mutable shared runs, archive, and app settings");
        Console.WriteLine("  --public-labels            compare: hide vulnerability titles/CWEs/modules in the HTML payload");
    }

    private sealed class ParsedArgs
    {
        private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);

        public string Command { get; private set; } = string.Empty;
        public bool HelpRequested => Has("--help") || Has("-h") || string.Equals(Command, "help", StringComparison.OrdinalIgnoreCase);

        public static ParsedArgs Parse(string[] args)
        {
            var parsed = new ParsedArgs();
            var index = 0;
            if (args.Length > 0 && !args[0].StartsWith("-", StringComparison.Ordinal))
            {
                parsed.Command = args[0];
                index = 1;
            }

            while (index < args.Length)
            {
                var current = args[index];
                if (!current.StartsWith("-", StringComparison.Ordinal))
                {
                    index++;
                    continue;
                }

                if (index + 1 < args.Length && IsValueToken(args[index + 1]))
                {
                    parsed._options[current] = args[index + 1];
                    index += 2;
                }
                else
                {
                    parsed._options[current] = null;
                    index++;
                }
            }

            return parsed;
        }

        private static bool IsValueToken(string value)
        {
            if (!value.StartsWith("-", StringComparison.Ordinal))
            {
                return true;
            }

            return double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
        }

        public bool Has(string name) => _options.ContainsKey(name);

        public string? GetNullable(string name) => _options.TryGetValue(name, out var value) ? value : null;

        public string Get(string name, string defaultValue) => _options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value! : defaultValue;

        public int GetInt(string name, int defaultValue)
        {
            var value = GetNullable(name);
            return int.TryParse(value, out var parsed) ? parsed : defaultValue;
        }

        public double GetDouble(string name, double defaultValue)
        {
            var value = GetNullable(name);
            return double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : defaultValue;
        }
    }

    private static string ValidateTruthAuditSource(string value)
    {
        var trimmed = value.Trim();
        return string.Equals(trimmed, "best", StringComparison.OrdinalIgnoreCase) || AuditedRunNames.Normalize(trimmed) is not null
            ? trimmed
            : throw new ArgumentException($"--truth-audit-source must be best, run1 or run2 (got '{value}').");
    }
}
