using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wc.App.Cli;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Settings;
using Xunit;

namespace Wc.Tests;

public sealed class ProofReportTests
{
    private static JournalEntry Entry(string target = @"HKCU\Software\Test", string status = "Applied", string intent = "apply test setting") => new()
    {
        Id = Guid.NewGuid(),
        OpType = "registry",
        Target = target,
        Intent = intent,
        BeforeJson = "{\"value\":0}",
        AfterJson = "{\"value\":1}",
        Status = status,
        TimestampUtc = DateTime.UtcNow.AddMinutes(-1),
    };

    private static ProofReportDocument SampleDoc(string target, string detail)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow.AddMinutes(-2);
        var src = new ProofSourceSession(id, now, now.AddMinutes(1), "privacy", "applied", true,
            [Entry(target), Entry(target, "Failed", detail)]);
        return ProofReportBuilder.Build([src], new ProofIntegritySection
        {
            KeyState = "Ready",
            CheckedByAgent = true,
            SummaryDetail = "verified",
        }, "3.0.0-alpha18", "22631");
    }

    [Fact]
    public void PathRedactor_MasksProfileUsernameAndSid_WithoutBreakingSimilarWords()
    {
        const string input = @"C:\Users\Ivan\Documents\a.txt и C:\Users\Ivanov\b.txt и C:\Users\Ivan2\c.txt SID S-1-5-21-100-200-300-400";
        var masked = PathRedactor.Redact(input, redactPaths: true, userProfile: @"C:\Users\Ivan", userName: "Ivan");
        Assert.StartsWith(@"<USER>\Documents\a.txt", masked);
        Assert.Contains("<SID>", masked);
        Assert.DoesNotContain("S-1-5-21-100", masked);
        Assert.Contains("Ivanov", masked); // different segment not corrupted
        Assert.Contains("Ivan2", masked);

        var untouched = PathRedactor.Redact(input, redactPaths: false, userProfile: @"C:\Users\Ivan");
        Assert.Equal(input, untouched);

        var longText = new string('x', 5000);
        Assert.Equal(ProofReportBuilder.MaxFieldChars, PathRedactor.Clip(longText, 2048).Length);
    }

    [Fact]
    public void RenderHtml_EscapesXssPayloads_AndSetsStrictCspAndMetaHash()
    {
        var doc = SampleDoc("\" onmouseover=\"alert(1)\" & 'q'", "<script>alert(1)</script>");
        var html = ProofReportExporter.RenderHtml(doc, new string('A', 64));
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img src=x", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("&amp;", html);
        Assert.Contains("<meta charset=\"utf-8\">", html);
        Assert.Contains("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src 'self' data:;\">", html);
        Assert.Contains("<meta name=\"optibox-proof-sha256\" content=\"" + new string('A', 64) + "\">", html);
        Assert.Contains("macAuthenticated: true", html);
        Assert.DoesNotContain("https://", html); // zero external network references
    }

    [Fact]
    public void RenderHtml_NeverShowsGreenBadge_WhenNotCheckedByAgent()
    {
        var doc = SampleDoc("target", "detail");
        doc.JournalIntegrity.CheckedByAgent = false;
        foreach (var s in doc.Sessions) s.MacAuthenticated = null;
        var html = ProofReportExporter.RenderHtml(doc, new string('B', 64));
        Assert.DoesNotContain("macAuthenticated: true", html);
        Assert.Contains("display-only-unverified", html);
    }

    [Fact]
    public void Export_Verify_RoundTrip_WritesThreeFilesWithMatchingHash()
    {
        var dir = TempDir();
        try
        {
            var doc = SampleDoc("target1", "detail1");
            var paths = ProofReportExporter.Export(Path.Combine(dir, "check.proof.json"), doc);
            Assert.True(File.Exists(paths.JsonPath) && File.Exists(paths.HtmlPath) && File.Exists(paths.Sha256SidecarPath));
            Assert.EndsWith(".proof.json", paths.JsonPath);
            Assert.EndsWith(".proof.html", paths.HtmlPath);
            Assert.EndsWith(".sha256.txt", paths.Sha256SidecarPath);

            var res = ProofReportVerifier.VerifyLocal(paths.JsonPath);
            Assert.True(res.StructureValid);
            Assert.True(res.HashMatches);
            Assert.True(res.Ok);
            Assert.Equal(1, res.SessionCount);
            Assert.Equal(2, res.ItemCount);
            Assert.Equal(paths.Sha256Hex, res.Sha256Hex, ignoreCase: true);

            // Also verifies with explicit hash and without sidecar discovery
            var explicitHash = ProofReportVerifier.VerifyLocal(paths.JsonPath, paths.Sha256Hex.ToLowerInvariant(),
                sidecarSha256Path: Path.Combine(dir, "nonexistent-sidecar.txt"));
            Assert.True(explicitHash.Ok);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void Verify_DetectsSingleByteEdit_AndMacAuthenticatedFlagSwap()
    {
        var dir = TempDir();
        try
        {
            var paths = ProofReportExporter.Export(Path.Combine(dir, "t.proof.json"), SampleDoc("t1", "d1"));

            // Flip macAuthenticated false -> true inside JSON (need a false first)
            var doc = SampleDoc("t1", "d1");
            doc.Sessions[0].MacAuthenticated = false;
            doc.JournalIntegrity.CheckedByAgent = true;
            paths = ProofReportExporter.Export(paths.JsonPath, doc);

            var json = File.ReadAllText(paths.JsonPath);
            var replaced = json.Replace("\"macAuthenticated\": false", "\"macAuthenticated\": true");
            Assert.NotEqual(json, replaced);
            File.WriteAllText(paths.JsonPath, replaced, new UTF8Encoding(false));

            var tampered = ProofReportVerifier.VerifyLocal(paths.JsonPath);
            Assert.True(tampered.StructureValid); // valid JSON schema, but forged flag
            Assert.False(tampered.HashMatches);
            Assert.False(tampered.Ok);

            // One-byte edit inside BeforeSummary
            var byteEdited = json.Replace("\"d1\"", "\"d2\"");
            Assert.NotEqual(json, byteEdited);
            File.WriteAllText(paths.JsonPath, byteEdited, new UTF8Encoding(false));
            var oneByte = ProofReportVerifier.VerifyLocal(paths.JsonPath);
            Assert.False(oneByte.HashMatches);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void Verify_RejectsSchemaViolationsOrphansUnknownFieldsAndBadSidecarEvenWhenHashGiven()
    {
        var dir = TempDir();
        try
        {
            var paths = ProofReportExporter.Export(Path.Combine(dir, "s.proof.json"), SampleDoc("x", "y"));
            var originalJson = File.ReadAllText(paths.JsonPath);
            var originalBytes = File.ReadAllBytes(paths.JsonPath);

            string HashOfCurrent() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.JsonPath)));

            // 1. Orphan item SessionId with hash recomputed to match tampered bytes
            var orphanDoc = JsonSerializer.Deserialize<ProofReportDocument>(originalBytes, ProofJson.StrictRead)!;
            orphanDoc.Items[0].SessionId = Guid.NewGuid();
            File.WriteAllText(paths.JsonPath, JsonSerializer.Serialize(orphanDoc, ProofJson.Write));
            var orphan = ProofReportVerifier.VerifyLocal(paths.JsonPath, HashOfCurrent());
            Assert.True(orphan.HashMatches);
            Assert.False(orphan.StructureValid);

            // 2. SchemaVersion = 99
            var v99 = JsonSerializer.Deserialize<ProofReportDocument>(originalBytes, ProofJson.StrictRead)!;
            v99.SchemaVersion = 99;
            File.WriteAllText(paths.JsonPath, JsonSerializer.Serialize(v99, ProofJson.Write));
            Assert.False(ProofReportVerifier.VerifyLocal(paths.JsonPath, HashOfCurrent()).StructureValid);

            // 3. Wrong ReportKind
            var kind = JsonSerializer.Deserialize<ProofReportDocument>(originalBytes, ProofJson.StrictRead)!;
            kind.ReportKind = "Other";
            File.WriteAllText(paths.JsonPath, JsonSerializer.Serialize(kind, ProofJson.Write));
            Assert.False(ProofReportVerifier.VerifyLocal(paths.JsonPath, HashOfCurrent()).StructureValid);

            // 4. Unknown field rejected by UnmappedMemberHandling.Disallow
            var withEvil = originalJson.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 1, \"evil\": true");
            Assert.NotEqual(originalJson, withEvil);
            File.WriteAllText(paths.JsonPath, withEvil);
            Assert.False(ProofReportVerifier.VerifyLocal(paths.JsonPath, HashOfCurrent()).StructureValid);

            // 5. Restore valid JSON, then corrupt sidecar variants
            File.WriteAllBytes(paths.JsonPath, originalBytes);
            File.WriteAllText(paths.Sha256SidecarPath, "not-hex");
            Assert.False(ProofReportVerifier.VerifyLocal(paths.JsonPath).HashMatches);
            File.WriteAllText(paths.Sha256SidecarPath, new string('a', 63));
            Assert.False(ProofReportVerifier.VerifyLocal(paths.JsonPath).HashMatches);

            // 6. No expected hash and no sidecar -> honest HashMatches=false
            File.Delete(paths.Sha256SidecarPath);
            Assert.False(ProofReportVerifier.VerifyLocal(paths.JsonPath).HashMatches);

            // 7. Oversize seam check (maxBytes smaller than file)
            var smallLimit = ProofReportVerifier.VerifyLocalCore(paths.JsonPath, null, null, maxBytes: 16);
            Assert.False(smallLimit.StructureValid);
            Assert.False(smallLimit.HashMatches);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void Verify_RejectsNonJsonExtensionAndRelativePaths()
    {
        Assert.False(ProofReportVerifier.VerifyLocal("relative.json").StructureValid);
        var dir = TempDir();
        try
        {
            var txt = Path.Combine(dir, "report.txt");
            File.WriteAllText(txt, "{}");
            var res = ProofReportVerifier.VerifyLocal(txt);
            Assert.False(res.StructureValid);
            Assert.NotEmpty(res.Errors);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void JournalIntegrityDto_OldJsonAndNewJson_AreBothCompatible()
    {
        var opts = BrokerJson.Options;
        const string oldJson = """{"State":"ok","NeedsRepair":false,"Detail":"all good","Sessions":1,"QuarantineFolders":[]}""";
        var oldDto = JsonSerializer.Deserialize<BrokerJobs.JournalIntegrityDto>(oldJson, opts)!;
        Assert.NotNull(oldDto);
        Assert.Equal("ok", oldDto!.State);
        Assert.Null(oldDto.SessionResults);
        Assert.Null(oldDto.KeyState);

        var id = Guid.NewGuid();
        var newDto = oldDto with
        {
            KeyState = "Ready",
            SessionResults = [new BrokerJobs.SessionMacResult(id, true, true, "hmac-verified")],
        };
        var back = JsonSerializer.Deserialize<BrokerJobs.JournalIntegrityDto>(JsonSerializer.Serialize(newDto, opts), opts)!;
        Assert.Equal("Ready", back.KeyState);
        Assert.Single(back.SessionResults!);
        Assert.True(back.SessionResults![0].Authenticated);
    }

    [Fact]
    public void JournalSessionVerifier_StrictGuidListValidation_ThrowsOnOver64OrBadGuid()
    {
        Assert.Empty(JournalSessionVerifier.ValidateSessionIds(null));
        Assert.Empty(JournalSessionVerifier.ValidateSessionIds([]));
        var ids64 = Enumerable.Range(0, 64).Select(_ => (object)Guid.NewGuid().ToString()).Cast<string>().ToArray();
        Assert.Equal(64, JournalSessionVerifier.ValidateSessionIds(ids64).Length);
        Assert.Throws<ArgumentException>(() => JournalSessionVerifier.ValidateSessionIds(ids64.Append(Guid.NewGuid().ToString())));
        Assert.Throws<ArgumentException>(() => JournalSessionVerifier.ValidateSessionIds(["not-a-guid"]));
        Assert.Throws<ArgumentException>(() => JournalSessionVerifier.ValidateSessionIds([null]));
    }

    [Fact]
    public void JournalSessionVerifier_ChecksRealHmac_WithMachineLikeKeyAndRejectsWrongKey()
    {
        var dir = TempDir();
        var indexDir = Path.Combine(dir, "idx");
        Directory.CreateDirectory(indexDir);
        try
        {
            var sessionDir = Path.Combine(dir, "j");
            var keyA = RandomNumberGenerator.GetBytes(32);
            var macA = JournalMac.ForKey(keyA);
            Assert.True(macA.CanVerify);
            var journal = new RevertJournal(sessionDir, macA, Path.Combine(indexDir, "idx.json"));
            var sessionId = journal.StartSession();
            var entryId = Guid.Parse(journal.RecordPending("test-op", "target", "before", "intent", "after"));
            journal.Complete(entryId.ToString(), "after", "Applied");

            var results = JournalSessionVerifier.VerifySessions(sessionDir, macA, [sessionId, Guid.NewGuid()]);
            Assert.True(results[0].Exists && results[0].Authenticated);
            Assert.False(results[1].Exists && results[1].Authenticated);

            // Wrong machine key -> HMAC verification fails (not just display check).
            var wrongMac = JournalMac.ForKey(RandomNumberGenerator.GetBytes(32));
            var wrong = Assert.Single(JournalSessionVerifier.VerifySessions(sessionDir, wrongMac, [sessionId]));
            Assert.False(wrong.Authenticated);

            // Display provider cannot verify -> Authenticated false, Exists still reported.
            var display = Assert.Single(JournalSessionVerifier.VerifySessions(sessionDir, JournalMac.Unsigned(), [sessionId]));
            Assert.True(display.Exists);
            Assert.False(display.Authenticated);

            Assert.Equal("Ready", AgentHost.KeyStateFor("ok"));
            Assert.Equal("Tampered", AgentHost.KeyStateFor("key-tampered"));
        }
        finally { Cleanup(dir); }
    }

    [Theory]
    [InlineData(new[] { "verify", "--in", "a.json" }, true)]
    [InlineData(new[] { "verify" }, false)]
    [InlineData(new[] { "foo" }, false)]
    [InlineData(new[] { "verify", "--in", "a.json", "--permanent" }, false)]
    public void CliJournalVerify_ValidateVerbOptions(string[] args, bool valid)
    {
        var opts = CliRunner.ParseOptions(args);
        var err = opts.Error ?? CliRunner.ValidateVerbOptions("journal", opts);
        Assert.Equal(valid, err is null);
    }

    [Fact]
    public void CliJournalVerify_RejectsBadExpectHash()
    {
        foreach (var hash in new[] { "xyz", new string('a', 63), new string('g', 64) })
        {
            var opts = CliRunner.ParseOptions(["verify", "--in", "a.json", "--expect-sha256", hash]);
            Assert.NotNull(opts.Error ?? CliRunner.ValidateVerbOptions("journal", opts));
        }
        var okHex = new string('a', 64);
        var okOpts = CliRunner.ParseOptions(["verify", "--in", "a.json", "--expect-sha256", okHex]);
        Assert.Null(okOpts.Error ?? CliRunner.ValidateVerbOptions("journal", okOpts));
        Assert.Equal(okHex, okOpts.Get("expect-sha256")); // ParseOptions consumes value for expect-sha256
    }

    [Fact]
    public void CliJournalVerify_EndToEnd_ReturnsExit0OnIntactAndExit1OnTamperedAndExit2OnUsage()
    {
        if (!SettingsStore.Load().FeatureFlags.EnableCli) return; // respect host opt-out
        var dir = TempDir();
        var originalOut = Console.Out;
        try
        {
            var paths = ProofReportExporter.Export(Path.Combine(dir, "e2e.proof.json"), SampleDoc("t", "d"));
            using var sw = new StringWriter();
            Console.SetOut(sw);
            var codeOk = CliRunner.Run(["--cli", "journal", "verify", "--in", paths.JsonPath]);
            Assert.Equal(0, codeOk);
            Assert.Contains("\"ok\": true", sw.ToString());

            File.AppendAllText(paths.JsonPath, " ");
            sw.GetStringBuilder().Clear();
            var codeBad = CliRunner.Run(["--cli", "journal", "verify", "--in", paths.JsonPath]);
            Assert.Equal(1, codeBad);
            Assert.Contains("\"status\": \"failed\"", sw.ToString());

            sw.GetStringBuilder().Clear();
            Assert.Equal(2, CliRunner.Run(["--cli", "journal", "verify"]));
        }
        finally
        {
            Console.SetOut(originalOut);
            Cleanup(dir);
        }
    }

    [Fact]
    public void KeyStateMapping_AndEnglishStrings_AreConsistent()
    {
        Assert.Equal("Keyless", AgentHost.KeyStateFor("legacy-unsigned"));
        Assert.Equal("Display", AgentHost.KeyStateFor("empty"));
        Assert.Equal("Proof report", Wc.Core.Localization.Loc.TranslateFor(Wc.Core.Localization.UiLanguage.English, "Доказательный чек"));
        Assert.Empty(Wc.Core.Localization.EnStrings.Duplicates);
    }

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "wc-s5-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
