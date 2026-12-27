using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using Wc.Core.Catalog;
using Wc.Core.Customize;
using Wc.Core.Platform;

namespace Wc.Core.Systems;

// ---------------- F1: Transparent change preview ----------------

public sealed record ChangePreviewRow(string OpType, string Target, string Action, string Scope);

/// <summary>F1: read-only, human-readable preview of every registry key, service, scheduled task
/// or AppX package that a privacy entry or customization tweak will touch before applying.</summary>
public static class PrivacyChangePreview
{
    public static IReadOnlyList<ChangePreviewRow> ForCatalogEntry(CatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var rows = new List<ChangePreviewRow>();
        foreach (var op in entry.Payload ?? [])
        {
            var type = (op.Op ?? "").Trim().ToLowerInvariant();
            switch (type)
            {
                case "registry":
                    var target = string.IsNullOrEmpty(op.Name) ? op.Path ?? "" : $"{op.Path}\\{op.Name}";
                    var action = op.Remove
                        ? Loc.Tr("удалить значение")
                        : $"{op.Type ?? "REG"} = {op.Value ?? ""}";
                    rows.Add(new ChangePreviewRow("registry", target, action, op.Path?.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) == true ? "HKLM" : "HKCU"));
                    break;
                case "service":
                    rows.Add(new ChangePreviewRow("service", op.Name ?? "", $"startup -> {op.Startup ?? ""}", "OS"));
                    break;
                case "task":
                    rows.Add(new ChangePreviewRow("task", op.Path ?? "", string.Equals(op.State, "disabled", StringComparison.OrdinalIgnoreCase) ? Loc.Tr("отключить") : Loc.Tr("включить"), "TaskScheduler"));
                    break;
                case "appx":
                    rows.Add(new ChangePreviewRow("appx", op.Package ?? "", Loc.Tr("удалить пакет AppX"), "AppX"));
                    break;
                default:
                    rows.Add(new ChangePreviewRow(type, op.Path ?? op.Name ?? op.Package ?? "", op.Startup ?? op.Value ?? "", "OS"));
                    break;
            }
        }
        return rows;
    }

    public static string FormatAsText(CatalogEntry entry)
    {
        var rows = ForCatalogEntry(entry);
        if (rows.Count == 0) return Loc.Tr("Нет запланированных операций.");
        return string.Join(Environment.NewLine,
            rows.Select(r => $"[{r.OpType}] {r.Target}  →  {r.Action} ({r.Scope})"));
    }

    public static IReadOnlyList<ChangePreviewRow> ForCustomizeTweak(string tweakId, bool enable)
    {
        var def = CustomizeService.Find(tweakId);
        if (def is null) return [];
        return [new ChangePreviewRow("customize", def.Id,
            enable ? Loc.Tr("включить") + ": " + Loc.Tr(def.Title) : Loc.Tr("выключить") + ": " + Loc.Tr(def.Title),
            Loc.Tr(def.Group))];
    }
}

// ---------------- F12: Read-only OS / network hardening probe ----------------

public sealed record OsHardeningStatus(
    bool? LlmnrDisabled,
    bool? Smb1Enabled,
    bool? RdpDisabled,
    bool? RemoteAssistanceDisabled,
    bool? FirewallDomainEnabled,
    bool? FirewallPrivateEnabled,
    bool? FirewallPublicEnabled,
    string? Note);

/// <summary>F12: strictly read-only inspection of common Windows network hardening flags.
/// Nullable booleans never disguise access errors as "secure" or "disabled".</summary>
public static class OsHardeningProbe
{
    public static OsHardeningStatus Read()
    {
        var llmnr = ReadDword(@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast") is int m ? m == 0 : (bool?)null;
        var rdp = ReadDword(@"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections") is int r ? r != 0 : (bool?)null;
        var ra = ReadDword(@"SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowToGetHelp") is int a ? a == 0 : (bool?)null;
        var fw = FirewallAuditService.ReadProfiles();
        bool? smb1 = ReadSmb1();
        return new OsHardeningStatus(
            llmnr,
            smb1,
            rdp,
            ra,
            fw.DomainEnabled,
            fw.PrivateEnabled,
            fw.PublicEnabled,
            fw.Error);
    }

    private static int? ReadDword(string subKey, string valueName)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(subKey);
            return key?.GetValue(valueName) is int v ? v : null;
        }
        catch { return null; }
    }

    private static bool? ReadSmb1()
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters");
            if (key?.GetValue("SMB1") is int v) return v != 0;
            return null;
        }
        catch { return null; }
    }
}

