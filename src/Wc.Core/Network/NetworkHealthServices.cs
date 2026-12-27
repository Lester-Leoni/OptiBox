using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wc.Core.Changes;
using Wc.Core.Journal;
using Wc.Core.Platform;

namespace Wc.Core.Network;

public sealed record DohPreset(string Id, string Title, string[] Servers, string Template);

public sealed record DohEntry(string Server, string Template);

/// <summary>W15: DNS-over-HTTPS presets through the documented Windows 11 cmdlets
/// (Add/Set/Remove-DnsClientDohServerAddress). Only known templates from the closed preset list
/// are used; the change is journaled and revert restores the prior DoH entries.</summary>
public static class DohService
{
    public static readonly IReadOnlyList<DohPreset> Presets =
    [
        new("cloudflare", "Cloudflare (1.1.1.1)", ["1.1.1.1", "1.0.0.1"], "https://cloudflare-dns.com/dns-query"),
        new("google", "Google (8.8.8.8)", ["8.8.8.8", "8.8.4.4"], "https://dns.google/dns-query"),
        new("quad9", "Quad9 (9.9.9.9)", ["9.9.9.9", "149.112.112.112"], "https://dns.quad9.net/dns-query"),
    ];

    private static readonly Regex SafeTemplate = new(@"^https://[A-Za-z0-9.\-]+(/[A-Za-z0-9._~\-/]*)?$", RegexOptions.CultureInvariant);

    public static DohPreset? FindPreset(string? id) =>
        Presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public static bool IsSupported() => OsBuild.Current() >= 22000;

