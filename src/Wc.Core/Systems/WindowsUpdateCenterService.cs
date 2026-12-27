using System.Diagnostics;
using System.Runtime.InteropServices;
using Wc.Core.Elevation;
using Microsoft.Win32;
using Wc.Core.Platform;
using Wc.Core.Changes;
using Wc.Core.Journal;
using Wc.Core.Primitives;

namespace Wc.Core.Systems;

public sealed record WindowsUpdateOffer(string UpdateId, int RevisionNumber, string Title, string Kb,
    long MaxDownloadSizeBytes, bool Downloaded);

public sealed record UpdateSearchResult(IReadOnlyList<WindowsUpdateOffer> Offers, int? Total, string? Error)
{
    public bool Incomplete => Error is not null || Total != Offers.Count;
}

public sealed record WindowsUpdateSelection(string UpdateId, int RevisionNumber);

public sealed record WindowsUpdateInstallResult(bool Ok, int Installed, int Failed, bool RebootRequired,
    string Detail, string[] PerUpdate);

/// <summary>W3: Windows Update Center write side. Uses the same WUA COM provider as
/// <see cref="WindowsUpdateService"/> (Software updates only, never drivers). Selection is
/// explicit: every offer is re-resolved by UpdateID + RevisionNumber before install; EULAs are
/// never accepted on the user's behalf; reboot is reported, never forced.</summary>
public static class WindowsUpdateCenterService
{
    private static readonly Guid UpdateSessionClass = new("4CB43D7F-7EEE-4906-8698-60DA1C38F2FE");
    private const string UxSettings = @"HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";

    public static IReadOnlyList<WindowsUpdateOffer> SearchPending(bool online = false) => SearchDetailed(online).Offers;

    public static UpdateSearchResult SearchDetailed(bool online = false)
    {
        var offers = new List<WindowsUpdateOffer>();
        int? total = null;
        object? session = null, searcher = null, result = null, updates = null;
        try
        {
            session = Activator.CreateInstance(Type.GetTypeFromCLSID(UpdateSessionClass, throwOnError: true)!)!;
            searcher = ((dynamic)session).CreateUpdateSearcher();
            ((dynamic)searcher).Online = online;
            result = ((dynamic)searcher).Search("IsInstalled=0 AND IsHidden=0 AND Type='Software'");
            var code = (int)((dynamic)result).ResultCode;
            if (code != 2) return new(offers, null, $"Windows Update ResultCode={code}");
            updates = ((dynamic)result).Updates;
            total = (int)((dynamic)updates).Count;
            var count = Math.Min(100, total.Value);
            for (var i = 0; i < count; i++)
            {
                object? uRc = null, idRc = null, kbRc = null;
                try
                {
                    dynamic u = ((dynamic)updates).Item(i);
                    uRc = (object)u;
                    dynamic ident = u.Identity;
                    idRc = (object)ident;
                    var id = (string?)ident.UpdateID ?? "";
                    var rev = (int)ident.RevisionNumber;
                    if (id.Length == 0) continue;
                    var kb = "";
                    try
                    {
                        dynamic kbIds = u.KBArticleIDs;
                        kbRc = kbIds is null ? null : (object)kbIds;
                        if (kbIds is not null && (int)kbIds.Count > 0) kb = "KB" + (string?)kbIds.Item(0) ?? "";
                    }
                    catch { /* KB list is optional */ }
                    long size = 0;
                    try { size = Convert.ToInt64(u.MaxDownloadSize); } catch { }
                    var downloaded = false;
                    try { downloaded = (bool)u.IsDownloaded; } catch { }
                    offers.Add(new WindowsUpdateOffer(id, rev, (string?)u.Title ?? id, kb ?? "", size, downloaded));
                }
                finally { Release(kbRc); Release(idRc); Release(uRc); }
            }
            return new(offers, total, null);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            return new(offers, total, ex.Message);
        }
        finally
        {
            Release(updates); Release(result); Release(searcher); Release(session);
        }
    }

