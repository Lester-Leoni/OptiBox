using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TestV3Installer;

/// <summary>
/// Plan v3 S11 / VM-13 synthetic test installer (runs ONLY on a disposable Windows VM).
/// Default run creates:
///   - %LOCALAPPDATA%\TestV3Installer\TestData.txt (plus a subfolder file);
///   - .lnk in the per-user Start Menu (and best-effort all-users Start Menu if writable);
///   - HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\TestV3Installer;
///   - scheduled task \TestV3InstallerDaily (schtasks, daily 12:00).
/// "/cleanup-test" removes ONLY our .lnk files and scheduled task, leaving folder and
/// Uninstall key behind (simulating an incomplete built-in uninstaller).
/// "/full-clean" removes everything created by this test app (used after the VM check).
/// Never accepts paths from arguments; only touches the fixed constants below.
/// </summary>
internal static class Program
{
    private const string AppFolderName = "TestV3Installer";
    private const string ShortcutName = "TestV3Installer.lnk";
    private const string TaskName = "TestV3InstallerDaily";
    private const string UninstallSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TestV3Installer";

    private static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);

    public static int Main(string[] args)
    {
        var mode = args.Length == 0 ? "install" : args[0].Trim().ToLowerInvariant();
        try
        {
            switch (mode)
            {
                case "install":
                    return Install();
                case "/cleanup-test":
                case "cleanup-test":
                    return CleanupTest();
                case "/full-clean":
                case "full-clean":
                    return FullClean();
                default:
                    Console.Error.WriteLine("Usage: TestV3Installer.exe [ /cleanup-test | /full-clean ]");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FATAL] {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static int Install()
    {
        var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName;
        var errors = new List<string>();

        try
        {
            Directory.CreateDirectory(DataDir);
            var dataFile = Path.Combine(DataDir, "TestData.txt");
            File.WriteAllText(dataFile, $"TestV3Installer payload created at {DateTime.UtcNow:O}\r\n");
            Directory.CreateDirectory(Path.Combine(DataDir, "Bin"));
            File.WriteAllText(Path.Combine(DataDir, "Bin", "component.dll.txt"), "synthetic component\r\n");
            Console.WriteLine($"[OK] data: {DataDir}");
        }
        catch (Exception ex) { errors.Add("data: " + ex.Message); }

        // Per-user Start Menu shortcut — non-elevated installers can always write here and S7's
        // "user-start" shortcut root captures it. Also try CommonPrograms best-effort.
        var userStart = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (!CreateShortcutSafe(Path.Combine(userStart, ShortcutName), exePath, errors))
            Console.WriteLine("[WARN] user shortcut failed (continuing)");
        var commonStart = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        if (commonStart.Length > 0)
            CreateShortcutSafe(Path.Combine(commonStart, ShortcutName), exePath, errors, bestEffort: true);

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(UninstallSubKey, writable: true);
            key.SetValue("DisplayName", "TestV3 Installer (OptiBox VM)");
            key.SetValue("DisplayVersion", "1.0.0");
            key.SetValue("Publisher", "OptiBox VM Acceptance");
            key.SetValue("InstallLocation", DataDir);
            key.SetValue("UninstallString", $"\"{exePath}\" /full-clean");
            Console.WriteLine("[OK] registry: HKCU Uninstall\\TestV3Installer");
        }
        catch (Exception ex) { errors.Add("registry: " + ex.Message); }

        var schRc = RunSchtasks(["/Create", "/TN", TaskName, "/TR", $"\"{exePath}\"", "/SC", "DAILY", "/ST", "12:00", "/F"]);
        if (schRc == 0) Console.WriteLine($"[OK] scheduled task: \\{TaskName}");
        else errors.Add($"schtasks /Create exit={schRc}");

        // Keep process alive briefly so Toolhelp process-tree tracking reliably observes it.
        Thread.Sleep(2000);

        Console.WriteLine(errors.Count == 0
            ? "RESULT: install simulated OK"
            : $"RESULT: install completed with {errors.Count} issue(s): {string.Join("; ", errors)}");
        return errors.Count == 0 ? 0 : 1;
    }

    private static int CleanupTest()
    {
        var errors = new List<string>();
        // Delete ONLY our two exact shortcut file paths — never user folders.
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            var dir = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var lnk = Path.Combine(dir, ShortcutName);
            try
            {
                if (File.Exists(lnk) && (File.GetAttributes(lnk) & FileAttributes.ReparsePoint) == 0)
                {
                    File.Delete(lnk);
                    Console.WriteLine($"[OK] removed shortcut: {lnk}");
                }
            }
            catch (Exception ex) { errors.Add("lnk: " + ex.Message); }
        }

        var rc = RunSchtasks(["/Delete", "/TN", TaskName, "/F"]);
        Console.WriteLine(rc == 0 ? $"[OK] removed task \\{TaskName}" : $"[WARN] task delete rc={rc} (may already be absent)");

        Console.WriteLine("RESULT: cleanup-test done — folder and Uninstall key intentionally LEFT behind");
        return 0;
    }

    private static int FullClean()
    {
        var rc = CleanupTest();
        try
        {
            Registry.CurrentUser.DeleteSubKey(UninstallSubKey, throwOnMissingSubKey: false);
            Console.WriteLine("[OK] removed HKCU Uninstall\\TestV3Installer");
        }
        catch (Exception ex) { Console.WriteLine($"[WARN] key delete: {ex.Message}"); }

        try
        {
            var full = Path.GetFullPath(DataDir);
            var expectedLeaf = AppFolderName;
            if (Directory.Exists(full)
                && string.Equals(Path.GetFileName(full), expectedLeaf, StringComparison.Ordinal)
                && string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                && (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0)
            {
                Directory.Delete(full, recursive: true);
                Console.WriteLine($"[OK] removed folder: {full}");
            }
        }
        catch (Exception ex) { Console.WriteLine($"[WARN] folder delete: {ex.Message}"); }
        return rc;
    }

    private static bool CreateShortcutSafe(string lnkPath, string targetExe, List<string> errors, bool bestEffort = false)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lnkPath)!);
            var shellType = Type.GetTypeFromProgID("WScript.Shell", throwOnError: false);
            if (shellType is null) { errors.Add("WScript.Shell ProgID missing"); return false; }
            object? shell = null, shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, [lnkPath])!;
                var st = shortcut.GetType();
                st.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, [targetExe]);
                st.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, [Path.GetDirectoryName(targetExe)!]);
                st.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcut, ["OptiBox VM-13 synthetic shortcut"]);
                st.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally
            {
                if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
            Console.WriteLine($"[OK] shortcut: {lnkPath}");
            return true;
        }
        catch (Exception ex)
        {
            if (!bestEffort) errors.Add("shortcut: " + ex.Message);
            else Console.WriteLine($"[INFO] all-users shortcut skipped ({ex.GetBaseException().Message})");
            return false;
        }
    }

    private static int RunSchtasks(IReadOnlyList<string> args)
    {
        var sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
        var sch = Path.Combine(sys32, "schtasks.exe");
        var psi = new ProcessStartInfo(File.Exists(sch) ? sch : "schtasks.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(15_000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return -1;
        }
        Task.WaitAll(new[] { so, se }, 5_000);
        var msg = (so.Result + se.Result).Trim();
        if (msg.Length > 0) Console.WriteLine("schtasks: " + msg.Replace('\r', ' ').Replace('\n', ' '));
        return p.ExitCode;
    }
}
