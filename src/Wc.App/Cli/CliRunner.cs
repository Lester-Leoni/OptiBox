using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Wc.Core;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App.Cli;

/// <summary>W5: headless CLI for presets, scheduled maintenance and diagnostics. Runs before
/// WinForms/single-instance; calls only existing OptiBox services (no arbitrary commands, no
/// shell). Destructive verbs require --yes; --what-if never changes anything. Exit codes:
/// 0 ok, 1 runtime error, 2 bad arguments / confirmation required, 3 disabled by feature flag.</summary>
internal static class CliRunner
{
    private const int ExitOk = 0, ExitError = 1, ExitUsage = 2, ExitDisabled = 3;

    private static readonly HashSet<string> EmptyOptionKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Single source of truth for allowed option keys per CLI verb — used by both
    /// ValidateVerbOptions and CliContract (guarded by a synchronization unit test).</summary>
    internal static readonly IReadOnlyDictionary<string, HashSet<string>> VerbOptionKeys =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["status"] = new(StringComparer.OrdinalIgnoreCase),
            ["scan"] = new(StringComparer.OrdinalIgnoreCase) { "preset", "rules" },
            ["clean"] = new(StringComparer.OrdinalIgnoreCase) { "preset", "rules", "what-if", "yes", "elevate", "permanent", "request-token", "confirm-token" },
            ["maintenance"] = new(StringComparer.OrdinalIgnoreCase) { "preset", "rules", "what-if", "yes", "elevate", "permanent", "request-token", "confirm-token" },
            ["updates"] = new(StringComparer.OrdinalIgnoreCase),
            ["drivers"] = new(StringComparer.OrdinalIgnoreCase) { "out", "yes" },
            ["config"] = new(StringComparer.OrdinalIgnoreCase) { "out", "in", "yes" },
            ["journal"] = new(StringComparer.OrdinalIgnoreCase) { "in", "expect-sha256", "limit" },
            ["contract"] = new(StringComparer.OrdinalIgnoreCase),
            ["repair"] = new(StringComparer.OrdinalIgnoreCase),
        };

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool IsInvocation(string[] args) =>
        args.Length > 0 && string.Equals(args[0], "--cli", StringComparison.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch { /* no console attached */ }

        var settings = SettingsStore.Load();
        if (!settings.FeatureFlags.EnableCli)
        {
            Write(new { ok = false, error = Loc.Tr("CLI отключён в настройках (EnableCli).") });
            return ExitDisabled;
        }
        if (args.Length < 2)
        {
            WriteHelp();
            return ExitUsage;
        }

        var verb = args[1].ToLowerInvariant();
        var rest = args.Skip(2).ToArray();
        var opts = ParseOptions(rest);
        if (opts.Error is null) opts.Error = ValidateVerbOptions(verb, opts);
        if (opts.Error is not null)
        {
            Write(new { ok = false, status = "usage_error", error = opts.Error });
            return ExitUsage;
        }

        try
        {
            return verb switch
            {
                "status" => CmdStatus(settings),
                "scan" => CmdScan(settings, opts),
                "clean" => CmdClean(settings, opts, "clean"),
                "maintenance" when opts.Positionals.FirstOrDefault() == "run" => CmdClean(settings, opts, "maintenance"),
                "maintenance" => Usage(Loc.Tr("Использование: --cli maintenance run --preset safe|standard|advanced [--yes] [--what-if]")),
                "updates" when opts.Positionals.FirstOrDefault() == "check" => CmdUpdatesCheck(),
                "updates" => Usage(Loc.Tr("Использование: --cli updates check")),
                "drivers" when opts.Positionals.FirstOrDefault() == "inventory" => CmdDriversInventory(),
                "drivers" when opts.Positionals.FirstOrDefault() == "export" => CmdDriversExport(opts),
                "drivers" => Usage(Loc.Tr("Использование: --cli drivers inventory | drivers export --out <dir> --yes")),
                "config" => CmdConfig(settings, opts),
                "journal" when opts.Positionals.FirstOrDefault() == "list" => CmdJournalList(opts),
                "journal" => CmdJournalVerify(opts),
                "contract" => CmdContract(),
                "repair" when opts.Positionals.FirstOrDefault() == "status" => CmdRepairStatus(),
                "help" or "--help" or "-h" => Help(),
                _ => Usage(Loc.Tr($"Неизвестная команда: {verb}")),
            };
        }
        catch (Exception ex)
        {
            Write(new { ok = false, error = ex.Message });
            return ExitError;
        }
    }

    private static int Help()
    {
        WriteHelp();
        return ExitOk;
    }

    private static int Usage(string error)
    {
        Write(new { ok = false, error });
        return ExitUsage;
    }

    private static void WriteHelp() => Console.WriteLine(
        "OptiBox CLI:\n" +
        "  --cli status\n" +
        "  --cli scan [--preset safe|standard|advanced] [--rules id1,id2]\n" +
        "  --cli clean --preset safe|standard|advanced [--rules id1,id2] [--yes] [--what-if] [--elevate] [--permanent]\n" +
        "  --cli maintenance run --preset safe|standard|advanced --yes\n" +
        "  --cli updates check\n" +
        "  --cli drivers inventory\n" +
        "  --cli config export --out <file.json>\n" +
        "  --cli config import <file.json> [--yes]\n" +
        "  --cli journal verify --in <file.proof.json> [--expect-sha256 <64hex>]\n" +
        "  --cli journal list [--limit N]\n" +
        "  --cli contract\n" +
        "  --cli repair status\n" +
        "  --cli drivers export --out <dir> [--yes]\n" +
        "  --cli clean --preset <p> [--rules id1,id2] --request-token   (prints requestHash without --yes)\n" +
        "  --cli clean --preset <p> [--rules id1,id2] --yes --confirm-token <base64>\n" +
        "Statuses: ok, failed, partial, needs_confirmation, token_required, token_invalid, usage_error.\n" +
        "Exit codes: 0 ok, 1 error, 2 usage/confirmation required, 3 disabled.");

    private static int CmdStatus(AppSettings settings)
    {
        var s = new SystemLoadSampler().Sample();
        var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
        Write(new
        {
            ok = true,
            app = AppInfo.Title,
            osBuild = OsBuild.Current(),
            ram = new { totalBytes = s.TotalRamBytes, usedBytes = s.UsedRamBytes, availableBytes = s.AvailableRamBytes, usedPercent = Math.Round(s.RamUsedPercent, 1) },
            systemDrive = new { freeBytes = drive.IsReady ? drive.AvailableFreeSpace : 0, totalBytes = drive.IsReady ? drive.TotalSize : 0 },
            advancedMode = settings.AdvancedMode,
            widgetEnabled = settings.Widget.Enabled,
            featureFlags = settings.FeatureFlags,
        });
        return ExitOk;
    }

    private static int CmdScan(AppSettings settings, Options opts)
    {
        var preset = opts.Get("preset") ?? "safe";
        var all = CleanRuleStore.LoadEmbedded().Entries;
        var (rules, ruleError, _) = ResolveRules(all, preset, opts.Get("rules"), nonElevatedClean: false);
        if (ruleError is not null) return Usage(ruleError);
        if (rules.Length == 0) return Usage(Loc.Tr("Ни одно правило не выбрано."));
        var engine = new CleanEngine();
        var scan = engine.Analyze(rules, settings.Exclusions);
        Write(new
        {
            ok = true,
            preset,
            totalBytes = scan.TotalBytes,
            itemCount = scan.Items.Count,
            truncated = scan.Truncated,
            rules = scan.Items.GroupBy(i => (i.RuleId, i.RuleTitle))
                .Select(g => new { id = g.Key.RuleId, title = g.Key.RuleTitle, files = g.Count(), bytes = g.Sum(i => i.Bytes) })
                .OrderByDescending(x => x.bytes).ToArray(),
            skippedRules = scan.SkippedRules.Select(r => new { r.RuleId, r.Title, r.Reason }).ToArray(),
        });
        return ExitOk;
    }

    internal static object CleanPreview(CleanScan scan, CleanRule[] rules, string verb, string preset,
        bool whatIf, int excludedAdminRules) => new
        {
            ok = true,
            verb,
            preset,
            whatIf,
            truncated = scan.Truncated,
            totalBytes = scan.TotalBytes,
            itemCount = scan.Items.Count,
            rules = scan.Items.GroupBy(i => (i.RuleId, i.RuleTitle))
                .Select(g => new { id = g.Key.RuleId, title = g.Key.RuleTitle, files = g.Count(), bytes = g.Sum(i => i.Bytes) })
                .OrderByDescending(x => x.bytes).ToArray(),
            selectedRuleIds = rules.Select(r => r.Id).ToArray(),
            excludedAdminRules,
        };

    internal static object ElevatedPreview(BrokerJobs.CleanAnalyzeResultDto plan, string verb, string preset) => new
            {
                ok = true,
                verb,
                preset,
                whatIf = true,
                elevated = true,
                truncated = plan.Truncated,
                totalBytes = plan.TotalBytes,
                itemCount = plan.ItemCount,
                rules = (plan.RuleTotals ?? []).Select(r => new { id = r.RuleId, title = r.Title, files = r.Files, bytes = r.Bytes }).ToArray(),
                skippedRules = plan.SkippedRules ?? [],
            };

    private static int CmdClean(AppSettings settings, Options opts, string verb)
    {
        var preset = opts.Get("preset") ?? "safe";
        if (!CliPresets.IsValid(preset)) return Usage(Loc.Tr($"Неизвестный пресет: {preset}"));
        var whatIf = opts.Has("what-if");
        var yes = opts.Has("yes");
        var elevate = opts.Has("elevate");
        var permanent = opts.Has("permanent");
        if (permanent && !elevate)
            return Usage(Loc.Tr("Постоянное удаление (--permanent) выполняется только через агента с точкой восстановления: добавьте --elevate."));
        var requestHash = CliConfirmationService.ComputeCleanRequestHash(preset, opts.Get("rules"), elevate, permanent, whatIf, opts.Positionals, verb);
        if (opts.Has("request-token"))
        {
            Write(new
            {
                ok = false,
                status = "token_required",
                requestHash,
                instruction = Loc.Tr("В открытом окне OptiBox → «Центр Windows → Автоматизация и уведомления» выберите те же параметры, сверьте хеш и выдайте одноразовый токен на 5 минут. Затем повторите ту же команду с --yes --confirm-token <токен>."),
            });
            return ExitUsage;
        }
        if (opts.Has("confirm-token"))
        {
            bool tokenOk;
            string tokenReason;
            try { tokenOk = new CliConfirmationService().TryConsume(opts.Get("confirm-token"), requestHash, DateTime.UtcNow, out tokenReason); }
            catch (Exception ex) { tokenOk = false; tokenReason = "token-store-fail-closed:" + ex.GetType().Name; }
            if (!tokenOk)
            {
                Write(new { ok = false, status = "token_invalid", error = Loc.Tr("Одноразовый токен отклонён: ") + tokenReason });
                return ExitError;
            }
            yes = true;
        }
        if (elevate) return CmdCleanElevated(settings, preset, opts.Get("rules"), whatIf, yes, permanent, verb);
        var (rules, ruleError, excludedAdminRules) = ResolveRules(CleanRuleStore.LoadEmbedded().Entries,
            preset, opts.Get("rules"), nonElevatedClean: true);
        if (ruleError is not null) return Usage(ruleError);
        if (rules.Length == 0) return Usage(Loc.Tr("Ни одно правило не выбрано."));
        var engine = new CleanEngine();
        var scan = engine.Analyze(rules, settings.Exclusions);
        var plan = CleanPreview(scan, rules, verb, preset, whatIf, excludedAdminRules);
        if (whatIf)
        {
            Write(plan);
            return ExitOk;
        }
        if (!yes)
        {
            Write(new { ok = false, status = "needs_confirmation", error = Loc.Tr("Для изменения системы требуется подтверждение --yes. Используйте --what-if, чтобы увидеть план без изменений."), plan });
            return ExitUsage;
        }
        if (scan.Items.Count == 0)
        {
            ScheduledMaintenanceService.RecordRun(LastMaintenanceRun.Create(verb, preset, false, "ok", 0, 0, scan.Truncated));
            Write(new { ok = true, status = "ok", verb, preset, truncated = scan.Truncated, deleted = 0, recycledBytes = 0, detail = Loc.Tr("Нечего очищать.") });
            return ExitOk;
        }
        var receipt = engine.Clean(scan, rules, scan.Items.Select(i => i.Id), DeleteMode.Recycle, settings.Exclusions);
        var moved = receipt.Items.Count(i => i.Outcome == CleanOutcome.DeletedRecycled);
        var failed = receipt.Items.Count(i => i.Outcome == CleanOutcome.Failed);
        var cancelledCount = receipt.Items.Count(i => i.Outcome == CleanOutcome.SkippedCancelled);
        var ok = failed == 0 && cancelledCount == 0 && receipt.AuditSkippedCount == 0 && receipt.AuditWriteFailures == 0;
        var status = ok ? "ok" : moved > 0 ? "partial" : "failed";
        ScheduledMaintenanceService.RecordRun(LastMaintenanceRun.Create(verb, preset, false, status, moved, receipt.RecycledBytes, scan.Truncated));
        Write(new
        {
            ok,
            status,
            truncated = scan.Truncated,
            verb,
            preset,
            planned = scan.Items.Count,
            selectedRuleIds = rules.Select(r => r.Id).ToArray(),
            excludedAdminRules,
            recycled = moved,
            recycledBytes = receipt.RecycledBytes,
            failed,
            cancelled = cancelledCount,
            auditSkipped = receipt.AuditSkippedCount,
            auditWriteFailures = receipt.AuditWriteFailures,
            skipped = receipt.Items.Count - moved,
            items = receipt.Items.Take(100).Select(i => new { outcome = i.Outcome.ToString(), path = i.Path, bytes = i.Bytes, detail = i.Detail }).ToArray(),
        });
        return ok ? ExitOk : ExitError;
    }

    /// <summary>W5: the same clean/maintenance verbs through the elevated agent (one UAC):
    /// admin-required rules and permanent deletion with the restore-point gate work here.
    /// --what-if runs only the read-only analyze job.</summary>
    private static int CmdCleanElevated(AppSettings settings, string preset, string? explicitRuleIds,
        bool whatIf, bool yes, bool permanent, string verb)
    {
        var (rules, ruleError, _) = ResolveRules(CleanRuleStore.LoadEmbedded().Entries,
            preset, explicitRuleIds, nonElevatedClean: false);
        if (ruleError is not null) return Usage(ruleError);
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            Write(new { ok = false, error = Loc.Tr("Не найден исполняемый файл OptiBox.exe.") });
            return ExitError;
        }
        var ruleIds = rules.Select(r => r.Id).ToArray();
        if (ruleIds.Length == 0) return Usage(Loc.Tr("Ни одно правило не выбрано."));
        var analyze = new BrokerJobRunner.JobRequest(WcCapability.CleanAnalyze,
            JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds, settings.Exclusions)));
        if (!whatIf && !yes)
        {
            Write(new { ok = false, status = "needs_confirmation", error = Loc.Tr("Для изменения системы требуется подтверждение --yes. Используйте --what-if, чтобы увидеть план без изменений.") });
            return ExitUsage;
        }
        if (whatIf)
        {
            var only = BrokerJobRunner.RunJobs(exe, [analyze]);
            var plan = BrokerResponse.Parse<BrokerJobs.CleanAnalyzeResultDto>(only.ResultJson);
            if (plan is null)
            {
                Write(new { ok = false, error = only.Error ?? Loc.Tr("Агент не вернул план сканирования.") });
                return ExitError;
            }
            Write(ElevatedPreview(plan, verb, preset));
            return ExitOk;
        }
        // One UAC for the whole batch: the analyze job fills the agent's in-memory scan,
        // the execute job right after it consumes that same scan (empty ScanSessionId).
        var execute = new BrokerJobRunner.JobRequest(WcCapability.CleanExecute,
            JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(ruleIds,
                permanent ? "Permanent" : "Recycle", default, settings.Exclusions,
                IncludeFullPathsInAudit: false)));
        var batch = BrokerJobRunner.RunJobs(exe, [analyze, execute]);
        var scan = BrokerResponse.ParseAt<BrokerJobs.CleanAnalyzeResultDto>(batch, 0);
        var receipt = BrokerResponse.ParseAt<BrokerJobs.CleanExecuteResultDto>(batch, 1);
        if (scan is null || receipt is null)
        {
            ScheduledMaintenanceService.RecordRun(LastMaintenanceRun.Create(verb, preset, permanent, "unknown", 0, 0, scan?.Truncated ?? true));
            Write(new { ok = false, truncated = scan?.Truncated, error = batch.Error ?? Loc.Tr("Агент не вернул результат очистки.") });
            return ExitError;
        }
        if (scan.ItemCount == 0 && batch.Ok)
        {
            ScheduledMaintenanceService.RecordRun(LastMaintenanceRun.Create(verb, preset, permanent, "ok", 0, 0, scan.Truncated));
            Write(new { ok = true, status = "ok", verb, preset, truncated = scan.Truncated, elevated = true, deleted = 0, detail = Loc.Tr("Нечего очищать.") });
            return ExitOk;
        }
        var cleanOk = batch.Ok && receipt.Failed == 0 && !receipt.TimedOut
            && receipt.AuditWriteFailures == 0 && receipt.AuditSkipped == 0;
        var status = cleanOk ? "ok" : receipt.Deleted > 0 ? "partial" : "failed";
        ScheduledMaintenanceService.RecordRun(LastMaintenanceRun.Create(verb, preset, permanent, status,
            receipt.Deleted, permanent ? receipt.FreedBytes : receipt.RecycledBytes, scan.Truncated));
        Write(new
        {
            ok = cleanOk,
            status,
            truncated = scan.Truncated,
            verb,
            preset,
            elevated = true,
            permanent,
            planned = scan.ItemCount,
            deleted = receipt.Deleted,
            skipped = receipt.Skipped,
            failed = receipt.Failed,
            recycledBytes = receipt.RecycledBytes,
            freedBytes = receipt.FreedBytes,
            restorePoint = receipt.RestorePointNote,
            error = batch.Error,
        });
        return cleanOk ? ExitOk : ExitError;
    }

    private static int CmdUpdatesCheck()
    {
        var wu = WindowsUpdateService.Read();
        var wuOk = string.IsNullOrWhiteSpace(wu.Error);
        var wgOk = false;
        object? winGet = null;
        try
        {
            var scan = PackageUpdates.Search();
            wgOk = true;
            winGet = new { ok = true, offers = scan.Offers.Length, unknownVersions = scan.UnknownVersions, ambiguous = scan.Ambiguous };
        }
        catch (Exception ex)
        {
            winGet = new { ok = false, error = ex.Message };
        }
        var allOk = wuOk && wgOk;
        var status = allOk ? "ok" : (wuOk || wgOk ? "partial" : "failed");
        Write(new
        {
            ok = allOk,
            status,
            windowsUpdate = new
            {
                pendingCount = wu.PendingCount,
                pendingTitles = wu.PendingTitles,
                lastDetect = wu.LastDetect,
                lastInstall = wu.LastInstall,
                activeHours = wu.ActiveHours,
                pauseUntil = wu.PauseUntil,
                history = wu.History,
                error = wu.Error,
            },
            winGet,
        });
        return wuOk || wgOk ? ExitOk : ExitError;
    }

    private static int CmdDriversInventory()
    {
        var rows = DriverInventoryService.ReadInstalled();
        Write(new { ok = true, count = rows.Count, drivers = rows });
        return ExitOk;
    }

    private static int CmdConfig(AppSettings settings, Options opts)
    {
        var action = opts.Positionals.FirstOrDefault() ?? opts.Get("action");
        if (string.Equals(action, "export", StringComparison.OrdinalIgnoreCase))
        {
            var path = opts.Get("out");
            if (string.IsNullOrWhiteSpace(path)) return Usage(Loc.Tr("Укажите --out <file.json>"));
            var (ok, detail) = ConfigProfileService.Export(settings, path);
            Write(new { ok, detail });
            return ok ? ExitOk : ExitError;
        }
        if (string.Equals(action, "import", StringComparison.OrdinalIgnoreCase))
        {
            var path = opts.Positionals.Skip(1).FirstOrDefault() ?? opts.Get("in");
            if (string.IsNullOrWhiteSpace(path)) return Usage(Loc.Tr("Укажите файл профиля: --cli config import <file.json> [--yes]"));
            var preview = ConfigProfileService.PreviewImport(path, settings);
            if (!preview.Ok)
            {
                Write(new { ok = false, error = preview.Error });
                return ExitError;
            }
            if (!opts.Has("yes"))
            {
                Write(new { ok = false, error = Loc.Tr("Для применения профиля требуется --yes."), changes = preview.Changes });
                return ExitUsage;
            }
            var proposed = preview.Proposed!;
            var apply = ConfigProfileService.ApplyPreferences(proposed,
                s => ScheduledMaintenanceService.Configure(s, Environment.ProcessPath ?? ""), s => SettingsStore.Save(s));
            var complete = apply.Ok && preview.PendingTweaks.Length == 0;
            Write(new
            {
                ok = complete, applied = complete,
                status = complete ? "ok" : apply.ScheduleApplied ? "partial" : "failed",
                settingsApplied = apply.Ok, scheduleApplied = apply.ScheduleApplied,
                scheduleDetail = apply.Detail,
                changes = apply.Ok ? ConfigProfileService.Diff(settings, proposed) : [],
                skippedTweaks = preview.PendingTweaks,
                error = !apply.Ok ? apply.Detail : complete ? null : Loc.Tr("Примените твики отдельно через интерфейс OptiBox."),
            });
            return complete ? ExitOk : ExitError;
        }
        return Usage(Loc.Tr("Использование: --cli config export --out <file.json> | config import <file.json> [--yes]"));
    }

    /// <summary>Pure per-verb option and positional contract (no silent --rules or typo acceptance).</summary>
    internal static string? ValidateVerbOptions(string verb, Options o)
    {
        var allowed = VerbOptionKeys.TryGetValue(verb, out var set) ? set : EmptyOptionKeys;
        foreach (var (key, value) in o.Values)
        {
            if (!allowed.Contains(key)) return Loc.Tr($"Неизвестный или неподдерживаемый параметр для «{verb}»: --{key}");
            if (key is "what-if" or "yes" or "elevate" or "permanent" or "request-token" && value is not null)
                return Loc.Tr($"Флаг --{key} не принимает значения.");
        }

        if (verb is "clean" or "maintenance")
        {
            if (o.Has("request-token") && o.Has("yes")) return Loc.Tr("--request-token несовместим с --yes (токен сам заменяет подтверждение).");
            if (o.Has("request-token") && o.Has("what-if")) return Loc.Tr("--request-token используется только для реального запуска без --what-if.");
            if (o.Has("confirm-token") && o.Has("what-if")) return Loc.Tr("--confirm-token не используется вместе с --what-if (предпросмотр не требует токена).");
            if (o.Has("confirm-token") && string.IsNullOrWhiteSpace(o.Get("confirm-token"))) return Loc.Tr("--confirm-token требует значение (base64).");
            if (o.Has("confirm-token") && !o.Has("yes")) return Loc.Tr("--confirm-token передаётся вместе с --yes.");
        }

        switch (verb)
        {
            case "maintenance" when !(o.Positionals.Count == 1 && o.Positionals[0] == "run"):
            case "updates" when !(o.Positionals.Count == 1 && o.Positionals[0] == "check"):
                return Loc.Tr("Некорректные аргументы подкоманды.");
            case "drivers":
            {
                var action = o.Positionals.FirstOrDefault();
                if (action is not ("inventory" or "export") || o.Positionals.Count != 1)
                    return Loc.Tr("Используйте drivers inventory или drivers export --out <dir> [--yes].");
                if (action == "inventory" && (o.Has("out") || o.Has("yes")))
                    return Loc.Tr("Для drivers inventory не требуются --out или --yes.");
                if (action == "export")
                {
                    var plan = ValidateDriversExportCommand(o);
                    if (!plan.ValidForm) return plan.Error ?? Loc.Tr("Некорректные параметры drivers export.");
                }
                break;
            }
            case "status" or "scan" or "clean" or "contract" when o.Positionals.Count != 0:
                return Loc.Tr("Лишние позиционные аргументы для команды.");
            case "config":
                var cAction = o.Positionals.FirstOrDefault();
                if (cAction is not ("export" or "import")) return Loc.Tr("Используйте config export или config import.");
                if (cAction == "export" && o.Positionals.Count != 1) return Loc.Tr("Укажите выходной файл через --out <file.json>.");
                if (cAction == "import" && o.Positionals.Count > 2) return Loc.Tr("Лишние позиционные аргументы для config import.");
                break;
            case "journal":
                if (o.Has("limit") && (!int.TryParse(o.Get("limit"), out var lim) || lim is < 1 or > 100))
                    return Loc.Tr("--limit должен быть целым числом от 1 до 100.");
                if (o.Positionals.Count != 1) return Loc.Tr("Укажите подкоманду journal verify или journal list.");
                if (o.Positionals[0] == "list")
                {
                    if (o.Has("in") || o.Has("expect-sha256")) return Loc.Tr("--in и --expect-sha256 не применяются к journal list.");
                    break;
                }
                if (o.Positionals[0] != "verify") return Loc.Tr("Поддерживаются только journal verify и journal list.");
                if (string.IsNullOrWhiteSpace(o.Get("in"))) return Loc.Tr("Укажите файл чека через --in <file.proof.json>.");
                if (o.Has("expect-sha256") && !ProofReportVerifier.IsHex64(o.Get("expect-sha256")))
                    return Loc.Tr("--expect-sha256 должен содержать ровно 64 hex-символа.");
                break;
            case "repair":
                if (!(o.Positionals.Count == 1 && o.Positionals[0] == "status")) return Loc.Tr("Поддерживается только read-only команда repair status.");
                break;
        }
        return null;
    }

    internal sealed record DriversExportPlan(bool Ok, string Status, string? OutDir, string? Error,
        int ExitCode, bool ValidForm);

    /// <summary>Pure validation for drivers export — never touches broker. Without --yes it
    /// returns status "needs_confirmation" (ValidForm stays true so ValidateVerbOptions accepts form).</summary>
    internal static DriversExportPlan ValidateDriversExportCommand(Options o)
    {
        var outArg = o.Get("out");
        if (string.IsNullOrWhiteSpace(outArg))
            return new DriversExportPlan(false, "usage_error", null, Loc.Tr("Укажите папку экспорта через --out <dir>."), ExitUsage, false);
        if (!Path.IsPathFullyQualified(outArg) || outArg.StartsWith(@"\\", StringComparison.Ordinal))
            return new DriversExportPlan(false, "usage_error", null, Loc.Tr("Папка экспорта должна быть абсолютным локальным путём (не UNC)."), ExitUsage, false);
        string full;
        try { full = Path.GetFullPath(outArg); } catch { return new DriversExportPlan(false, "usage_error", null, Loc.Tr("Некорректный путь папки экспорта."), ExitUsage, false); }
        var root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? "");
        if (root.Length == 0 || string.Equals(Path.TrimEndingDirectorySeparator(full), root, StringComparison.OrdinalIgnoreCase))
            return new DriversExportPlan(false, "usage_error", null, Loc.Tr("Нельзя экспортировать драйверы прямо в корень тома."), ExitUsage, false);
        if (!DriverBackupGuard.IsOutsideWindows(full, out var winWhy))
            return new DriversExportPlan(false, "usage_error", null, winWhy, ExitUsage, false);

        if (!o.Has("yes"))
            return new DriversExportPlan(false, "needs_confirmation",
                full, Loc.Tr("Экспорт драйверов создаёт резервную копию через UAC и требует явного подтверждения --yes."), ExitUsage, true);
        return new DriversExportPlan(true, "ready", full, null, ExitOk, true);
    }

    private static int CmdDriversExport(Options o)
    {
        var plan = ValidateDriversExportCommand(o);
        if (!plan.ValidForm) return Usage(plan.Error ?? Loc.Tr("Ошибка аргументов drivers export."));
        if (plan.Status == "needs_confirmation")
        {
            Write(new { ok = false, status = "needs_confirmation", error = plan.Error });
            return ExitUsage;
        }
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            Write(new { ok = false, status = "failed", error = Loc.Tr("Не найден исполняемый файл OptiBox.exe.") });
            return ExitError;
        }
        var payload = new BrokerJobs.DriverMaintenancePayload("export", plan.OutDir);
        var batch = BrokerJobRunner.RunJobs(exe, [new BrokerJobRunner.JobRequest(WcCapability.ExportDrivers, JsonSerializer.Serialize(payload))]);
        var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(batch.ResultJson);
        var ok = batch.Ok && (dto?.Ok ?? false);
        Write(new { ok, status = ok ? "ok" : "failed", detail = dto?.Detail ?? batch.Error ?? Loc.Tr("Экспорт драйверов не подтверждён.") });
        return ok ? ExitOk : ExitError;
    }

    private static int CmdContract()
    {
        Write(new
        {
            ok = true,
            status = "ok",
            schema = 1,
            optiboxVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "3.0.0",
            requiresElevation = false,
            cli = CliContract.GetVerbs(),
            capabilities = Wc.Core.Elevation.CapabilityContractCatalog.GetAll(),
        });
        return ExitOk;
    }

    private static int CmdJournalVerify(Options o)
    {
        var res = ProofReportVerifier.VerifyLocal(o.Get("in")!, o.Get("expect-sha256"));
        var ok = res.StructureValid && res.HashMatches;
        Write(new
        {
            ok,
            status = ok ? "ok" : "failed",
            structureValid = res.StructureValid,
            hashMatches = res.HashMatches,
            sha256 = res.Sha256Hex,
            sessionCount = res.SessionCount,
            itemCount = res.ItemCount,
            errors = res.Errors,
        });
        return ok ? ExitOk : ExitError;
    }

    private static int CmdJournalList(Options o)
    {
        var limit = 20;
        if (o.Has("limit")) int.TryParse(o.Get("limit"), out limit);
        limit = Math.Clamp(limit, 1, 100);
        var reader = new RevertJournal(mac: JournalMac.Unsigned());
        var listing = reader.ListSessionsDetailed();
        var rows = listing.Sessions.Take(limit).Select(s =>
        {
            var canRevert = s.EntryCount > 0 && reader.TryLoadSessionForDisplay(s.SessionId, out var entries, out _)
                && entries.Any(e => !string.IsNullOrWhiteSpace(e.BeforeJson));
            return new
            {
                sessionId = s.SessionId,
                createdUtc = s.StartedUtc,
                startedUtc = s.StartedUtc,
                itemCount = s.EntryCount,
                canRevert,
            };
        }).ToArray();
        Write(new { ok = true, status = "ok", limit, count = rows.Length, sessions = rows });
        return ExitOk;
    }

    private static int CmdRepairStatus()
    {
        try
        {
            var s = OsRepairStatusService.Read();
            Write(new
            {
                ok = true,
                status = "ok",
                dirty = s.Dirty,
                dirtyError = s.Error,
                dirtyDetail = s.Error,
                disks = s.Disks,
                minidumpCount = s.Minidumps.Length,
                minidumps = s.Minidumps.Take(50).ToArray(),
                recentErrorCount = s.RecentErrors.Length,
            });
            return ExitOk;
        }
        catch (Exception ex)
        {
            Write(new { ok = false, status = "failed", error = ex.Message });
            return ExitError;
        }
    }

    /// <summary>Pure rule selection: explicit --rules resolve exact catalog IDs independently of
    /// preset; non-elevated preset cleans omit admin rules (explicit admin --rules get an error).</summary>
    internal static (CleanRule[] Rules, string? Error, int ExcludedAdminPresetRules) ResolveRules(
        IEnumerable<CleanRule> catalog, string preset, string? explicitIds, bool nonElevatedClean)
    {
        if (!CliPresets.IsValid(preset)) return ([], Loc.Tr($"Неизвестный пресет: {preset}"), 0);
        var all = catalog.ToList();
        if (!string.IsNullOrWhiteSpace(explicitIds))
        {
            var ids = explicitIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal).Take(201).ToArray();
            if (ids.Length is 0 or > 200) return ([], Loc.Tr("Список --rules пуст или содержит более 200 ID."), 0);
            var selected = new List<CleanRule>(ids.Length);
            foreach (var id in ids)
            {
                var rule = all.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
                if (rule is null) return ([], Loc.Tr($"Неизвестный ID правила очистки: {id}"), 0);
                if (nonElevatedClean && rule.RequiresAdmin)
                    return ([], Loc.Tr($"Правило {id} требует прав администратора — повторите с --elevate."), 0);
                selected.Add(rule);
            }
            return (selected.ToArray(), null, 0);
        }
        var presetRules = CliPresets.SelectRules(all, preset);
        if (!nonElevatedClean) return (presetRules, null, 0);
        var nonAdmin = presetRules.Where(r => !r.RequiresAdmin).ToArray();
        return (nonAdmin, null, presetRules.Length - nonAdmin.Length);
    }

    internal sealed class Options
    {
        public Dictionary<string, string?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Positionals { get; } = [];
        public string? Error { get; set; }
        public string? Get(string name) => Values.TryGetValue(name, out var v) ? v : null;
        public bool Has(string name) => Values.ContainsKey(name);
    }

    internal static Options ParseOptions(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal))
            {
                o.Positionals.Add(a);
                continue;
            }
            var name = a[2..];
            string? value = null;
            var eq = name.IndexOf('=');
            if (eq >= 0) { value = name[(eq + 1)..]; name = name[..eq]; }
            else if (name is "out" or "in" or "preset" or "rules" or "expect-sha256" or "limit" or "confirm-token")
            {
                if (i + 1 >= args.Length) { o.Error = Loc.Tr($"Параметр --{name} требует значения."); return o; }
                value = args[++i];
            }
            o.Values[name.ToLowerInvariant()] = value;
        }
        return o;
    }

    private static void Write(object payload) =>
        Console.WriteLine(JsonSerializer.Serialize(payload, JsonOut));
}