    public static WindowsUpdateInstallResult Install(IReadOnlyList<WindowsUpdateSelection> selected,
        Func<bool>? cancelled = null, Action<string, int, int>? progress = null)
    {
        if (selected is not { Count: > 0 })
            return new WindowsUpdateInstallResult(false, 0, 0, false, Loc.Tr("Обновления не выбраны."), []);
        if (selected.Count > 50)
            return new WindowsUpdateInstallResult(false, 0, 0, false, Loc.Tr("Слишком много обновлений в одном пакете (максимум 50)."), []);

        var perUpdate = new List<string>();
        dynamic? session = null, searcher = null, result = null, updates = null, installer = null, installResult = null, toInstall = null;
        try
        {
            session = Activator.CreateInstance(Type.GetTypeFromCLSID(UpdateSessionClass, throwOnError: true)!)!;
            searcher = ((dynamic)session).CreateUpdateSearcher();
            ((dynamic)searcher).Online = false; // re-resolve the offers the user actually saw
            result = ((dynamic)searcher).Search("IsInstalled=0 AND IsHidden=0 AND Type='Software'");
            if ((int)((dynamic)result).ResultCode != 2)
                return new WindowsUpdateInstallResult(false, 0, 0, false, Loc.Tr("Windows Update не вернул список обновлений — обновите список."), []);

            updates = ((dynamic)result).Updates;
            var collectionType = Type.GetTypeFromProgID("Microsoft.Update.UpdateColl", throwOnError: true)!;
            toInstall = Activator.CreateInstance(collectionType)!;
            var count = (int)((dynamic)updates).Count;
            var matched = 0;
            for (var s = 0; s < selected.Count; s++)
            {
                if (cancelled?.Invoke() == true)
                    return new WindowsUpdateInstallResult(false, 0, 0, false, Loc.Tr("Установка отменена пользователем."), perUpdate.ToArray());
                var want = selected[s];
                object? found = null;
                for (var i = 0; i < count; i++)
                {
                    object? uRc = null, idRc = null;
                    try
                    {
                        dynamic u = ((dynamic)updates).Item(i);
                        uRc = (object)u;
                        dynamic ident = u.Identity;
                        idRc = (object)ident;
                        if (string.Equals((string?)ident.UpdateID, want.UpdateId, StringComparison.OrdinalIgnoreCase)
                            && (int)ident.RevisionNumber == want.RevisionNumber)
                        {
                            found = uRc;
                            uRc = null; // ownership moved to 'found'
                            break;
                        }
                    }
                    finally { Release(idRc); Release(uRc); }
                }
                if (found is null)
                {
                    perUpdate.Add(Loc.Tr($"не найдено в текущем списке (пропущено): {want.UpdateId} rev {want.RevisionNumber}"));
                    continue;
                }
                try
                {
                    dynamic foundDyn = found;
                    var title = (string?)foundDyn.Title ?? want.UpdateId;
                    var eula = true;
                    try { eula = (bool)foundDyn.EulaAccepted; } catch { }
                    if (!eula)
                    {
                        perUpdate.Add(Loc.Tr($"требует принятия лицензии в Windows Update (не принимаем автоматически): {title}"));
                        continue;
                    }
                    ((dynamic)toInstall).Add(foundDyn);
                    matched++;
                }
                finally { Release(found); }
            }
            if (matched == 0)
                return new WindowsUpdateInstallResult(false, 0, 0, false,
                    Loc.Tr("Ни одно выбранное обновление не готово к установке (лицензия или список изменился)."), perUpdate.ToArray());

            installer = ((dynamic)session).CreateUpdateInstaller();
            installer.Updates = toInstall;
            var total = (int)toInstall.Count;
            progress?.Invoke(Loc.Tr("установка обновлений"), 0, total);
            installResult = installer.Install();
            var rc = (int)installResult.ResultCode;
            var outcome = ProcessInstallResultCore(rc, total, i =>
            {
                object? rRc = null, itemRc = null;
                try
                {
                    dynamic r = ((dynamic)installResult).GetUpdateResult(i);
                    rRc = (object)r;
                    var code = (int)r.ResultCode;
                    var title = "";
                    try
                    {
                        dynamic item = ((dynamic)toInstall).Item(i);
                        itemRc = (object)item;
                        title = (string?)item.Title ?? "";
                    }
                    catch { /* title is optional for diagnostics */ }
                    return (code, title);
                }
                finally { Release(itemRc); Release(rRc); }
            }, () =>
            {
                try { return (bool)installResult.RebootRequired; }
                catch { return false; }
            });
            perUpdate.AddRange(outcome.PerUpdate);
            progress?.Invoke(Loc.Tr("установка обновлений"), total, total);
            return outcome;
        }
        catch (Exception ex)
        {
            return new WindowsUpdateInstallResult(false, 0, 0, false, Loc.Tr($"Ошибка Windows Update: {ex.Message}"), perUpdate.ToArray());
        }
        finally
        {
                    Release(installResult); Release(installer);
                    Release(toInstall); Release(updates); Release(result); Release(searcher); Release(session);
        }
    }

