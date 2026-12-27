using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wc.App;
using Wc.Core.Changes;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Network;
using Xunit;

namespace Wc.Tests;

/// <summary>Regression tests for the audit remediation plan (AUD-01/02/07 and follow-ups).</summary>
[Collection("StaticAgentState")]
public sealed class AuditRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wc-audit-reg-" + Guid.NewGuid().ToString("N"));

    public AuditRegressionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static byte[] Key() => Enumerable.Range(0, 32).Select(i => (byte)(i + 7)).ToArray();

    [Fact]
    public void Prune_IgnoresUnsignedPlantedSessions_AndKeepsTrustedHistoryAndIndex()
    {
        // AUD-01: a same-user process can write session-*.wcj (DPAPI CurrentUser, public entropy)
        // into the journal folder. Prune must not rank such unsigned files as sessions, must not
        // delete trusted sessions, and must not drop their trusted-index entries.
        var dir = Path.Combine(_root, "Journal");
        var index = Path.Combine(_root, "journal.index");
        var journal = new RevertJournal(dir, JournalMac.ForKey(Key()), index);
        var first = journal.StartSession();
        journal.RecordPending("fixture", "one", "{}", "first", "{}");
        Thread.Sleep(25);
        var second = journal.StartSession();
        journal.RecordPending("fixture", "two", "{}", "second", "{}");

        var entropy = "OptiBox-RevertJournal-v1"u8.ToArray();
        var future = DateTime.UtcNow.AddYears(10);
        for (var i = 0; i < 35; i++)
        {
            var id = Guid.NewGuid();
            var json = JsonSerializer.Serialize(new
            {
                SessionId = id,
                StartedUtc = future.AddSeconds(i),
                Entries = Array.Empty<object>(),
            });
            var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(Path.Combine(dir, $"session-{id:N}.wcj"), blob);
        }

        journal.Prune(keep: 30);

        Assert.True(File.Exists(Path.Combine(dir, $"session-{first:N}.wcj")), "trusted first session was pruned");
        Assert.True(File.Exists(Path.Combine(dir, $"session-{second:N}.wcj")), "trusted second session was pruned");
        Assert.True(journal.TryLoadSession(first, out var firstEntries));
        Assert.Single(firstEntries);
        Assert.True(journal.TryLoadSession(second, out var secondEntries));
        Assert.Single(secondEntries);
        var indexText = File.ReadAllText(index);
        Assert.Contains(first.ToString("N"), indexText, StringComparison.Ordinal);
        Assert.Contains(second.ToString("N"), indexText, StringComparison.Ordinal);
    }

    [Fact]
    public void StartSession_ProductionIndexFailure_IsVisibleAndFailsClosed()
    {
        // AUD-02: a broken/unwritable index must not be swallowed: automatic revert would refuse
        // later with no warning at apply time. Fail before any mutation can start.
        var dir = Path.Combine(_root, "Journal");
        var badIndex = Path.Combine(_root, "index-as-directory");
        Directory.CreateDirectory(badIndex);
        var journal = new RevertJournal(dir, JournalMac.ForKeyProduction(Key()), badIndex);

        var ex = Assert.Throws<InvalidOperationException>(() => journal.StartSession());
        Assert.Contains("индекс журнала", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SafeDeleter_AuditKeyProvider_IsResolvedOncePerBatch()
    {
        // AUD-03: the default provider used to call JournalMac.Machine() for every audit line
        // (two per permanent file), re-reading the key and rewriting ACLs each time.
        var dir = Path.Combine(_root, "files");
        Directory.CreateDirectory(dir);
        var calls = 0;
        var deleter = new SafeDeleter(Path.Combine(_root, "AuditCache"))
        {
            AuditKeyProvider = () => { calls++; return Key(); },
            AuditLineWriter = _ => { },
        };
        for (var i = 0; i < 3; i++)
        {
            var path = Path.Combine(dir, $"f{i}.tmp");
            File.WriteAllText(path, "data");
            var info = new FileInfo(path);
            var item = new CleanItem($"id{i}", "clean.system.user-temp", "Temp", path, info.Length, info.LastWriteTimeUtc)
                { Identity = SafeDeleter.CaptureIdentity(path, info.Length, info.LastWriteTimeUtc) };
            var (outcome, _) = deleter.DeletePermanent(item, Guid.NewGuid());
            Assert.Equal(DeleteOutcome.DeletedPermanent, outcome);
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Dns_PartialIpv6_IsReportedAsError_AndRevertVerifiesBothFamilies()
    {
        // AUD-06: ApplyViaNetsh may set IPv4 and fail IPv6; that must not look like full success.
        var guid = Guid.NewGuid().ToString("B");
        var adapter = new DnsAdapterInfo(guid, "Ethernet", "Test NIC", [], [], []);
        string[] liveV4 = [], liveV6 = ["2606:before::1"];

        var change = DnsService.ApplyCore(
            null, guid, "cloudflare",
            () => [adapter],
            (_, v4, _) => { liveV4 = v4; liveV6 = ["2606:partial::1"]; return (true, "IPv4 OK; IPv6: denied"); },
            _ => (liveV4, liveV6));

        Assert.Equal(ChangeKind.Change, change.Kind);
        Assert.True(change.IsError);
        Assert.Contains("частично", change.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(change.Revert);
        Assert.Equal(["1.1.1.1", "1.0.0.1"], liveV4);
        Assert.Equal(["2606:partial::1"], liveV6);

        // Revert restores IPv4 but IPv6 stays at its partial value -> final verification must fail.
        var before = new DnsOpData(guid, "Ethernet", "cloudflare", [], ["2606:before::1"],
            ["1.1.1.1", "1.0.0.1"], ["2606:partial::1"]);
        var after = before with { AfterV4 = ["1.1.1.1", "1.0.0.1"], AfterV6 = ["2606:partial::1"] };
        liveV4 = ["1.1.1.1", "1.0.0.1"];
        var step = new DnsRevertStep(before, after, _ => (liveV4, liveV6),
            (_, v4, _) => { liveV4 = v4; return (true, "IPv4 restored; IPv6 denied"); });
        Assert.Equal(RevertOutcome.Failed, step.Revert());
    }

    [Fact]
    public void Agent_LegacySessionFileMode_IsRefusedWhenDisabledForProduction()
    {
        // AUD-11: OptiBox.exe must refuse --session even when non-elevated; only test hosts
        // (Wc.Agent.exe / in-process tests) keep the legacy protocol.
        var savedBinding = AgentHost.CallerBindingRequired;
        var savedLegacy = AgentHost.LegacySessionFileModeAllowed;
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.LegacySessionFileModeAllowed = false;
        var session = Path.Combine(_root, "legacy-session");
        Directory.CreateDirectory(session);
        try
        {
            var bytes = Encoding.UTF8.GetBytes("[]");
            File.WriteAllBytes(Path.Combine(session, "jobs.json"), bytes);
            var code = AgentHost.Run(
            [
                "--session", session, BrokerIntegrity.JobsHashArg, BrokerIntegrity.HashHex(bytes),
                Wc.Core.Platform.UserContext.CurrentProcessSid(),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret(),
            ]);
            Assert.Equal(2, code);
            Assert.False(File.Exists(Path.Combine(session, "results.json")));
        }
        finally
        {
            AgentHost.CallerBindingRequired = savedBinding;
            AgentHost.LegacySessionFileModeAllowed = savedLegacy;
        }
    }

    [Fact]
    public void BrokerResponse_GuardsMalformedAndMissingPayloads()
    {
        // AUD-17: malformed or truncated agent JSON must become null, never an unhandled exception.
        Assert.Null(BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(null));
        Assert.Null(BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(""));
        Assert.Null(BrokerResponse.Parse<BrokerJobs.SimpleResultDto>("{not json"));
        Assert.Null(BrokerResponse.Parse<BrokerJobs.SimpleResultDto>("{\"Ok\":"));
        var parsed = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>("{\"Ok\":true,\"Detail\":\"done\"}");
        Assert.NotNull(parsed);
        Assert.True(parsed!.Ok);
        Assert.Equal("done", parsed.Detail);

        var result = new BrokerResult(true, false, null, null, 1)
        {
            AllResults = ["{\"Ok\":true,\"Detail\":\"first\"}", "{bad"],
        };
        Assert.NotNull(BrokerResponse.ParseAt<BrokerJobs.SimpleResultDto>(result, 0));
        Assert.Null(BrokerResponse.ParseAt<BrokerJobs.SimpleResultDto>(result, 1));
        Assert.Null(BrokerResponse.ParseAt<BrokerJobs.SimpleResultDto>(result, 2));
        Assert.Null(BrokerResponse.ParseAt<BrokerJobs.SimpleResultDto>(result, -1));
    }

    [Fact]
    public void Agent_KeylessJournal_RefusesDestructiveJobAtBatchEntry()
    {
        // AUD-07: Keyless (key exists but unreadable / not created) must block every non-read-only
        // capability, not only ApplyEngine's reversible path.
        var savedBinding = AgentHost.CallerBindingRequired;
        var savedMac = AgentHost.JournalMacFactory;
        var savedTrace = AgentHost.TraceFilePath;
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.JournalMacFactory = () => JournalMac.DegradedKeyless();
        AgentHost.TraceFilePath = Path.Combine(_root, "agent-trace.log");
        AgentHost.ResetEngineForTests();
        var session = Path.Combine(_root, "session");
        Directory.CreateDirectory(session);
        try
        {
            var jobs = JsonSerializer.Serialize(new[]
            {
                new
                {
                    Cap = "CleanExecute",
                    Payload = JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(
                        ["clean.test.no-such-rule"], "Permanent")),
                },
            });
            var bytes = Encoding.UTF8.GetBytes(jobs);
            File.WriteAllBytes(Path.Combine(session, "jobs.json"), bytes);
            var code = AgentHost.Run(
            [
                "--session", session, BrokerIntegrity.JobsHashArg, BrokerIntegrity.HashHex(bytes),
                Wc.Core.Platform.UserContext.CurrentProcessSid(),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret(),
            ]);

            Assert.Equal(1, code);
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(session, "results.json")));
            var result = doc.RootElement.GetProperty("Results")[0];
            Assert.False(result.GetProperty("Ok").GetBoolean());
            Assert.Contains("журнал целостности недоступен", result.GetProperty("Error").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            AgentHost.CallerBindingRequired = savedBinding;
            AgentHost.JournalMacFactory = savedMac;
            AgentHost.TraceFilePath = savedTrace;
            AgentHost.ResetEngineForTests();
        }
    }
}