    public static IReadOnlyList<DohEntry> ReadCurrent()
    {
        if (!IsSupported()) return [];
        var json = Systems.PowerShellProbe.RunJson(
            "Get-DnsClientDohServerAddress | Select-Object ServerAddress,DohTemplate | ConvertTo-Json -Compress", 20_000);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var rows = new List<DohEntry>();
            void Add(JsonElement e)
            {
                var server = e.TryGetProperty("ServerAddress", out var s) ? s.GetString() ?? "" : "";
                var tpl = e.TryGetProperty("DohTemplate", out var t) ? t.GetString() ?? "" : "";
                if (server.Length > 0) rows.Add(new DohEntry(server, tpl));
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in doc.RootElement.EnumerateArray()) Add(item);
            else if (doc.RootElement.ValueKind == JsonValueKind.Object) Add(doc.RootElement);
            return rows;
        }
        catch (JsonException) { return []; }
    }

    public static Change Apply(IJournalSink? journal, string presetId)
    {
        var preset = FindPreset(presetId)
            ?? throw new InvalidOperationException(Loc.Tr($"Неизвестный DoH-профиль: {presetId}"));
        if (!IsSupported())
            return new Change(ChangeKind.NotApplicable, "doh:" + preset.Id,
                Loc.Tr("DNS-over-HTTPS через эти параметры поддерживается только в Windows 11 (сборка 22000+)."), null);
        if (!SafeTemplate.IsMatch(preset.Template))
            throw new InvalidOperationException(Loc.Tr("Шаблон DoH не прошёл проверку."));

        var before = ReadCurrent();
        var already = preset.Servers.All(s => before.Any(b => string.Equals(b.Server, s, StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.Template, preset.Template, StringComparison.OrdinalIgnoreCase)));
        if (already)
            return new Change(ChangeKind.Skip, "doh:" + preset.Id, Loc.Tr("DoH-профиль уже настроен."), null);

        var after = before.ToList();
        foreach (var server in preset.Servers)
        {
            after.RemoveAll(a => string.Equals(a.Server, server, StringComparison.OrdinalIgnoreCase));
            after.Add(new DohEntry(server, preset.Template));
        }
        var entryId = journal?.RecordPending("doh", "doh:" + preset.Id, JsonSerializer.Serialize(before),
            $"doh {preset.Id}", JsonSerializer.Serialize(after));
        var script = new System.Text.StringBuilder();
        foreach (var server in preset.Servers)
        {
            script.Append($"try {{ Add-DnsClientDohServerAddress -ServerAddress '{server}' -DohTemplate '{preset.Template}' ")
                .Append("-AutoUpgrade $true -AllowFallbackToUdp $false -ErrorAction Stop | Out-Null } ")
                .Append($"catch {{ Set-DnsClientDohServerAddress -ServerAddress '{server}' -DohTemplate '{preset.Template}' ")
                .Append("-AutoUpgrade $true -AllowFallbackToUdp $false -ErrorAction SilentlyContinue | Out-Null }}; ");
        }
        script.Append("'ok'");
        var applied = Systems.PowerShellProbe.RunJson(script.ToString(), 30_000);
        var live = ReadCurrent();
        var ok = preset.Servers.All(s => live.Any(b => string.Equals(b.Server, s, StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.Template, preset.Template, StringComparison.OrdinalIgnoreCase)));
        if (!ok)
        {
            if (!Equivalent(live, before))
            {
                if (entryId is not null) journal?.Complete(entryId, JsonSerializer.Serialize(live), "Applied");
                return new Change(ChangeKind.Change, "doh:" + preset.Id,
                    Loc.Tr("DoH применён частично — изменённое состояние сохранено в журнале и доступно для отката."),
                    new DohRevertStep(before.ToArray(), live.ToArray()), isError: true);
            }
            if (entryId is not null) journal?.Complete(entryId, null, "Refused");
            return new Change(ChangeKind.Refused, "doh:" + preset.Id,
                Loc.Tr("Windows не подтвердила настройку DoH (возможно, требуется Windows 11 22H2+ и права администратора)."), null, isError: true);
        }
        if (entryId is not null) journal?.Complete(entryId, JsonSerializer.Serialize(live), "Applied");
        return new Change(ChangeKind.Change, "doh:" + preset.Id,
            Loc.Tr($"DoH включён: {preset.Title}. DNS-серверы адаптера должны указывать на этот профиль (раздел DNS)."),
            new DohRevertStep(before.ToArray(), live.ToArray()));
    }

    internal static bool IsManagedEntry(DohEntry entry) =>
        System.Net.IPAddress.TryParse(entry.Server, out _) &&
        SafeTemplate.IsMatch(entry.Template ?? "") &&
        Presets.Any(p => p.Servers.Any(s => string.Equals(s, entry.Server, StringComparison.OrdinalIgnoreCase))
                          && string.Equals(p.Template, entry.Template, StringComparison.OrdinalIgnoreCase));

    private static bool Equivalent(IReadOnlyList<DohEntry> a, IReadOnlyList<DohEntry> b) =>
        a.Count == b.Count && a.All(x => b.Any(y => string.Equals(x.Server, y.Server, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Template, y.Template, StringComparison.OrdinalIgnoreCase)));

    public static Change Clear(IJournalSink? journal) =>
        ClearCore(journal, ReadCurrent, script => Systems.PowerShellProbe.RunJson(script, 30_000));

    internal static Change ClearCore(IJournalSink? journal, Func<IReadOnlyList<DohEntry>> readCurrent,
        Func<string, string?> runScript)
    {
        if (!IsSupported())
            return new Change(ChangeKind.NotApplicable, "doh:clear", Loc.Tr("DoH поддерживается только в Windows 11."), null);
        var before = readCurrent();
        // Only remove preset profiles OptiBox itself manages — never touch custom user DoH servers.
        var managed = before.Where(IsManagedEntry).ToArray();
        if (managed.Length == 0)
            return new Change(ChangeKind.Skip, "doh:clear", Loc.Tr("DoH-профили, созданные OptiBox, уже отсутствуют (чужие записи не затрагиваются)."), null);
        var entryId = journal?.RecordPending("doh", "doh:clear", JsonSerializer.Serialize(before), "doh clear", JsonSerializer.Serialize(before.Where(b => !managed.Contains(b)).ToArray()));
        var script = new System.Text.StringBuilder();
        foreach (var entry in managed)
            script.Append($"Remove-DnsClientDohServerAddress -ServerAddress '{entry.Server}' -Confirm:$false -ErrorAction SilentlyContinue | Out-Null; ");
        script.Append("'ok'");
        runScript(script.ToString());
        var live = readCurrent();
        var leftManaged = live.Where(IsManagedEntry).ToArray();
        if (leftManaged.Length > 0)
        {
            if (!Equivalent(live, before))
            {
                if (entryId is not null) journal?.Complete(entryId, JsonSerializer.Serialize(live), "Applied");
                return new Change(ChangeKind.Change, "doh:clear", Loc.Tr("Удалены только часть DoH-записей OptiBox — фактическое состояние сохранено для отката."),
                    new DohRevertStep(before.ToArray(), live.ToArray()), isError: true);
            }
            if (entryId is not null) journal?.Complete(entryId, null, "Refused");
            return new Change(ChangeKind.Refused, "doh:clear", Loc.Tr("Не удалось удалить DoH-профили OptiBox."), null, isError: true);
        }
        if (entryId is not null) journal?.Complete(entryId, JsonSerializer.Serialize(live), "Applied");
        return new Change(ChangeKind.Change, "doh:clear", Loc.Tr("DoH-профили OptiBox удалены (сторонние DoH-записи сохранены)."),
            new DohRevertStep(before.ToArray(), live.ToArray()));
    }
}