    /// <summary>Evaluates WUA IInstallationResult via GetUpdateResult(i) and IInstallationResult.RebootRequired
    /// (neither IInstallationResult.Updates nor IUpdateInstaller.RebootRequired exist in WUA COM).</summary>
    internal static WindowsUpdateInstallResult ProcessInstallResultCore(
        int overallResultCode,
        int total,
        Func<int, (int ResultCode, string Title)> getItemResult,
        Func<bool> getRebootRequired)
    {
        var perUpdate = new List<string>();
        var installed = 0;
        var failed = 0;
        if (overallResultCode is 2 or 3)
        {
            for (var i = 0; i < total; i++)
            {
                var (code, title) = getItemResult(i);
                if (code == 2) { installed++; perUpdate.Add(Loc.Tr($"установлено: {title}")); }
                else { failed++; perUpdate.Add(Loc.Tr($"не установлено (код {code}): {title}")); }
            }
        }
        else
        {
            failed = total;
            perUpdate.Add(Loc.Tr($"Windows Update вернул код {overallResultCode}"));
        }
        var reboot = getRebootRequired();
        var ok = installed > 0 && failed == 0 && overallResultCode is 2 or 3;
        var detail = Loc.Tr($"Установлено: {installed}, не установлено: {failed}.") + (reboot ? " " + Loc.Tr("Требуется перезагрузка.") : "");
        return new WindowsUpdateInstallResult(ok, installed, failed, reboot, detail, perUpdate.ToArray());
    }

    /// <summary>W3: active hours / pause through the documented UX settings values, journal-first.
    /// Windows may adjust these values itself (it does when the device is managed); the revert
    /// step restores the exact prior bytes.</summary>
    public static Change Configure(IJournalSink? journal, string mode, int startHour, int endHour, int days)
    {
        var cs = new ChangeSet();
        var reg = new RegistryService(journal);
        if (string.Equals(mode, "ActiveHours", StringComparison.OrdinalIgnoreCase))
        {
            if (startHour is < 0 or > 23 || endHour is < 0 or > 23 || startHour == endHour)
                throw new InvalidOperationException(Loc.Tr("Активные часы: укажите разные часы в диапазоне 0–23."));
            var a = reg.Write(cs, UxSettings, "ActiveHoursStart", RegistryValueKind.DWord, startHour.ToString());
            var b = reg.Write(cs, UxSettings, "ActiveHoursEnd", RegistryValueKind.DWord, endHour.ToString());
            var ok = a.Kind is ChangeKind.Change or ChangeKind.Skip && !a.IsError
                && b.Kind is ChangeKind.Change or ChangeKind.Skip && !b.IsError;
            var detail = ok
                ? Loc.Tr($"Активные часы: {startHour:D2}:00–{endHour:D2}:00 (Windows может скорректировать значение).")
                : Loc.Tr($"Активные часы не изменены: {a.Detail}; {b.Detail}");
            return new Change(ok ? ChangeKind.Change : ChangeKind.Refused, "windows-update: active hours", detail,
                ok ? new ChangeSetRevertStep(cs) : null, isError: !ok);
        }
        if (string.Equals(mode, "Pause", StringComparison.OrdinalIgnoreCase))
        {
            if (days is < 0 or > 35)
                throw new InvalidOperationException(Loc.Tr("Пауза обновлений: допустимо от 0 до 35 дней."));
            var now = DateTime.UtcNow;
            var until = now.AddDays(days);
            const string fmt = "yyyy-MM-ddTHH:mm:ssZ";
            var c = new List<Change>
            {
                reg.Write(cs, UxSettings, "PauseUpdatesExpiryTime", RegistryValueKind.String, until.ToString(fmt)),
                reg.Write(cs, UxSettings, "PauseFeatureUpdatesStartTime", RegistryValueKind.String, now.ToString(fmt)),
                reg.Write(cs, UxSettings, "PauseQualityUpdatesStartTime", RegistryValueKind.String, now.ToString(fmt)),
                reg.Write(cs, UxSettings, "PauseFeatureUpdatesEndTime", RegistryValueKind.String, until.ToString(fmt)),
                reg.Write(cs, UxSettings, "PauseQualityUpdatesEndTime", RegistryValueKind.String, until.ToString(fmt)),
            };
            var ok = c.All(x => x.Kind is ChangeKind.Change or ChangeKind.Skip && !x.IsError);
            var detail = ok
                ? (days == 0 ? Loc.Tr("Пауза обновлений снята.") : Loc.Tr($"Обновления приостановлены до {until.ToLocalTime():yyyy-MM-dd HH:mm}."))
                : Loc.Tr("Пауза обновлений не изменена: ") + string.Join("; ", c.Where(x => x.Kind == ChangeKind.Refused).Select(x => x.Detail));
            return new Change(ok ? ChangeKind.Change : ChangeKind.Refused, "windows-update: pause", detail,
                ok ? new ChangeSetRevertStep(cs) : null, isError: !ok);
        }
        throw new InvalidOperationException(Loc.Tr("Неизвестный режим настройки Windows Update."));
    }

