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
            Write(new { ok = false, error = opts.Error });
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
                "drivers" => Usage(Loc.Tr("Использование: --cli drivers inventory")),
                "config" => CmdConfig(settings, opts),
                "journal" => CmdJournalVerify(opts),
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
        if (elevate) return CmdCleanElevated(settings, preset, opts.Get("rules"), whatIf, yes, permanent, verb);
        var (rules, ruleError, excludedAdminRules) = ResolveRules(CleanRuleStore.LoadEmbedded().Entries,
            preset, opts.Get("rules"), nonElevatedClean: true);
        if (ruleError is not null) return Usage(ruleError);
        if (rules.Length == 0) return Usage(Loc.Tr("Ни одно правило не выбрано."));
        var engine = new CleanEngine();
        var scan = engine.Analyze(rules, settings.Exclusions);
        var plan = new
        {
            ok = true,
            verb,
            preset,
            whatIf,
            totalBytes = scan.TotalBytes,
            itemCount = scan.Items.Count,
            rules = scan.Items.GroupBy(i => (i.RuleId, i.RuleTitle))
                .Select(g => new { id = g.Key.RuleId, title = g.Key.RuleTitle, files = g.Count(), bytes = g.Sum(i => i.Bytes) })
                .OrderByDescending(x => x.bytes).ToArray(),
            selectedRuleIds = rules.Select(r => r.Id).ToArray(),
            excludedAdminRules,
        };
        if (whatIf)
        {
            Write(plan);
            return ExitOk;
        }
        if (!yes)
        {
            Write(new { ok = false, error = Loc.Tr("Для изменения системы требуется подтверждение --yes. Используйте --what-if, чтобы увидеть план без изменений."), plan });
            return ExitUsage;
        }
        if (scan.Items.Count == 0)
        {
            Write(new { ok = true, verb, preset, deleted = 0, recycledBytes = 0, detail = Loc.Tr("Нечего очищать.") });
            return ExitOk;
        }
        var receipt = engine.Clean(scan, rules, scan.Items.Select(i => i.Id), DeleteMode.Recycle, settings.Exclusions);
        var moved = receipt.Items.Count(i => i.Outcome == CleanOutcome.DeletedRecycled);
        var failed = receipt.Items.Count(i => i.Outcome == CleanOutcome.Failed);
        var cancelledCount = receipt.Items.Count(i => i.Outcome == CleanOutcome.SkippedCancelled);
        var ok = failed == 0 && cancelledCount == 0 && receipt.AuditSkippedCount == 0 && receipt.AuditWriteFailures == 0;
        if (moved > 0) ScheduledMaintenanceService.RecordRun(preset, moved, receipt.RecycledBytes);
        Write(new
        {
            ok,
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
            Write(new { ok = false, error = Loc.Tr("Для изменения системы требуется подтверждение --yes. Используйте --what-if, чтобы увидеть план без изменений.") });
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
            Write(new
            {
                ok = true,
                verb,
                preset,
                whatIf = true,
                elevated = true,
                totalBytes = plan.TotalBytes,
                itemCount = plan.ItemCount,
                rules = (plan.RuleTotals ?? []).Select(r => new { id = r.RuleId, title = r.Title, files = r.Files, bytes = r.Bytes }).ToArray(),
                skippedRules = plan.SkippedRules ?? [],
            });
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
            Write(new { ok = false, error = batch.Error ?? Loc.Tr("Агент не вернул результат очистки.") });
            return ExitError;
        }
        if (scan.ItemCount == 0 && batch.Ok)
        {
            Write(new { ok = true, verb, preset, elevated = true, deleted = 0, detail = Loc.Tr("Нечего очищать.") });
            return ExitOk;
        }
        if (batch.Ok) ScheduledMaintenanceService.RecordRun(preset, receipt.Deleted, receipt.RecycledBytes);
        var cleanOk = batch.Ok && receipt.Failed == 0 && !receipt.TimedOut;
        Write(new
        {
            ok = cleanOk,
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
        object? winGet = null;
        try
        {
            var scan = PackageUpdates.Search();
            winGet = new { ok = true, offers = scan.Offers.Length, unknownVersions = scan.UnknownVersions, ambiguous = scan.Ambiguous };
        }
        catch (Exception ex)
        {
            winGet = new { ok = false, error = ex.Message };
        }
        Write(new
        {
            ok = true,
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
        return ExitOk;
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
            var merged = ConfigProfileService.Merge(preview.Document!, settings);
            string? scheduleDetail = null;
            if (merged.ScheduledMaintenanceEnabled)
            {
                var exe = Environment.ProcessPath ?? "";
                var (okTask, taskDetail) = ScheduledMaintenanceService.Install(exe,
                    ScheduledMaintenanceService.ScheduledPreset, merged.ScheduledMaintenanceHour, merged.ScheduledMaintenanceDays);
                scheduleDetail = taskDetail;
                if (!okTask)
                {
                    merged.ScheduledMaintenanceEnabled = false;
                    SettingsStore.Save(merged);
                    Write(new { ok = false, error = Loc.Tr("Профиль не применён: задача плановой очистки не создана. ") + taskDetail });
                    return ExitError;
                }
            }
            else if (ScheduledMaintenanceService.IsInstalled())
            {
                var (okTask, taskDetail) = ScheduledMaintenanceService.Uninstall();
                scheduleDetail = taskDetail;
                if (!okTask)
                {
                    Write(new { ok = false, error = Loc.Tr("Профиль частично применён: прежняя задача плановой очистки не удалена. ") + taskDetail });
                    return ExitError;
                }
            }
            SettingsStore.Save(merged);
            Write(new { ok = true, applied = true, scheduleDetail, changes = preview.Changes });
            return ExitOk;
        }
        return Usage(Loc.Tr("Использование: --cli config export --out <file.json> | config import <file.json> [--yes]"));
    }

    /// <summary>Pure per-verb option and positional contract (no silent --rules or typo acceptance).</summary>
    internal static string? ValidateVerbOptions(string verb, Options o)
    {
        var allowed = verb switch
        {
            "scan" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "preset", "rules" },
            "clean" or "maintenance" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "preset", "rules", "what-if", "yes", "elevate", "permanent" },
            "config" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "out", "in", "yes" },
            "journal" => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "in", "expect-sha256", "limit" },
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        };
        foreach (var (key, value) in o.Values)
        {
            if (!allowed.Contains(key)) return Loc.Tr($"Неизвестный или неподдерживаемый параметр для «{verb}»: --{key}");
            if (key is "what-if" or "yes" or "elevate" or "permanent" && value is not null)
                return Loc.Tr($"Флаг --{key} не принимает значения.");
        }
        switch (verb)
        {
            case "maintenance" when !(o.Positionals.Count == 1 && o.Positionals[0] == "run"):
            case "updates" when !(o.Positionals.Count == 1 && o.Positionals[0] == "check"):
            case "drivers" when !(o.Positionals.Count == 1 && o.Positionals[0] == "inventory"):
                return Loc.Tr("Некорректные аргументы подкоманды.");
            case "status" or "scan" or "clean" when o.Positionals.Count != 0:
                return Loc.Tr("Лишние позиционные аргументы для команды.");
            case "config":
                var action = o.Positionals.FirstOrDefault();
                if (action is not ("export" or "import")) return Loc.Tr("Используйте config export или config import.");
                if (action == "export" && o.Positionals.Count != 1) return Loc.Tr("Укажите выходной файл через --out <file.json>.");
                if (action == "import" && o.Positionals.Count > 2) return Loc.Tr("Лишние позиционные аргументы для config import.");
                break;
            case "journal":
                if (!(o.Positionals.Count == 1 && o.Positionals[0] == "verify")) return Loc.Tr("Поддерживается только подкоманда journal verify.");
                if (string.IsNullOrWhiteSpace(o.Get("in"))) return Loc.Tr("Укажите файл чека через --in <file.proof.json>.");
                if (o.Has("expect-sha256") && !ProofReportVerifier.IsHex64(o.Get("expect-sha256")))
                    return Loc.Tr("--expect-sha256 должен содержать ровно 64 hex-символа.");
                if (o.Has("limit") && (!int.TryParse(o.Get("limit"), out var lim) || lim is < 1 or > 100))
                    return Loc.Tr("--limit должен быть целым числом от 1 до 100.");
                break;
        }
        return null;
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
            else if (name is "out" or "in" or "preset" or "rules" or "expect-sha256" or "limit")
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