public sealed class DohRevertStep : IRevertStep
{
    private readonly DohEntry[] _before;
    private readonly DohEntry[] _after;
    public DohRevertStep(DohEntry[] before, DohEntry[] after) { _before = before; _after = after; }

    public string Description => $"DoH ({_before.Length} -> {_after.Length})";

    public RevertOutcome Revert()
    {
        var live = DohService.ReadCurrent();
        if (Same(live, _before)) return RevertOutcome.AlreadyRestored;
        if (!Same(live, _after)) return RevertOutcome.Conflict;
        var script = new System.Text.StringBuilder();
        // Remove only servers that were added or changed by this operation; pre-existing
        // entries present identically in _before are never needlessly deleted and recreated.
        foreach (var a in _after.Where(x => !SameEntryIn(x, _before)))
            if (System.Net.IPAddress.TryParse(a.Server, out _))
                script.Append($"Remove-DnsClientDohServerAddress -ServerAddress '{a.Server}' -Confirm:$false -ErrorAction SilentlyContinue | Out-Null; ");
        foreach (var b in _before.Where(x => Safe(x.Template) && System.Net.IPAddress.TryParse(x.Server, out _)))
            script.Append($"try {{ Add-DnsClientDohServerAddress -ServerAddress '{b.Server}' -DohTemplate '{b.Template}' -AutoUpgrade $true -AllowFallbackToUdp $false -ErrorAction Stop | Out-Null }} catch {{}}; ");
        script.Append("'ok'");
        Systems.PowerShellProbe.RunJson(script.ToString(), 30_000);
        return Same(DohService.ReadCurrent(), _before) ? RevertOutcome.Restored : RevertOutcome.Failed;
    }

    private static bool Safe(string? template) =>
        !string.IsNullOrWhiteSpace(template) && template.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        && !template.Contains('\'') && !template.Contains('"');