// ---------------- F17: Read-only Windows Firewall profile audit ----------------

public sealed record FirewallProfileSnapshot(
    bool? DomainEnabled,
    bool? PrivateEnabled,
    bool? PublicEnabled,
    int? OutboundBlockRules,
    string? Error);

public static class FirewallAuditService
{
    private const string Script = """
        $err = $null
        $profiles = @()
        $outBlock = $null
        try {
          $profiles = @(Get-NetFirewallProfile -ErrorAction Stop | Select-Object Name, Enabled)
          $outBlock = @(Get-NetFirewallRule -Direction Outbound -Action Block -Enabled True -ErrorAction SilentlyContinue).Count
        } catch { $err = $_.Exception.Message }
        ConvertTo-Json -InputObject ([pscustomobject]@{ Profiles = @($profiles); OutboundBlockRules = $outBlock; Error = $err }) -Compress -Depth 3
        """;

    public static FirewallProfileSnapshot ReadProfiles() =>
        ParseJson(PowerShellProbe.RunJson(Script, 20_000));

    public static FirewallProfileSnapshot ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new(null, null, null, null, Loc.Tr("Провайдер Windows Firewall не вернул данные."));
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool? domain = null, priv = null, pub = null;
            int? block = null;
            string? err = null;
            if (root.TryGetProperty("Error", out var eEl) && eEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(eEl.GetString()))
                err = eEl.GetString();
            if (root.TryGetProperty("OutboundBlockRules", out var bEl) && bEl.ValueKind == JsonValueKind.Number && bEl.TryGetInt32(out var bn))
                block = Math.Max(0, bn);
            if (root.TryGetProperty("Profiles", out var pEl) && pEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pEl.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    var name = p.TryGetProperty("Name", out var nEl) ? nEl.GetString() ?? "" : "";
                    bool? en = p.TryGetProperty("Enabled", out var enEl)
                        ? enEl.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            JsonValueKind.Number when enEl.TryGetInt32(out var num) => num != 0,
                            _ => null,
                        }
                        : null;
                    if (name.Equals("Domain", StringComparison.OrdinalIgnoreCase)) domain = en;
                    else if (name.Equals("Private", StringComparison.OrdinalIgnoreCase)) priv = en;
                    else if (name.Equals("Public", StringComparison.OrdinalIgnoreCase)) pub = en;
                }
            }
            return new(domain, priv, pub, block, err);
        }
        catch (JsonException)
        {
            return new(null, null, null, null, Loc.Tr("Не удалось разобрать ответ Windows Firewall."));
        }
    }
}

// ---------------- F16: Safe autounattend.xml template generator ----------------

public sealed record UnattendOptions(
    string UiLanguage = "en-US",
    string InputLocale = "en-US",
    bool SkipOobePrivacyPrompts = true,
    bool HideEulaPage = false,
    bool DisableTelemetryPolicy = true,
    bool DisableCloudContent = true,
    bool BypassNro = false)
{
    public bool LocaleOnly { get; init; }
}

