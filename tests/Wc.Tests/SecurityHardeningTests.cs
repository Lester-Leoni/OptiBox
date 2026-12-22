using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

public sealed class SecurityHardeningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-hardening-" + Guid.NewGuid().ToString("N"));

    public SecurityHardeningTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void SafeFileOps_RefusesJunctionDirectory_AndHardlinkTarget()
    {
        var outside = Path.Combine(_dir, "outside");
        var junction = Path.Combine(_dir, "junction");
        Directory.CreateDirectory(outside);

        var mkj = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junction}\" \"{outside}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        mkj!.WaitForExit();
        Assert.True(Directory.Exists(junction));

        Assert.Throws<UnauthorizedAccessException>(() =>
            SafeFileOps.WriteAllTextNoFollow(Path.Combine(junction, "evil.txt"), "data"));
        Assert.False(File.Exists(Path.Combine(outside, "evil.txt")));

        // Hardlink check: writing to a file with nNumberOfLinks > 1 must be refused
        var victim = Path.Combine(outside, "victim.txt");
        File.WriteAllText(victim, "ORIGINAL");
        var link = Path.Combine(_dir, "hardlink.txt");
        var mkh = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /H \"{link}\" \"{victim}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        mkh!.WaitForExit();
        if (File.Exists(link))
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                SafeFileOps.WriteAllTextNoFollow(link, "OVERWRITTEN"));
            Assert.Equal("ORIGINAL", File.ReadAllText(victim));

            Assert.Throws<UnauthorizedAccessException>(() =>
                SafeFileOps.AppendLineRotated(link, "APPENDED"));
            Assert.Equal("ORIGINAL", File.ReadAllText(victim));
        }
    }

    [Fact]
    public void SafeFileOps_AppendLineRotated_RotatesOnLimit()
    {
        var log = Path.Combine(_dir, "test.log");
        for (var i = 0; i < 10; i++)
            SafeFileOps.AppendLineRotated(log, new string('x', 80), maxBytes: 200, keepRotated: 2);

        Assert.True(File.Exists(log));
        Assert.True(File.Exists(log + ".1"));
        Assert.False(File.Exists(log + ".3"));
    }

    [Theory]
    [InlineData(@"C:\Users\tester\AppData\Local\Temp\~DF1234.tmp", true)]
    [InlineData(@"C:\Users\tester\AppData\Local\Temp\~$doc.tmp", true)]
    [InlineData(@"C:\Users\tester\AppData\Local\Temp\FOO~1.TMP", false)]
    [InlineData(@"C:\Users\ADMINI~1\AppData\Local\Temp\x.tmp", false)]
    public void DeletionPathPolicy_IsAllowedFile_HandlesTildeTempFilesVsShort83(string path, bool expected)
    {
        Assert.Equal(expected, DeletionPathPolicy.IsAllowedFile(path, out _));
    }

    [Fact]
    public void PathResolver_ExpandsTmpdirWithout83Segments()
    {
        var resolved = PathResolver.Resolve("${TMPDIR}");
        Assert.True(DeletionPathPolicy.IsAllowed(resolved, out var reason), reason);
    }

    [Fact]
    public void ApplyEngine_ParseRegType_SupportsBinary()
    {
        Assert.Equal(RegistryValueKind.Binary, ApplyEngine.ParseRegType("binary"));
    }

    [Fact]
    public void CatalogValidator_RejectsVariablesInRegistryPath()
    {
        const string json = """
        {
          "$schemaVersion": 1,
          "category": "privacy",
          "entries": [
            {
              "id": "privacy.test.regvar",
              "category": "privacy",
              "title": "Test",
              "risk": "low",
              "defaultSelected": false,
              "requiresAdmin": false,
              "verification": { "evidence": "t", "verifiedAt": "2026-11-30", "references": [] },
              "payload": [
                { "op": "registry", "path": "${HOME}\\Software\\Test", "name": "X", "type": "dword", "value": "1" }
              ]
            }
          ]
        }
        """;
        var report = CatalogValidator.ValidateCatalogText(json, "test.json");
        Assert.False(report.Ok);
        Assert.Contains(report.Issues, i => i.Code == "registry-path");
    }

    [Fact]
    public void ServiceManager_RestoreCore_RefusesProtectedServiceDisable()
    {
        var data = new ServiceOpData("WinDefend", (int)ServiceStartType.Disabled, false, false);
        Assert.Throws<InvalidOperationException>(() => ServiceManager.RestoreCore(data));
    }

    [Fact]
    public void AgentHost_RefusesJunctionSessionDir()
    {
        var real = Path.Combine(_dir, "real-session");
        var junction = Path.Combine(_dir, "junction-session");
        Directory.CreateDirectory(real);
        var bytes = "[]"u8.ToArray();
        File.WriteAllBytes(Path.Combine(real, "jobs.json"), bytes);

        var mkj = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junction}\" \"{real}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        mkj!.WaitForExit();

        var code = AgentHost.Run(["--session", junction, BrokerIntegrity.JobsHashArg,
            BrokerIntegrity.HashHex(bytes), UserContext.CurrentProcessSid(),
            "--parent-pid", "1234", "--parent-secret", BrokerIntegrity.NewParentSecret()]);
        Assert.Equal(4, code);
    }

    [Fact]
    public void FileScanner_StopsEarlyWhenCancelled()
    {
        var scanDir = Path.Combine(_dir, "scan");
        Directory.CreateDirectory(scanDir);
        for (var i = 0; i < 10; i++)
            File.WriteAllText(Path.Combine(scanDir, $"f{i}.tmp"), "123");

        var calls = 0;
        var (files, _) = FileScanner.Scan(scanDir, 0, cancelled: () => ++calls >= 3);
        Assert.True(files.Count < 10);
    }

    [NonElevatedFact]
    public void BrokerJobRunner_UsesNamedPipe_WithoutCreatingTempSessionDirs()
    {
        var agent = Path.Combine(AppContext.BaseDirectory, "Wc.Agent.exe");
        Assert.True(File.Exists(agent), $"agent missing: {agent}");

        var tempRoot = Path.GetTempPath();
        var beforeDirs = Directory.GetDirectories(tempRoot, "wc-broker-*").ToHashSet(StringComparer.OrdinalIgnoreCase);

        string? seenToken = null;
        var payload = JsonSerializer.Serialize(new BrokerJobs.ApplyPayload("privacy.personalization.tailored"));
        var res = BrokerJobRunner.RunJobs(
            agent,
            [new BrokerJobRunner.JobRequest(WcCapability.PlanCatalogEntry, payload)],
            elevate: false,
            timeoutMs: 120_000,
            sessionStarted: token => seenToken = token);

        Assert.True(res.Ok, $"pipe broker failed: {res.Error}");
        Assert.NotNull(seenToken);
        Assert.True(ProgressFile.IsPipeSession(seenToken));
        Assert.False(ProgressFile.SessionActive(seenToken));

        var afterDirs = Directory.GetDirectories(tempRoot, "wc-broker-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
        afterDirs.ExceptWith(beforeDirs);
        Assert.Empty(afterDirs);
    }

    [Fact]
    public void BrokerLiveSession_PipeProgressAndCancel_RoundTrip()
    {
        var pipeName = "OptiBox-Test-" + Guid.NewGuid().ToString("N");
        var token = PipeProtocol.PipePrefix + pipeName;
        var session = BrokerLiveSession.Register(pipeName);
        var cancelNotified = false;
        session.AttachCancelHandler(() => cancelNotified = true);

        try
        {
            Assert.True(ProgressFile.IsPipeSession(token));
            Assert.True(ProgressFile.SessionActive(token));

            var expected = new ProgressState(3, 1, "CleanAnalyze", "scan", 10, 100, false, DateTime.UtcNow);
            ProgressFile.Write(token, expected);
            var read = ProgressFile.Read(token);
            Assert.NotNull(read);
            Assert.Equal("CleanAnalyze", read!.Current);
            Assert.Equal(10, read.StepDone);

            Assert.False(ProgressFile.CancelRequested(token));
            Assert.True(ProgressFile.RequestCancel(token));
            Assert.True(cancelNotified);
            Assert.True(ProgressFile.CancelRequested(token));
        }
        finally
        {
            BrokerLiveSession.Unregister(pipeName);
        }

        Assert.False(ProgressFile.SessionActive(token));
    }

    [Fact]
    public void BinarySecurity_EvaluatesProgramFilesAndAcls()
    {
        var pfDir = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.True(BinarySecurity.IsInstalledInProgramFiles(Path.Combine(pfDir, "OptiBox", "OptiBox.exe")));
        Assert.False(BinarySecurity.IsInstalledInProgramFiles(Path.Combine(_dir, "OptiBox.exe")));

        var userFile = Path.Combine(_dir, "portable.exe");
        File.WriteAllText(userFile, "stub");
        Assert.False(BinarySecurity.HasAdminOnlyWriteAcl(userFile));

        var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
        if (File.Exists(notepad))
            Assert.True(BinarySecurity.HasAdminOnlyWriteAcl(notepad));
    }

    [Fact]
    public void SelfCheck_IncludesInstallationStatusLine()
    {
        var report = SelfCheck.Collect(dataRoot: _dir, includeRestorePoints: false);
        var text = report.ToPlainText();
        Assert.False(string.IsNullOrWhiteSpace(report.BinaryStatus));
        Assert.True(
            text.Contains("установка:", StringComparison.Ordinal) || text.Contains("installation:", StringComparison.Ordinal),
            $"Expected installation line in SelfCheck output, got:\n{text}");
    }

    [LiveFact("WC_RUN_LIVE_TESTS")]
    public async Task InstallerScript_CopiesBinaryAndUninstallsCleanly()
    {
        string? repoRoot = null;
        var cur = new DirectoryInfo(AppContext.BaseDirectory);
        while (cur is not null)
        {
            if (File.Exists(Path.Combine(cur.FullName, "install.ps1")))
            {
                repoRoot = cur.FullName;
                break;
            }
            cur = cur.Parent;
        }
        Assert.NotNull(repoRoot);
        var installer = Path.Combine(repoRoot!, "install.ps1");

        var dummyExe = Path.Combine(_dir, "OptiBox.exe");
        File.WriteAllBytes(dummyExe, [0x4D, 0x5A, 0x90, 0x00]); // minimal PE stub bytes
        var targetDir = Path.Combine(_dir, "InstalledApp");
        var startMenuDir = Path.Combine(_dir, "StartMenu");

        static async Task<(int Exit, string StdErr)> RunPs(string arguments)
        {
            var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            using var child = p;
            var error = child.StandardError.ReadToEndAsync();
            var output = child.StandardOutput.ReadToEndAsync();
            if (!child.WaitForExit(30_000))
            {
                child.Kill(entireProcessTree: true);
                throw new TimeoutException("Isolated installer test exceeded 30 seconds.");
            }
            return (child.ExitCode, (await error) + (await output));
        }

        var (installCode, installErr) = await RunPs(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{installer}\" -SourceExe \"{dummyExe}\" -TargetDir \"{targetDir}\" -StartMenuDir \"{startMenuDir}\" -SkipAcl -NoRegistry -NoShortcuts");
        Assert.True(installCode == 0, $"install.ps1 failed ({installCode}): {installErr}");
        Assert.True(File.Exists(Path.Combine(targetDir, "OptiBox.exe")));
        Assert.True(File.Exists(Path.Combine(targetDir, "install.ps1")));
        Assert.True(File.Exists(Path.Combine(targetDir, ".optibox-install.json")));
        Assert.False(Directory.Exists(startMenuDir));
        var sentinel = Path.Combine(targetDir, "user-owned.txt");
        File.WriteAllText(sentinel, "preserve me");

        var (uninstallCode, uninstallErr) = await RunPs(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{installer}\" -Uninstall -TargetDir \"{targetDir}\" -StartMenuDir \"{startMenuDir}\" -SkipAcl -NoRegistry -NoShortcuts");
        Assert.True(uninstallCode == 0, $"install.ps1 -Uninstall failed ({uninstallCode}): {uninstallErr}");
        Assert.Equal("preserve me", File.ReadAllText(sentinel));
        Assert.False(File.Exists(Path.Combine(targetDir, "OptiBox.exe")));
        Assert.False(File.Exists(Path.Combine(targetDir, "install.ps1")));
        Assert.False(File.Exists(Path.Combine(targetDir, ".optibox-install.json")));
        Assert.False(Directory.Exists(startMenuDir));
        var (foreignCode, _) = await RunPs(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{installer}\" -Uninstall -TargetDir \"{targetDir}\" -SkipAcl -NoRegistry -NoShortcuts");
        Assert.NotEqual(0, foreignCode);
        Assert.Equal("preserve me", File.ReadAllText(sentinel));

        // Verify reinstall and uninstall still succeed if an owned Start Menu shortcut was deleted by the user.
        var shortcutTargetDir = Path.Combine(_dir, "InstalledWithMenu");
        var menuLink = Path.Combine(startMenuDir, "OptiBox.lnk");
        var (menuInstallCode, menuInstallErr) = await RunPs(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{installer}\" -SourceExe \"{dummyExe}\" -TargetDir \"{shortcutTargetDir}\" -StartMenuDir \"{startMenuDir}\" -SkipAcl -NoRegistry");
        Assert.True(menuInstallCode == 0, $"shortcut install failed ({menuInstallCode}): {menuInstallErr}");
        Assert.True(File.Exists(menuLink));

        File.Delete(menuLink);
        var (reinstallCode, reinstallErr) = await RunPs(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{installer}\" -SourceExe \"{dummyExe}\" -TargetDir \"{shortcutTargetDir}\" -StartMenuDir \"{startMenuDir}\" -SkipAcl -NoRegistry");
        Assert.True(reinstallCode == 0, $"reinstall after deleted shortcut failed ({reinstallCode}): {reinstallErr}");
        Assert.True(File.Exists(menuLink));

        File.Delete(menuLink);
        var (menuUninstallCode, menuUninstallErr) = await RunPs(
            $"-NoProfile -ExecutionPolicy Bypass -File \"{installer}\" -Uninstall -TargetDir \"{shortcutTargetDir}\" -StartMenuDir \"{startMenuDir}\" -SkipAcl -NoRegistry");
        Assert.True(menuUninstallCode == 0, $"uninstall after deleted shortcut failed ({menuUninstallCode}): {menuUninstallErr}");
        Assert.False(Directory.Exists(shortcutTargetDir));
    }

    [Fact]
    public void SafeDeleter_AuditLog_DoesNotOverwriteHardlinkedTarget()
    {
        var auditDir = Path.Combine(_dir, "audit");
        Directory.CreateDirectory(auditDir);
        var victim = Path.Combine(_dir, "victim.txt");
        File.WriteAllText(victim, "ORIGINAL");
        var auditFile = Path.Combine(auditDir, "deletion-audit.jsonl");

        var mkh = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /H \"{auditFile}\" \"{victim}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        mkh!.WaitForExit();

        var deleter = new SafeDeleter(auditDir);
        var victimTrash = Path.Combine(_dir, "temp.tmp");
        File.WriteAllText(victimTrash, "bye");
        deleter.Delete(victimTrash, DeleteMode.Permanent, "clean.test", Guid.NewGuid());

        Assert.Equal("ORIGINAL", File.ReadAllText(victim));
    }

    [Fact]
    public void AgentHost_BatchDeadline_AccountsForComponentCleanup()
    {
        var baseLimit = TimeSpan.FromMinutes(9);
        var computed = AgentHost.ComputeBatchDeadline(baseLimit, [(nameof(WcCapability.ComponentCleanup), "{}")]);
        Assert.Equal(baseLimit + TimeSpan.FromSeconds(AgentHost.HelperBudgetSeconds), computed);
    }

    [Fact]
    public async Task PreElevationBootstrapper_RejectsUnsignedAndTamperedPackagesWithoutElevation()
    {
        string? repoRoot = null;
        var cur = new DirectoryInfo(AppContext.BaseDirectory);
        while (cur is not null)
        {
            if (File.Exists(Path.Combine(cur.FullName, "setup.ps1")))
            {
                repoRoot = cur.FullName;
                break;
            }
            cur = cur.Parent;
        }
        Assert.NotNull(repoRoot);

        var pkgDir = Path.Combine(_dir, "pkg");
        Directory.CreateDirectory(pkgDir);
        var exePath = Path.Combine(pkgDir, "OptiBox.exe");
        var installerPath = Path.Combine(pkgDir, "install.ps1");
        var setupPath = Path.Combine(pkgDir, "setup.ps1");
        var licensePath = Path.Combine(pkgDir, "LICENSE");
        var noticesPath = Path.Combine(pkgDir, "THIRD_PARTY_NOTICES.txt");
        var wingetPath = Path.Combine(pkgDir, "WinGet-NOTICES.txt");
        var manifestPath = Path.Combine(pkgDir, "OptiBox-release.json");

        // Build a minimal PE with VersionInfo matching manifest.version using the test assembly's existing native/exe copy?
        // Easier: use real built OptiBox.exe if present in repo, else copy testhost/Wc.App output.
        var builtExe = Directory.GetFiles(Path.Combine(repoRoot!, "src", "Wc.App", "bin"), "OptiBox.exe", SearchOption.AllDirectories)
            .FirstOrDefault();
        Assert.True(builtExe is not null && File.Exists(builtExe), "OptiBox.exe build output must exist for pre-elevation verification test");
        File.Copy(builtExe!, exePath);
        File.Copy(Path.Combine(repoRoot!, "install.ps1"), installerPath);
        File.Copy(Path.Combine(repoRoot!, "setup.ps1"), setupPath);
        File.Copy(Path.Combine(repoRoot!, "LICENSE"), licensePath);
        File.Copy(Path.Combine(repoRoot!, "THIRD_PARTY_NOTICES.txt"), noticesPath);
        File.WriteAllText(wingetPath, "WinGet notices stub");

        var version = FileVersionInfo.GetVersionInfo(exePath).ProductVersion!;
        static string Sha256(string p) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)));

        var manifestObj = new
        {
            schema = 1,
            product = "OptiBox",
            version,
            tests = new { passed = 784, failed = 0, skipped = 10 },
            signer = "",
            developmentSignature = true,
            publicRelease = false,
            releaseChannel = "test",
            files = new Dictionary<string, string>
            {
                ["OptiBox.exe"] = Sha256(exePath),
                ["install.ps1"] = Sha256(installerPath),
                ["setup.ps1"] = Sha256(setupPath),
                ["LICENSE"] = Sha256(licensePath),
                ["THIRD_PARTY_NOTICES.txt"] = Sha256(noticesPath),
                ["WinGet-NOTICES.txt"] = Sha256(wingetPath),
            },
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestObj));
        var manifestSha = Sha256(manifestPath);

        static async Task<(int Exit, string Output)> RunPs(string arguments)
        {
            var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            using var child = p;
            var err = child.StandardError.ReadToEndAsync();
            var outp = child.StandardOutput.ReadToEndAsync();
            Assert.True(child.WaitForExit(30_000));
            return (child.ExitCode, (await err) + (await outp));
        }

        // 1. No trust anchor -> rejected before elevation.
        var (noPinExit, _) = await RunPs($"-NoProfile -ExecutionPolicy Bypass -File \"{setupPath}\" -VerifyOnly");
        Assert.NotEqual(0, noPinExit);

        // 2. Public install without -AllowDevInstall -> rejected before elevation (test/unsigned build).
        var (pubExit, _) = await RunPs($"-NoProfile -ExecutionPolicy Bypass -File \"{setupPath}\" -VerifyOnly -ExpectedManifestSha256 {manifestSha}");
        Assert.NotEqual(0, pubExit);

        // 3. Explicit -AllowDevInstall + -ExpectedManifestSha256 -> verified before elevation without admin.
        var (devOkExit, devOkOut) = await RunPs($"-NoProfile -ExecutionPolicy Bypass -File \"{setupPath}\" -VerifyOnly -AllowDevInstall -ExpectedManifestSha256 {manifestSha}");
        Assert.True(devOkExit == 0, devOkOut);

        // 4. Tamper install.ps1 -> rejected before elevation even with -AllowDevInstall and original manifest pin.
        File.AppendAllText(installerPath, "\n# tampered\n");
        var (tamperExit, _) = await RunPs($"-NoProfile -ExecutionPolicy Bypass -File \"{setupPath}\" -VerifyOnly -AllowDevInstall -ExpectedManifestSha256 {manifestSha}");
        Assert.NotEqual(0, tamperExit);
    }
}