    private static void Release(object? value)
    {
        if (value is null) return;
        try { if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); } catch { }
    }
}

/// <summary>Reverts a set of registry writes by re-applying the opposite write through the same
/// journal-first service. Used where the individual RegistryService revert steps are not exposed
/// directly (ChangeSet keeps them private).</summary>
public sealed class ChangeSetRevertStep : IRevertStep
{
    private readonly Change[] _changes;
    public ChangeSetRevertStep(ChangeSet cs) => _changes = cs.Changes.ToArray();

    public string Description => $"registry ({_changes.Length} value(s))";

    public RevertOutcome Revert()
    {
        var steps = _changes.Select(c => c.Revert).Where(s => s is not null).Select(s => s!).ToArray();
        if (steps.Length == 0) return RevertOutcome.AlreadyRestored;
        var outcomes = steps.Select(s => s.Revert()).ToArray();
        if (outcomes.All(o => o is RevertOutcome.Restored or RevertOutcome.AlreadyRestored))
            return outcomes.Any(o => o == RevertOutcome.Restored) ? RevertOutcome.Restored : RevertOutcome.AlreadyRestored;
        if (outcomes.Any(o => o == RevertOutcome.Conflict)) return RevertOutcome.Conflict;
        return RevertOutcome.Failed;
    }
}

/// <summary>Runs blocking WUA COM installers inside an isolated child worker process spawned by
/// the elevated agent. The agent keeps its own event/cancel loop responsive and can terminate the
/// worker's process tree on cancel, batch deadline or pipe loss — no orphaned in-process COM call.</summary>
public static class OsUpdateWorker
{
    public const string Switch = "--os-update-worker";
    private const int MaxInputBytes = 4 * 1024 * 1024;
    private const long MaxOutputBytes = 32 * 1024 * 1024;

    internal sealed record WorkerInput(string Mode, string Secret,
        BrokerJobs.UpdateSelectionDto[]? Updates, Updates.DriverSelection[]? Drivers);
    private sealed record WorkerEnvelope(string Secret, bool Ok, string? ResultJson, string? Error);

    public sealed record WorkerRunOutcome(bool Ok, string? ResultJson, string? Error, bool Cancelled, bool TimedOut);

    internal static string? WorkerRootOverride { get; set; }

    public static string BuildWorkerArguments(string mode, string inputPath, string inputSha256,
        string outputPath, string secret, int parentPid, string language) =>
        $"\"{Environment.ProcessPath}\" {Switch} --mode {mode} --input \"{inputPath}\" --input-sha256 {inputSha256}" +
        $" --output \"{outputPath}\" --secret {secret} --parent-pid {parentPid} --lang {language}";