/// <summary>F16: generates a minimal, clean Windows Setup autounattend.xml template using XElement
/// (strict XML escaping, no passwords, no scripts injected, no OS modifications). Only exported to
/// a user-chosen file path via SafeFileOps.</summary>
public static class UnattendGenerator
{
    private static readonly System.Text.RegularExpressions.Regex LocalePattern =
        new(@"^[a-z]{2,3}-[A-Z]{2,4}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsValidLocale(string? locale) =>
        !string.IsNullOrWhiteSpace(locale) && LocalePattern.IsMatch(locale.Trim());

    public static string BuildXml(UnattendOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsValidLocale(options.UiLanguage))
            throw new ArgumentException("Invalid UI language locale (expected format like en-US or ru-RU).", nameof(options));
        if (!IsValidLocale(options.InputLocale))
            throw new ArgumentException("Invalid input locale (expected format like en-US or ru-RU).", nameof(options));

        XNamespace u = "urn:schemas-microsoft-com:unattend";
        XNamespace wcm = "http://schemas.microsoft.com/WMIConfig/2002/State";
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";

        var oobe = new XElement(u + "OOBE",
            new XElement(u + "HideEULAPage", options.HideEulaPage ? "true" : "false"),
            new XElement(u + "HideLocalAccountScreen", "false"),
            new XElement(u + "HideOEMRegistrationScreen", "true"),
            new XElement(u + "HideOnlineAccountScreens", options.BypassNro ? "true" : "false"),
            new XElement(u + "HideWirelessSetupInOOBE", "false"),
            new XElement(u + "ProtectYourPC", options.SkipOobePrivacyPrompts ? "3" : "1"));

        var passes = new List<XElement>
        {
            new(u + "settings", new XAttribute("pass", "oobeSystem"),
                new XElement(u + "component",
                    new XAttribute("name", "Microsoft-Windows-International-Core"),
                    new XAttribute("processorArchitecture", "amd64"),
                    new XAttribute("publicKeyToken", "31bf3856ad364e35"),
                    new XAttribute("language", "neutral"),
                    new XAttribute("versionScope", "nonSxS"),
                    new XElement(u + "InputLocale", options.InputLocale.Trim()),
                    new XElement(u + "SystemLocale", options.UiLanguage.Trim()),
                    new XElement(u + "UILanguage", options.UiLanguage.Trim()),
                    new XElement(u + "UserLocale", options.UiLanguage.Trim())),
                new XElement(u + "component",
                    new XAttribute("name", "Microsoft-Windows-Shell-Setup"),
                    new XAttribute("processorArchitecture", "amd64"),
                    new XAttribute("publicKeyToken", "31bf3856ad364e35"),
                    new XAttribute("language", "neutral"),
                    new XAttribute("versionScope", "nonSxS"),
                    oobe)),
        };

        if (options.LocaleOnly)
        {
            passes[0].Elements(u + "component").Last().Remove();
            return new XElement(u + "unattend", passes).ToString();
        }
        var commands = new List<XElement>();
        var order = 1;
        if (options.DisableTelemetryPolicy)
        {
            commands.Add(new XElement(u + "RunSynchronousCommand", new XAttribute(wcm + "action", "add"),
                new XElement(u + "Order", order++),
                new XElement(u + "Description", "OptiBox: set DataCollection AllowTelemetry=0"),
                new XElement(u + "Path", @"reg.exe add HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection /v AllowTelemetry /t REG_DWORD /d 0 /f")));
        }
        if (options.DisableCloudContent)
        {
            commands.Add(new XElement(u + "RunSynchronousCommand", new XAttribute(wcm + "action", "add"),
                new XElement(u + "Order", order++),
                new XElement(u + "Description", "OptiBox: set DisableWindowsConsumerFeatures=1"),
                new XElement(u + "Path", @"reg.exe add HKLM\SOFTWARE\Policies\Microsoft\Windows\CloudContent /v DisableWindowsConsumerFeatures /t REG_DWORD /d 1 /f")));
        }
        if (options.BypassNro)
        {
            commands.Add(new XElement(u + "RunSynchronousCommand", new XAttribute(wcm + "action", "add"),
                new XElement(u + "Order", order++),
                new XElement(u + "Description", "OptiBox: allow local account during OOBE"),
                new XElement(u + "Path", @"reg.exe add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f")));
        }
        if (commands.Count > 0)
        {
            passes.Insert(0, new XElement(u + "settings", new XAttribute("pass", "specialize"),
                new XElement(u + "component",
                    new XAttribute("name", "Microsoft-Windows-Deployment"),
                    new XAttribute("processorArchitecture", "amd64"),
                    new XAttribute("publicKeyToken", "31bf3856ad364e35"),
                    new XAttribute("language", "neutral"),
                    new XAttribute("versionScope", "nonSxS"),
                    new XElement(u + "RunSynchronous", commands))));
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XComment("Generated by OptiBox. Review every setting before placing on Windows installation media."),
            new XElement(u + "unattend",
                new XAttribute(XNamespace.Xmlns + "wcm", wcm),
                new XAttribute(XNamespace.Xmlns + "xsi", xsi),
                passes));
        return doc.Declaration + Environment.NewLine + doc.ToString();
    }

    public static (bool Ok, string Detail) Export(string outputPath, UnattendOptions options)
    {
        if (string.IsNullOrWhiteSpace(outputPath) || !Path.IsPathFullyQualified(outputPath)
            || !outputPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return (false, Loc.Tr("Укажите полный локальный путь к файлу .xml."));
        try
        {
            var xml = BuildXml(options);
            SafeFileOps.WriteAllTextNoFollow(outputPath, xml);
            return (true, Loc.Tr($"Шаблон autounattend.xml сохранён: {outputPath}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, ex.Message);
        }
    }
}
