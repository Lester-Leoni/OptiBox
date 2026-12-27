using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Win32;
using Wc.Core.Changes;
using Wc.Core.Journal;
using Wc.Core.Primitives;

namespace Wc.Core.Network;

public sealed record DnsPreset(string Id, string Title, string[] V4, string[] V6);

public sealed record DnsAdapterInfo(
    string InterfaceId,
    string Name,
    string Description,
    string[] ConfiguredV4,
    string[] ConfiguredV6,
    string[] LiveDns);

public sealed record DnsOpData(
    string InterfaceId,
    string AdapterName,
    string PresetId,
    string[] BeforeV4,
    string[] BeforeV6,
    string[] AfterV4,
    string[] AfterV6);

public sealed record PingOutcome(bool Ok, string Host, string ResolvedIp, long RoundtripMs, string Status);

/// <summary>Safe network DNS preset switcher (with journal revert via netsh ArgumentList) and read-only ping.</summary>
public static class DnsService
{
    public static readonly IReadOnlyList<DnsPreset> Presets =
    [
        new("auto", "Автоматически (DHCP)", [], []),
        new("cloudflare", "Cloudflare (1.1.1.1)", ["1.1.1.1", "1.0.0.1"], ["2606:4700:4700::1111", "2606:4700:4700::1001"]),
        new("google", "Google (8.8.8.8)", ["8.8.8.8", "8.8.4.4"], ["2001:4860:4860::8888", "2001:4860:4860::8844"]),
        new("quad9", "Quad9 (9.9.9.9)", ["9.9.9.9", "149.112.112.112"], ["2620:fe::fe", "2620:fe::9"]),
        new("adguard", "AdGuard DNS (94.140.14.14)", ["94.140.14.14", "94.140.15.15"], ["2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff"]),
        new("opendns", "OpenDNS (208.67.222.222)", ["208.67.222.222", "208.67.220.220"], ["2620:119:35::35", "2620:119:53::53"]),
    ];

