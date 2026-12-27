using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wc.App.Cli;
using Wc.Core.Elevation;
using Wc.Core.Localization;
using Wc.Core.Settings;
using Xunit;

namespace Wc.Tests;

public sealed class AgentCliContractTests
{
    [Fact]
    public void CapabilityCatalog_CoversExactly45Capabilities_OnceAndMatchesPolicyCategories()
    {
        var all = CapabilityContractCatalog.GetAll();
        Assert.Equal(45, all.Count);
        Assert.Equal(45, all.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count());
        var enumNames = Enum.GetNames<WcCapability>();
        Assert.Equal(45, enumNames.Length);
        Assert.True(all.Select(c => c.Name).ToHashSet(StringComparer.Ordinal).SetEquals(enumNames));

        foreach (var c in all)
        {
            var cap = Enum.Parse<WcCapability>(c.Name);
            Assert.Equal(WcCapabilityPolicy.Categories[cap].ToString(), c.Category);
            Assert.False(string.IsNullOrWhiteSpace(c.RiskSummary));
            Assert.True(c.RequiresElevation);
            Assert.False(string.IsNullOrWhiteSpace(c.PayloadExample));
            using var doc = JsonDocument.Parse(c.PayloadExample); // every example is valid JSON
            foreach (var f in c.Fields)
            {
                Assert.False(string.IsNullOrWhiteSpace(f.Name));
                Assert.False(string.IsNullOrWhiteSpace(f.Type));
            }
        }
        var tombstone = all.Single(c => c.Name == "DeleteRestorePoint");
        Assert.Contains("TOMBSTONE", tombstone.RiskSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CapabilityCatalog_OpExamplesMatchActualHandlerSwitchValues()
    {
        var all = CapabilityContractCatalog.GetAll();
        var repair = all.Single(c => c.Name == nameof(WcCapability.RunOsRepair));
        using var doc = JsonDocument.Parse(repair.PayloadExample);
        var op = doc.RootElement.GetProperty("Op").GetString();
        Assert.Contains(op, BrokerOperationSets.OsRepairOps);
        Assert.Equal(["SfcScan", "DismScanHealth", "DismRestoreHealth", "ChkdskScan", "WuRepair"], BrokerOperationSets.OsRepairOps);

        // Contract must not promise unknown OsRepair ops
        Assert.DoesNotContain("chkdsk /f", repair.PayloadExample);

        var hosts = all.Single(c => c.Name == nameof(WcCapability.EditHosts));
        using var hdoc = JsonDocument.Parse(hosts.PayloadExample);
        var action = hdoc.RootElement.GetProperty("Action").GetString()!;
        Assert.Contains(action, Enum.GetNames(typeof(Wc.Core.Network.HostsActionKind)));

        var exp = all.Single(c => c.Name == nameof(WcCapability.ExportDrivers));
        using var edoc = JsonDocument.Parse(exp.PayloadExample);
        Assert.Equal("export", edoc.RootElement.GetProperty("Op").GetString());
        Assert.Contains("export", BrokerOperationSets.DriverMaintenanceOps);
    }

    [Fact]
    public void CliContract_AndRunnerOptionKeys_AreIdenticalSingleSource()
    {
        var verbs = CliContract.GetVerbs();
        Assert.Equal(CliRunner.VerbOptionKeys.Count, verbs.Count);
        Assert.True(verbs.Select(v => v.Verb).ToHashSet().SetEquals(CliRunner.VerbOptionKeys.Keys));
        foreach (var v in verbs)
        {
            Assert.True(v.AllowedFlags.ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(CliRunner.VerbOptionKeys[v.Verb]), $"flag drift for {v.Verb}");
            Assert.Contains("0", v.ExitCodes);
            Assert.All(v.ExitCodes, c => Assert.True(c is "0" or "1" or "2" or "3"));
        }
    }

    [Fact]
    public void CliContractCommand_ReturnsLiveJsonWith45CapabilitiesAndCliVerbs()
    {
        if (!SettingsStore.Load().FeatureFlags.EnableCli) return;
        var orig = Console.Out;
        try
        {
            using var sw = new StringWriter();
            Console.SetOut(sw);
            var code = CliRunner.Run(["--cli", "contract"]);
            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(sw.ToString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("schema").GetInt32());
            Assert.False(doc.RootElement.GetProperty("requiresElevation").GetBoolean());
            Assert.Equal(45, doc.RootElement.GetProperty("capabilities").GetArrayLength());
            Assert.Equal(CliRunner.VerbOptionKeys.Count, doc.RootElement.GetProperty("cli").GetArrayLength());
        }
        finally { Console.SetOut(orig); }
    }

    [Fact]
    public void ValidateVerbOptions_NewVerbsAndFlags_MatchExpectedForms()
    {
        bool Valid(string verb, params string[] args)
        {
            var o = CliRunner.ParseOptions(args);
            return o.Error is null && CliRunner.ValidateVerbOptions(verb, o) is null;
        }

        Assert.True(Valid("contract"));
        Assert.False(Valid("contract", "--out", "x"));
        Assert.False(Valid("contract", "extra"));

        Assert.True(Valid("journal", "list", "--limit", "50"));
        Assert.False(Valid("journal", "list", "--limit", "abc"));
        Assert.False(Valid("journal", "list", "--limit", "0"));
        Assert.False(Valid("journal", "list", "--limit", "101"));
        Assert.False(Valid("journal", "list", "--in", "x.json"));
        Assert.True(Valid("journal", "verify", "--in", "x.proof.json"));

        Assert.True(Valid("drivers", "export", "--out", @"C:\drv-backup-test"));
        Assert.False(Valid("drivers", "export"));
        Assert.False(Valid("drivers", "export", "--out", @"C:\drv", "--in", "x"));
        Assert.False(Valid("drivers", "inventory", "--out", @"C:\drv"));

        Assert.True(Valid("repair", "status"));
        Assert.False(Valid("repair", "status", "--yes"));
        Assert.False(Valid("repair", "run"));

        Assert.True(Valid("clean", "--preset", "safe", "--request-token"));
        Assert.False(Valid("clean", "--preset", "safe", "--request-token", "--yes"));
        Assert.False(Valid("clean", "--confirm-token", "abc")); // missing --yes
        Assert.True(Valid("clean", "--preset", "safe", "--yes", "--confirm-token", "abc"));
    }

    [Fact]
    public void DriversExport_PureGuard_RequiresYesAndRejectsWindowsUncAndRoots()
    {
        var outDir = Path.Combine(Path.GetTempPath(), "wc-s8-drv-out");
        var noYes = CliRunner.ValidateDriversExportCommand(CliRunner.ParseOptions(["export", "--out", outDir]));
        Assert.False(noYes.Ok);
        Assert.True(noYes.ValidForm);
        Assert.Equal("needs_confirmation", noYes.Status);
        Assert.Equal(2, noYes.ExitCode);

        var withYes = CliRunner.ValidateDriversExportCommand(CliRunner.ParseOptions(["export", "--out", outDir, "--yes"]));
        Assert.True(withYes.Ok);
        Assert.Equal("ready", withYes.Status);

        foreach (var bad in new[] { @"C:\Windows\DriverBackupTest", @"C:\Windows\System32\drv", @"\\server\share\drv", @"C:\" })
        {
            var p = CliRunner.ValidateDriversExportCommand(CliRunner.ParseOptions(["export", "--out", bad, "--yes"]));
            Assert.False(p.ValidForm);
            Assert.Equal("usage_error", p.Status);
            Assert.Equal(2, p.ExitCode);
        }
    }

    [Fact]
    public void DriversExportCommand_WithoutYes_ReturnsNeedsConfirmationJsonWithoutBroker()
    {
        if (!SettingsStore.Load().FeatureFlags.EnableCli) return;
        var outDir = Path.Combine(Path.GetTempPath(), "wc-s8-drv-cli-" + Guid.NewGuid().ToString("N"));
        var orig = Console.Out;
        try
        {
            using var sw = new StringWriter();
            Console.SetOut(sw);
            var swatch = System.Diagnostics.Stopwatch.StartNew();
            var code = CliRunner.Run(["--cli", "drivers", "export", "--out", outDir]);
            swatch.Stop();
            Assert.Equal(2, code);
            Assert.True(swatch.Elapsed < TimeSpan.FromSeconds(5)); // returns before any broker/UAC call
            using var doc = JsonDocument.Parse(sw.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("needs_confirmation", doc.RootElement.GetProperty("status").GetString());
            Assert.False(Directory.Exists(outDir)); // no folder was created
        }
        finally { Console.SetOut(orig); }
    }

    [Fact]
    public void JournalListCommand_ReturnsReadOnlyMetadata()
    {
        if (!SettingsStore.Load().FeatureFlags.EnableCli) return;
        var orig = Console.Out;
        try
        {
            using var sw = new StringWriter();
            Console.SetOut(sw);
            var code = CliRunner.Run(["--cli", "journal", "list", "--limit", "5"]);
            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(sw.ToString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.True(doc.RootElement.GetProperty("sessions").GetArrayLength() <= 5);
        }
        finally { Console.SetOut(orig); }
    }

    [Fact]
    public void ConfirmationService_HashChangesWithEveryCommandParameter()
    {
        var h0 = CliConfirmationService.ComputeCleanRequestHash("safe", "clean.a,clean.b", false, false, false);
        Assert.Equal(h0, CliConfirmationService.ComputeCleanRequestHash("safe", "clean.b,clean.a", false, false, false)); // order-insensitive set
        Assert.NotEqual(h0, CliConfirmationService.ComputeCleanRequestHash("standard", "clean.a,clean.b", false, false, false));
        Assert.NotEqual(h0, CliConfirmationService.ComputeCleanRequestHash("safe", "clean.a", false, false, false));
        Assert.NotEqual(h0, CliConfirmationService.ComputeCleanRequestHash("safe", "clean.a,clean.b", true, false, false));
        Assert.NotEqual(h0, CliConfirmationService.ComputeCleanRequestHash("safe", "clean.a,clean.b", false, true, false));
        Assert.NotEqual(h0, CliConfirmationService.ComputeCleanRequestHash("safe", "clean.a,clean.b", false, false, true));
    }

    [Fact]
    public void ConfirmationService_SingleUseExpiryAndArgumentBinding()
    {
        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "tokens.dat");
            var svc = new CliConfirmationService(path);
            var now = new DateTime(2026, 12, 27, 16, 0, 0, DateTimeKind.Utc);
            var hash = CliConfirmationService.ComputeCleanRequestHash("safe", "clean.a", false, false, false);

            var token = svc.IssueToken(hash, now);
            Assert.False(string.IsNullOrWhiteSpace(token));
            // Plaintext token never appears in stored file bytes (only SHA-256 inside DPAPI).
            var rawText = Encoding.UTF8.GetString(File.ReadAllBytes(path));
            Assert.DoesNotContain(token, rawText);

            // Different requestHash rejected before consume
            Assert.False(svc.TryConsume(token, hash.Replace('a', 'b'), now.AddMinutes(1), out var mismatchReason));
            Assert.Equal("request-hash-mismatch", mismatchReason);

            // Wrong token rejected
            Assert.False(svc.TryConsume("not-a-token", hash, now.AddMinutes(1), out _));

            // First valid consume succeeds, replay fails
            Assert.True(svc.TryConsume(token, hash, now.AddMinutes(1), out var okReason), okReason);
            Assert.False(svc.TryConsume(token, hash, now.AddMinutes(2), out var replayReason));
            Assert.Equal("token-already-used", replayReason);

            // Expiry test on a fresh token at 5 min + 1 s
            var token2 = svc.IssueToken(hash, now);
            Assert.False(svc.TryConsume(token2, hash, now.AddMinutes(5).AddSeconds(1), out var expReason));
            Assert.Equal("token-expired", expReason);

            // Changing --permanent produces a different hash -> token issued for non-permanent fails
            var permHash = CliConfirmationService.ComputeCleanRequestHash("safe", "clean.a", false, true, false);
            var token3 = svc.IssueToken(hash, now);
            Assert.False(svc.TryConsume(token3, permHash, now.AddMinutes(1), out _));

            // Garbage token string rejected
            Assert.False(svc.TryConsume(Guid.NewGuid().ToString("N"), hash, now.AddMinutes(1), out _));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void ConfirmationService_CorruptOrOversizedStore_FailsClosed()
    {
        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "tokens.dat");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }); // invalid DPAPI blob
            var svc = new CliConfirmationService(path);
            Assert.False(svc.TryConsume("valid-shaped-but-fake-token-string-value-1234567890", new string('a', 64), DateTime.UtcNow, out var why));
            Assert.StartsWith("token-store-fail-closed", why);

            // Oversized store rejected before reading/unprotecting
            var smallCap = new CliConfirmationService(path, maxBytes: 128);
            File.WriteAllBytes(path, new byte[500]);
            Assert.False(smallCap.TryConsume("any", new string('a', 64), DateTime.UtcNow, out var sizeWhy));
            Assert.StartsWith("token-store-fail-closed", sizeWhy);

            // Nonexistent store never authorizes a token
            var empty = new CliConfirmationService(Path.Combine(dir, "does-not-exist.dat"));
            Assert.False(empty.TryConsume("whatever", new string('a', 64), DateTime.UtcNow, out _));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void SkillFiles_ExistAndFrontmatterUsesOnlyAllowedKeys()
    {
        var root = FindRepoRoot();
        var dir = Path.Combine(root, "skills", "optibox-maintenance");
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(dir, "CHANGELOG.md")));
        Assert.True(File.Exists(Path.Combine(dir, "references", "commands.md")));
        Assert.True(File.Exists(Path.Combine(dir, "references", "troubleshooting.md")));

        var skill = File.ReadAllText(Path.Combine(dir, "SKILL.md"));
        var lines = skill.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal("---", lines[0]);
        var endIdx = Array.FindIndex(lines, 1, l => l == "---");
        Assert.True(endIdx > 1);
        var allowed = new HashSet<string> { "name", "description", "license", "compatibility", "metadata", "allowed-tools" };
        for (var i = 1; i < endIdx; i++)
        {
            var l = lines[i];
            if (string.IsNullOrWhiteSpace(l) || char.IsWhiteSpace(l[0])) continue; // nested metadata subfields
            var colon = l.IndexOf(':');
            Assert.True(colon > 0, $"frontmatter line without key: {l}");
            Assert.Contains(l[..colon], allowed);
        }
        Assert.Contains("name: optibox-maintenance", lines);

        Assert.Contains("--request-token", skill);
        Assert.Contains("--confirm-token", skill);
        Assert.Contains("--what-if", skill);
        Assert.Contains("ProcessStartInfo", skill);
        Assert.Contains("reg delete", skill); // mentioned ONLY as forbidden bypass
    }

    [Fact]
    public void SkillCommandsMarkdown_TableBacktickedVerbsExistInCliContract()
    {
        var root = FindRepoRoot();
        var md = File.ReadAllText(Path.Combine(root, "skills", "optibox-maintenance", "references", "commands.md"));
        var verbs = CliContract.GetVerbs().Select(v => v.Verb).ToHashSet(StringComparer.Ordinal);
        var documented = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in md.Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith('|')) continue;
            var cells = t.Split('|');
            if (cells.Length < 3) continue;
            var cell = cells[1].Trim();
            var m = Regex.Match(cell, @"^`([^`]+)`$");
            if (!m.Success) continue;
            documented.Add(m.Groups[1].Value);
        }
        Assert.NotEmpty(documented);
        Assert.True(documented.IsSubsetOf(verbs), "Documented verb not in CliContract: " + string.Join(",", documented.Where(d => !verbs.Contains(d))));
        Assert.True(verbs.IsSubsetOf(documented), "Undocumented verb missing from commands.md: " + string.Join(",", verbs.Where(v => !documented.Contains(v))));
    }

    [Fact]
    public void Troubleshooting_DocumentsRealEnableCliDisabledExitCodeAndTokenInvalid()
    {
        var root = FindRepoRoot();
        var txt = File.ReadAllText(Path.Combine(root, "skills", "optibox-maintenance", "references", "troubleshooting.md"));
        Assert.Contains("`3`", txt);
        Assert.Contains("EnableCli", txt);
        Assert.Contains("token_invalid", txt);
        Assert.Contains("AuditWriteFailures", txt);
    }

    [Fact]
    public void NewS8Strings_HaveEnglishPairs()
    {
        Assert.Equal("System changes require --yes confirmation. Use --what-if to view the plan without changes.",
            Loc.TranslateFor(UiLanguage.English, "Для изменения системы требуется подтверждение --yes. Используйте --what-if, чтобы увидеть план без изменений."));
        Assert.Empty(EnStrings.Duplicates);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VERSION.txt"))) return dir.FullName;
            dir = dir.Parent!;
        }
        throw new InvalidOperationException("Repository root with VERSION.txt not found.");
    }

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "wc-s8-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