    internal static bool VerifyWorkerInputBytes(byte[] bytes, string? expectedSha256Hex, out WorkerInput? input)
    {
        input = null;
        if (bytes.Length == 0 || bytes.Length > MaxInputBytes || expectedSha256Hex is null || expectedSha256Hex.Length != 64)
            return false;
        var actual = Wc.Core.Elevation.BrokerIntegrity.HashHex(bytes);
        if (!AgentHost.ConstantTimeEquals(actual, expectedSha256Hex, ignoreCase: true)) return false;
        try
        {
            input = System.Text.Json.JsonSerializer.Deserialize<WorkerInput>(bytes, BrokerJson.Options);
            return input is { Secret.Length: >= 16 } &&
                   (input.Mode == "wu" && input.Updates is { Length: > 0 and <= 50 } ||
                    input.Mode == "drivers" && input.Drivers is { Length: > 0 and <= 20 });
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    /// <summary>Agent-side runner with bounded timeout and cooperative cancel. Test seam
    /// <paramref name="processStarter"/> allows deterministic tests without spawning a process.</summary>
    internal static WorkerRunOutcome Run(string mode, string[]? updateIds, int[]? updateRevs,
        Updates.DriverSelection[]? drivers, TimeSpan timeout,
        Func<bool>? cancelRequested = null, Func<bool>? deadlineExceeded = null,
        Func<ProcessStartInfo, Process?>? processStarter = null, string? exePath = null)
    {
        if (timeout <= TimeSpan.Zero)
            return new WorkerRunOutcome(false, null, Loc.Tr("Дедлайн пакета уже истёк — запуск worker не выполнялся."), false, true);
        var root = WorkerRootOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OptiBox", "OsUpdateJobs");
        string? runDir = null;
        Process? proc = null;
        try
        {
            SafeFileOps.EnsureSafeDirectory(root);
            if (NativeProcess.IsElevated()) Wc.Core.Journal.JournalMac.HardenAcl(root);
            runDir = Path.Combine(root, "run-" + Guid.NewGuid().ToString("N"));
            SafeFileOps.EnsureSafeDirectory(runDir);
            if (NativeProcess.IsElevated()) Wc.Core.Journal.JournalMac.HardenAcl(runDir);

            var updates = updateIds is null ? null : updateIds.Select((id, i) =>
                new BrokerJobs.UpdateSelectionDto(id, updateRevs?[i] ?? 1)).ToArray();
            var inputObj = new WorkerInput(mode, Wc.Core.Elevation.BrokerIntegrity.NewParentSecret(), updates, drivers);
            var inputBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(inputObj, BrokerJson.Options);
            var inputPath = Path.Combine(runDir, "input.json");
            var outputPath = Path.Combine(runDir, "output.json");
            SafeFileOps.WriteAllBytesNoFollow(inputPath, inputBytes);
            var hash = Wc.Core.Elevation.BrokerIntegrity.HashHex(inputBytes);

            var exe = exePath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return new WorkerRunOutcome(false, null, Loc.Tr("Исполняемый файл для worker обновлений не найден."), false, false);
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            };
            foreach (var a in new[]
            {
                Switch, "--mode", mode, "--input", inputPath, "--input-sha256", hash,
                "--output", outputPath, "--secret", inputObj.Secret,
                "--parent-pid", Environment.ProcessId.ToString(), "--lang", Loc.Code(Loc.Language)
            }) psi.ArgumentList.Add(a);

            var starter = processStarter ?? (start => Process.Start(start));
            proc = starter(psi);
            if (proc is null) return new WorkerRunOutcome(false, null, Loc.Tr("Не удалось запустить worker обновлений."), false, false);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!proc.WaitForExit(200))
            {
                var userCancel = cancelRequested?.Invoke() == true;
                var timedOut = deadlineExceeded?.Invoke() == true || sw.Elapsed >= timeout;
                if (!userCancel && !timedOut) continue;
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(3000); } catch { }
                return userCancel
                    ? new WorkerRunOutcome(false, null, Loc.Tr("Установка обновлений отменена; недоустановленные элементы проверьте в истории Windows Update."), true, false)
                    : new WorkerRunOutcome(false, null, Loc.Tr("Установка обновлений остановлена по таймауту; частичный прогресс проверьте в истории Windows Update."), false, true);
            }

            string? outputJson = null;
            try
            {
                if (File.Exists(outputPath) && !SafeFileOps.IsReparsePoint(outputPath) && new FileInfo(outputPath).Length <= MaxOutputBytes)
                    using (var fs = SafeFileOps.OpenLocalRead(outputPath))
                    using (var reader = new StreamReader(fs, System.Text.Encoding.UTF8)) outputJson = reader.ReadToEnd();
            }
            catch { outputJson = null; }

            var envelope = outputJson is not null
                ? System.Text.Json.JsonSerializer.Deserialize<WorkerEnvelope>(outputJson, BrokerJson.Options) : null;
            if (envelope is null || !AgentHost.ConstantTimeEquals(envelope.Secret, inputObj.Secret))
                return new WorkerRunOutcome(false, null,
                    Loc.Tr($"Worker обновлений завершился без подтверждённого результата (код {proc.ExitCode})."), false, false);
            return new WorkerRunOutcome(envelope.Ok, envelope.ResultJson, envelope.Error, false, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            return new WorkerRunOutcome(false, null, ex.Message, false, false);
        }
        finally
        {
            proc?.Dispose();
            if (runDir is not null)
            {
                try
                {
                    foreach (var name in new[] { "input.json", "output.json" })
                    {
                        var p = Path.Combine(runDir, name);
                        if (File.Exists(p) && !SafeFileOps.IsReparsePoint(p)) File.Delete(p);
                    }
                    if (Directory.Exists(runDir) && !Directory.EnumerateFileSystemEntries(runDir).Any())
                        Directory.Delete(runDir, false);
                }
                catch { }
            }
        }
    }