    private static bool SameEntryIn(DohEntry entry, IReadOnlyList<DohEntry> list) =>
        list.Any(y => string.Equals(y.Server, entry.Server, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(y.Template, entry.Template, StringComparison.OrdinalIgnoreCase));

    private static bool Same(IReadOnlyList<DohEntry> a, IReadOnlyList<DohEntry> b) =>
        a.Count == b.Count && a.All(x => b.Any(y => string.Equals(x.Server, y.Server, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Template, y.Template, StringComparison.OrdinalIgnoreCase)));
}

public sealed record NetAdapterRow(string Name, string Description, string Status, string Ipv4, string Gateway, string Dns, int Mtu);
public sealed record TcpConnectionRow(string Local, string Remote, string State);

/// <summary>W15: read-only network diagnostics; resetting the network stack is a separate,
/// explicitly confirmed operation that requires a reboot.</summary>
public static class NetworkDiagnosticsService
{
    public static IReadOnlyList<NetAdapterRow> ReadAdapters()
    {
        var rows = new List<NetAdapterRow>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                var v4 = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString()).ToArray();
                var gw = props.GatewayAddresses.Select(g => g.Address.ToString()).ToArray();
                var dns = props.DnsAddresses.Where(d => d.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    .Select(d => d.ToString()).ToArray();
                var mtu = 0;
                try { mtu = props.GetIPv4Properties()?.Mtu ?? 0; } catch { }
                rows.Add(new NetAdapterRow(nic.Name, nic.Description, nic.OperationalStatus.ToString(),
                    string.Join(", ", v4), string.Join(", ", gw), string.Join(", ", dns), mtu));
            }
        }
        catch { /* return what was collected */ }
        return rows;
    }

    public static IReadOnlyList<TcpConnectionRow> ReadTcpConnections(int max = 60)
    {
        var rows = new List<TcpConnectionRow>();
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            foreach (var c in props.GetActiveTcpConnections().Take(Math.Clamp(max, 1, 500)))
                rows.Add(new TcpConnectionRow($"{c.LocalEndPoint.Address}:{c.LocalEndPoint.Port}",
                    $"{c.RemoteEndPoint.Address}:{c.RemoteEndPoint.Port}", c.State.ToString()));
        }
        catch { /* ignore */ }
        return rows;
    }

    /// <summary>W15: renew the DHCP lease of one named adapter (ipconfig /renew "name").
    /// The name must match an adapter reported by <see cref="ReadAdapters"/>.</summary>
    public static (bool Ok, string Detail) RenewDhcp(string adapterName)
    {
        var adapter = ReadAdapters().FirstOrDefault(a => string.Equals(a.Name, adapterName, StringComparison.OrdinalIgnoreCase));
        if (adapter is null)
            return (false, Loc.Tr("Сетевой адаптер не найден."));
        var exe = Path.Combine(Environment.SystemDirectory, "ipconfig.exe");
        if (!File.Exists(exe)) return (false, Loc.Tr("ipconfig.exe не найден."));
        var result = ProcessProbe.RunWithExit(exe, ["/renew", adapter.Name], 60_000);
        return result is { ExitCode: 0 }
            ? (true, Loc.Tr($"DHCP-аренда адаптера «{adapter.Name}» обновлена."))
            : (false, Loc.Tr($"ipconfig не обновил DHCP-аренду адаптера «{adapter.Name}»."));
    }

    public static (bool Ok, bool RebootRequired, string Detail) ResetStack()
    {
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        if (!File.Exists(netsh)) return (false, false, Loc.Tr("netsh.exe не найден."));
        var winsock = ProcessProbe.RunWithExit(netsh, ["winsock", "reset"], 60_000);
        var ip = ProcessProbe.RunWithExit(netsh, ["int", "ip", "reset"], 60_000);
        var ok = winsock is { ExitCode: 0 } && ip is { ExitCode: 0 };
        // If either netsh command actually ran (even partially), Winsock/IP reset may already
        // have modified state and reboot is still recommended/required.
        var rebootRequired = winsock is not null || ip is not null;
        var detail = ok
            ? Loc.Tr("Стек TCP/IP и Winsock сброшены. Требуется перезагрузка Windows; параметры DNS адаптеров могли сброситься.")
            : Loc.Tr($"Сброс сети выполнен не полностью (код winsock: {winsock?.ExitCode.ToString() ?? "timeout"}, код ip: {ip?.ExitCode.ToString() ?? "timeout"}) — проверьте адаптеры; если команды уже запускались, потребуется перезагрузка.");
        return (ok, rebootRequired, detail);
    }
}

public sealed record HardwareHealthSnapshot(bool? SmartPredictFailure, string SmartDetail,
    double? TemperatureCelsius, string TemperatureDetail, string[] Disks, string[] DiskActivity);