    public static DnsPreset? FindPreset(string? id) =>
        Presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<DnsAdapterInfo> ListAdapters()
    {
        var list = new List<DnsAdapterInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                    or NetworkInterfaceType.GigabitEthernet)) continue;
                var props = nic.GetIPProperties();
                if (!props.GatewayAddresses.Any()) continue;

                var id = nic.Id;
                var (cfgV4, cfgV6) = ReadConfiguredDns(id);
                var live = props.DnsAddresses
                    .Where(ip => ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    .Select(ip => ip.ToString())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                list.Add(new DnsAdapterInfo(id, nic.Name, nic.Description, cfgV4, cfgV6, live));
            }
        }
        catch { /* return whatever was collected */ }
        return list.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static (string[] V4, string[] V6) ReadConfiguredDns(string interfaceId)
    {
        if (!Guid.TryParse(interfaceId, out var guid)) return ([], []);
        var g = guid.ToString("B");
        var v4 = ReadNameServer($@"HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{g}");
        var v6 = ReadNameServer($@"HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{g}");
        return (v4, v6);
    }

    private static string[] ReadNameServer(string regPath)
    {
        var val = RegistryService.ReadValue(regPath, "NameServer");
        if (val is not { Existed: true, Raw: string raw } || string.IsNullOrWhiteSpace(raw))
            return [];
        return raw.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static Change Apply(IJournalSink? journal, string interfaceId, string presetId) =>
        ApplyCore(journal, interfaceId, presetId, ListAdapters, ApplyViaNetsh, ReadConfiguredDns);

    internal static Change ApplyCore(
        IJournalSink? journal,
        string interfaceId,
        string presetId,
        Func<IReadOnlyList<DnsAdapterInfo>> listAdapters,
        Func<string, string[], string[], (bool Ok, string Detail)> applySystemDns,
        Func<string, (string[] V4, string[] V6)> readConfigured)
    {
        var preset = FindPreset(presetId)
            ?? throw new InvalidOperationException(Loc.Tr($"Неизвестный DNS-профиль: {presetId}"));
        if (!Guid.TryParse(interfaceId, out _))
            throw new InvalidOperationException(Loc.Tr("Некорректный идентификатор сетевого адаптера."));

        var adapter = listAdapters().FirstOrDefault(a => string.Equals(a.InterfaceId, interfaceId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(Loc.Tr("Сетевой адаптер не найден или отключён."));

        var target = $"dns:{adapter.Name} ({adapter.InterfaceId})";
        var (beforeV4, beforeV6) = readConfigured(adapter.InterfaceId);
        if (beforeV4.SequenceEqual(preset.V4, StringComparer.OrdinalIgnoreCase)
            && beforeV6.SequenceEqual(preset.V6, StringComparer.OrdinalIgnoreCase))
        {
            return new Change(ChangeKind.Skip, target, Loc.Tr("DNS уже соответствует выбранному профилю"), null);
        }

        var beforeData = new DnsOpData(adapter.InterfaceId, adapter.Name, preset.Id, beforeV4, beforeV6, preset.V4, preset.V6);
        var afterData = new DnsOpData(adapter.InterfaceId, adapter.Name, preset.Id, beforeV4, beforeV6, preset.V4, preset.V6);
        var beforeJson = JsonSerializer.Serialize(beforeData);
        var afterJson = JsonSerializer.Serialize(afterData);
        var entryId = journal?.RecordPending("dns", target, beforeJson, $"dns {preset.Id}", afterJson);

        var (ok, detail) = applySystemDns(adapter.Name, preset.V4, preset.V6);
        var (liveV4, liveV6) = readConfigured(adapter.InterfaceId);
        var v4Ok = liveV4.SequenceEqual(preset.V4, StringComparer.OrdinalIgnoreCase);
        var v6Ok = liveV6.SequenceEqual(preset.V6, StringComparer.OrdinalIgnoreCase);
        var changed = !liveV4.SequenceEqual(beforeV4, StringComparer.OrdinalIgnoreCase)
            || !liveV6.SequenceEqual(beforeV6, StringComparer.OrdinalIgnoreCase);
        afterData = afterData with { AfterV4 = liveV4, AfterV6 = liveV6 };

        if (!ok)
        {
            if (changed)
            {
                // A partial netsh failure (e.g. primary set, secondary rejected) must stay
                // reversible: journal the ACTUAL after-state and return a partial Change.
                journal?.Complete(entryId ?? "", JsonSerializer.Serialize(afterData), "Applied");
                return new Change(ChangeKind.Change, target,
                    Loc.Tr($"DNS применён частично: {detail}"), new DnsRevertStep(beforeData, afterData), isError: true);
            }
            journal?.Complete(entryId ?? "", null, "Refused");
            return new Change(ChangeKind.Refused, target, detail, null, isError: true);
        }

        if (!v4Ok || !v6Ok)
        {
            journal?.Complete(entryId ?? "", JsonSerializer.Serialize(afterData), "Applied");
            var missing = (v4Ok ? "" : Loc.Tr("IPv4 не подтверждён; ")) + (v6Ok ? "" : Loc.Tr("IPv6 не подтверждён; "));
            var partialDetail = Loc.Tr($"DNS применён частично: {missing.Trim()}") +
                (string.IsNullOrWhiteSpace(detail) ? "" : " " + detail);
            return new Change(ChangeKind.Change, target, partialDetail,
                new DnsRevertStep(beforeData, afterData), isError: true);
        }

        journal?.Complete(entryId ?? "", JsonSerializer.Serialize(afterData), "Applied");
        return new Change(ChangeKind.Change, target, Loc.Tr($"установлен DNS: {preset.Title}"),
            new DnsRevertStep(beforeData, afterData));
    }

    internal static (bool Ok, string Detail) ApplyViaNetsh(string adapterName, string[] v4, string[] v6)
    {
        if (string.IsNullOrWhiteSpace(adapterName) || adapterName.Any(c => char.IsControl(c)))
            return (false, Loc.Tr("Недопустимое имя сетевого адаптера."));

        var r4 = ApplyFamily("ipv4", adapterName, v4);
        if (!r4.Ok) return r4;

        // IPv6 stack might be disabled on some adapters; do not fail IPv4 switch if IPv6 netsh reports unsupported.
        var r6 = ApplyFamily("ipv6", adapterName, v6);
        _ = RunTool(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"), ["/flushdns"]);
        if (!r6.Ok && v6.Length > 0)
            return (true, $"IPv4 OK; IPv6: {r6.Detail}");
        return (true, "OK");
    }

    private static (bool Ok, string Detail) ApplyFamily(string family, string adapterName, string[] servers)
    {
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        if (servers.Length == 0)
        {
            var r = RunTool(netsh, ["interface", family, "set", "dnsservers", $"name={adapterName}", "source=dhcp"]);
            return (r.ExitCode == 0, r.Output);
        }

        var primary = RunTool(netsh, ["interface", family, "set", "dnsservers", $"name={adapterName}", "source=static", $"address={servers[0]}", "register=primary", "validate=no"]);
        if (primary.ExitCode != 0)
            return (false, string.IsNullOrWhiteSpace(primary.Output) ? $"netsh exit {primary.ExitCode}" : primary.Output);

        for (var i = 1; i < servers.Length; i++)
        {
            var sec = RunTool(netsh, ["interface", family, "add", "dnsservers", $"name={adapterName}", $"address={servers[i]}", $"index={i + 1}", "validate=no"]);
            if (sec.ExitCode != 0)
                return (false, string.IsNullOrWhiteSpace(sec.Output) ? $"netsh exit {sec.ExitCode}" : sec.Output);
        }
        return (true, "OK");
    }

    private static (int ExitCode, string Output) RunTool(string exe, string[] args)
    {
        var res = Platform.ProcessProbe.RunWithExit(exe, args, 15_000);
        return res ?? (-1, Loc.Tr("превышено время ожидания"));
    }

    public static async Task<PingOutcome> PingHostAsync(string host, int timeoutMs = 2000)
    {
        var trimmed = (host ?? "").Trim();
        if (trimmed.Length is 0 or > 253 || Uri.CheckHostName(trimmed) == UriHostNameType.Unknown)
            return new PingOutcome(false, trimmed, "", 0, Loc.Tr("Некорректный адрес или домен."));

        try
        {
            var addrs = await Dns.GetHostAddressesAsync(trimmed);
            var ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
            if (ip is null)
                return new PingOutcome(false, trimmed, "", 0, Loc.Tr("Адрес не найден."));

            using var ping = new Ping();
            var reply = await ping.SendPingAsync(ip, timeoutMs);
            return new PingOutcome(
                reply.Status == IPStatus.Success,
                trimmed,
                ip.ToString(),
                reply.Status == IPStatus.Success ? reply.RoundtripTime : 0,
                reply.Status == IPStatus.Success ? Loc.Tr("Доступен") : reply.Status.ToString());
        }
        catch (Exception ex) when (ex is SocketException or PingException or ArgumentException)
        {
            return new PingOutcome(false, trimmed, "", 0, ex.Message);
        }
    }
}

public sealed class DnsRevertStep : IRevertStep
{
    private readonly DnsOpData _before;
    private readonly DnsOpData _after;
    private readonly Func<string, (string[] V4, string[] V6)> _readConfigured;
    private readonly Func<string, string[], string[], (bool Ok, string Detail)> _applySystemDns;

    public DnsRevertStep(DnsOpData before, DnsOpData after)
        : this(before, after, DnsService.ReadConfiguredDns, DnsService.ApplyViaNetsh) { }

    internal DnsRevertStep(DnsOpData before, DnsOpData after,
        Func<string, (string[] V4, string[] V6)> readConfigured,
        Func<string, string[], string[], (bool Ok, string Detail)> applySystemDns)
    {
        _before = before;
        _after = after;
        _readConfigured = readConfigured;
        _applySystemDns = applySystemDns;
    }

    public string Description => $"DNS {_before.AdapterName}: [{string.Join(", ", _before.BeforeV4)}]";

    public RevertOutcome Revert()
    {
        var (liveV4, liveV6) = _readConfigured(_before.InterfaceId);
        if (liveV4.SequenceEqual(_before.BeforeV4, StringComparer.OrdinalIgnoreCase)
            && liveV6.SequenceEqual(_before.BeforeV6, StringComparer.OrdinalIgnoreCase))
            return RevertOutcome.AlreadyRestored;

        if (!liveV4.SequenceEqual(_after.AfterV4, StringComparer.OrdinalIgnoreCase)
            || !liveV6.SequenceEqual(_after.AfterV6, StringComparer.OrdinalIgnoreCase))
            return RevertOutcome.Conflict;

        var (ok, _) = _applySystemDns(_before.AdapterName, _before.BeforeV4, _before.BeforeV6);
        if (!ok) return RevertOutcome.Failed;

        var (verifyV4, verifyV6) = _readConfigured(_before.InterfaceId);
        return verifyV4.SequenceEqual(_before.BeforeV4, StringComparer.OrdinalIgnoreCase)
            && verifyV6.SequenceEqual(_before.BeforeV6, StringComparer.OrdinalIgnoreCase)
            ? RevertOutcome.Restored
            : RevertOutcome.Failed;
    }
}