    /// <summary>Worker entry point (runs on an MTA thread inside a child of the elevated agent).</summary>
    public static int WorkerMain(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i].StartsWith("--", StringComparison.Ordinal)) map[args[i][2..]] = args[i + 1];
        if (!map.TryGetValue("mode", out var mode) || map.TryGetValue("input", out var inputPath) == false ||
            !map.TryGetValue("input-sha256", out var hash) || !map.TryGetValue("output", out var outputPath) ||
            !map.TryGetValue("secret", out var secret) || !map.TryGetValue("parent-pid", out var pidText) ||
            !int.TryParse(pidText, out var parentPid))
            return 2;
        if (!NativeProcess.IsElevated()) return 5;
        var realParent = NativeProcess.GetParentProcessId();
        var selfPath = Environment.ProcessPath;
        var parentImage = realParent is null ? null : NativeProcess.GetImagePath(realParent.Value);
        if (realParent != parentPid || selfPath is null || parentImage is null ||
            !string.Equals(parentImage, selfPath, StringComparison.OrdinalIgnoreCase) ||
            !AgentHost.SameImageFile(selfPath, parentImage) ||
            Platform.SafeFileOps.IsReparsePoint(inputPath))
            return 5;
        WorkerInput req;
        try
        {
            var bytes = SafeFileOps.ReadAllBytesNoFollowLimited(inputPath, MaxInputBytes);
            if (!VerifyWorkerInputBytes(bytes, hash, out var input) || input is null ||
                !AgentHost.ConstantTimeEquals(input.Secret, secret))
                return 4;
            req = input;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 4;
        }

        bool ok;
        string? resultJson = null, error = null;
        try
        {
            if (req.Mode == "wu")
            {
                var selected = req.Updates!.Select(u => new WindowsUpdateSelection(u.UpdateId, u.RevisionNumber)).ToArray();
                var r = WindowsUpdateCenterService.Install(selected);
                ok = r.Ok;
                resultJson = System.Text.Json.JsonSerializer.Serialize(r, BrokerJson.Options);
            }
            else
            {
                var r = Updates.DriverUpdates.Install(req.Drivers!,
                    new Wc.Core.Safety.RestorePointService(), static () => false, static (_, _, _) => { });
                ok = r.Outcomes.All(o => o.Installed || (!o.Stop && !o.Cancelled)) && r.Outcomes.Any(o => o.Installed || req.Drivers!.Length == 0);
                resultJson = System.Text.Json.JsonSerializer.Serialize(r, BrokerJson.Options);
            }
        }
        catch (Exception ex)
        {
            ok = false;
            error = ex.Message;
        }
        var envelopeJson = System.Text.Json.JsonSerializer.Serialize(
            new WorkerEnvelope(req.Secret, ok, resultJson, error), BrokerJson.Options);
        try { SafeFileOps.WriteAllTextNoFollow(outputPath, envelopeJson); }
        catch { return 3; }
        return ok ? 0 : 1;
    }
}