/// <summary>W15: best-effort hardware health. Every field is nullable: when a sensor or the
/// SMART provider is unavailable the UI shows "н/д" instead of inventing a value.</summary>
public static class HardwareHealthService
{
    public static HardwareHealthSnapshot Read()
    {
        // One PowerShell process instead of four sequential cold starts (each up to 15 s).
        const string script = """
            $smart = @(Get-CimInstance -Namespace root\wmi -ClassName MSStorageDriver_FailurePredictStatus -ErrorAction SilentlyContinue | Select-Object InstanceName,PredictFailure,Reason)
            $temp = @(Get-CimInstance -Namespace root\wmi -ClassName MSAcpi_ThermalZoneTemperature -ErrorAction SilentlyContinue | Select-Object -First 1 CurrentTemperature)
            $disks = @(Get-CimInstance Win32_DiskDrive -ErrorAction SilentlyContinue | Select-Object Model,Status,Size)
            $act = @(Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq '_Total' } | Select-Object -First 1 PercentDiskTime,DiskReadBytesPersec,DiskWriteBytesPersec)
            $result = [ordered]@{ Smart=$smart; Temp=$temp; Disks=$disks; Activity=$act }
            ConvertTo-Json -InputObject $result -Depth 4 -Compress
            """;
        var json = Systems.PowerShellProbe.RunJson(script, 35_000);
        return ParseHardwareHealthJson(json);
    }

    internal static HardwareHealthSnapshot ParseHardwareHealthJson(string? json)
    {
        bool? smart = null;
        var smartDetail = Loc.Tr("SMART-статус недоступен (провайдер WMI не вернул данные).");
        double? temp = null;
        var tempDetail = Loc.Tr("Датчик температуры недоступен.");
        var disks = new List<string>();
        var activity = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return new HardwareHealthSnapshot(smart, smartDetail, temp, tempDetail, [], []);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new HardwareHealthSnapshot(smart, smartDetail, temp, tempDetail, [], []);

            static IEnumerable<JsonElement> Items(JsonElement parent, string name)
            {
                if (!parent.TryGetProperty(name, out var v)) yield break;
                if (v.ValueKind == JsonValueKind.Array) foreach (var x in v.EnumerateArray()) yield return x;
                else if (v.ValueKind == JsonValueKind.Object) yield return v;
            }

            var smartItems = Items(root, "Smart").ToList();
            if (smartItems.Count > 0)
            {
                var failing = smartItems.Any(i => i.TryGetProperty("PredictFailure", out var p) && p.ValueKind == JsonValueKind.True);
                smart = failing;
                smartDetail = failing
                    ? Loc.Tr("SMART сообщает о предсказании отказа диска — сделайте резервную копию.")
                    : Loc.Tr("SMART: признаков скорого отказа не обнаружено.");
            }
            foreach (var tObj in Items(root, "Temp").Take(1))
                if (tObj.TryGetProperty("CurrentTemperature", out var t) && t.TryGetDouble(out var raw) && raw > 0)
                {
                    temp = Math.Round(raw / 10.0 - 273.15, 1);
                    tempDetail = Loc.Tr("Температура термозоны ACPI (может отличаться от датчика ЦП/ГП).");
                }
            foreach (var i in Items(root, "Disks"))
            {
                var model = i.TryGetProperty("Model", out var m) ? m.GetString() ?? "" : "";
                var status = i.TryGetProperty("Status", out var s) ? s.GetString() ?? "" : "";
                var size = i.TryGetProperty("Size", out var z) && z.TryGetInt64(out var bytes) ? ByteSize.Format(bytes) : "";
                disks.Add($"{model} — {status} ({size})");
            }
            foreach (var rootAct in Items(root, "Activity").Take(1))
                if (rootAct.TryGetProperty("PercentDiskTime", out var pct) && pct.TryGetDouble(out var busy))
                {
                    double read = rootAct.TryGetProperty("DiskReadBytesPersec", out var r) && r.TryGetDouble(out var rv) ? rv : 0;
                    double write = rootAct.TryGetProperty("DiskWriteBytesPersec", out var w) && w.TryGetDouble(out var wv) ? wv : 0;
                    activity.Add(Loc.Tr($"Активность диска: {Math.Clamp(busy, 0, 100):F0}% · чтение {ByteSize.Format((long)read)}/с · запись {ByteSize.Format((long)write)}/с."));
                }
            return new HardwareHealthSnapshot(smart, smartDetail, temp, tempDetail, disks.ToArray(), activity.ToArray());
        }
        catch (JsonException)
        {
            return new HardwareHealthSnapshot(null, smartDetail, null, tempDetail, [], []);
        }
    }
}
