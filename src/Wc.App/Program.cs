using System.Diagnostics;
using System.Runtime.InteropServices;
using Wc.Core;
using Wc.Core.Elevation;
using Wc.Core.Localization;
using Wc.Core.Settings;

namespace Wc.App;

/// <summary>Durable crash/trace log (audit P0-4). Lives in the app data folder next to
/// the journal, survives restarts (the old %TEMP% file was DELETED at every start, so
/// every crash report vanished) and rotates at 1 MB keeping five generations.</summary>
internal static class CrashLog
{
    private const long MaxBytes = 1_000_000;

    public static string FilePath => Path.Combine(WcPaths.LogDir(), "app.log");

    public static void Write(string text)
    {
        try
        {
            Wc.Core.Platform.SafeFileOps.AppendLineRotated(
                FilePath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {text}",
                maxBytes: MaxBytes,
                keepRotated: 5);
        }
        catch { /* a broken log must never break the app */ }
    }
}

internal static class Program
{
    public static string CrashLogPath => CrashLog.FilePath;
    internal static string? LaunchTargetPath { get; set; }

    public static void Trace(string msg) => CrashLog.Write("ui: " + msg);

    /// <summary>Optional positional file/folder argument from Explorer context-menu verbs.
    /// Flags and their values are never interpreted as paths.</summary>
    internal static string? ExtractLaunchTarget(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (string.Equals(a, "--lang", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
            if (a.StartsWith('-')) continue;
            try
            {
                if (Directory.Exists(a)) return Path.GetFullPath(a);
                if (File.Exists(a)) return Path.GetFullPath(a);
            }
            catch { /* invalid path */ }
        }
        return null;
    }

    // Local\ = per logon session: two Windows sessions may each run their own copy, but
    // two instances in one session would race on the journal index and the restore points.
    private const string MutexName = @"Local\OptiBox.UI";
    private static Mutex? _instance;

    [STAThread]
    private static int Main(string[] args)
    {
        // alpha16: catalog validation is a headless verb and must stay side-effect free -
        // it runs before the language is loaded from settings and before WinForms starts.
        if (CatalogCheck.IsInvocation(args)) return CatalogCheck.Run(args);

        // P1-8: the language is decided before anything is drawn (or run in the agent),
        // so every message - including the ones the elevated side writes into results -
        // comes out in the same language. --lang en is a per-run override for testing.
        ApplyLanguage(args);

        // Isolated WUA COM worker spawned by an elevated agent (never by the user directly).
        if (args.Length > 0 && string.Equals(args[0], Wc.Core.Systems.OsUpdateWorker.Switch, StringComparison.Ordinal))
        {
            var workerCode = 3;
            var workerThread = new Thread(() => workerCode = Wc.Core.Systems.OsUpdateWorker.WorkerMain(args));
            workerThread.SetApartmentState(ApartmentState.MTA);
            workerThread.Start();
            workerThread.Join();
            return workerCode;
        }

        // W5: headless CLI (status/scan/clean/maintenance/updates/drivers/config) - no WinForms,
        // no single-instance mutex, before the agent check because "--agent" is a separate mode.
        if (Cli.CliRunner.IsInvocation(args)) return Cli.CliRunner.Run(args);

        // One file on the USB stick: the same exe, started elevated with --agent, is the
        // broker's helper. Decided before ANY WinForms initialisation; the agent work
        // runs on an MTA thread (COM Task Scheduler, WinRT PackageManager).
        if (AgentHost.IsAgentInvocation(args))
        {
            var code = 3;
            var worker = new Thread(() => code = AgentHost.Run(args));
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            worker.Join();
            return code;
        }

        if (!TryBecomeSingleInstance())
        {
            ActivateRunningInstance();
            return 0;
        }

        Application.ThreadException += (_, e) => ReportCrash("UI THREAD EXCEPTION", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("UNHANDLED: " + e.ExceptionObject);
        ApplicationConfiguration.Initialize();
        LaunchTargetPath = ExtractLaunchTarget(args);
        Trace("starting " + AppInfo.Title);
        // The autostart argument requests the tray; MainForm additionally requires opt-in.
        var startHidden = args.Any(a => string.Equals(a, AutoStart.TrayArgument, StringComparison.OrdinalIgnoreCase));
        Application.Run(new MainForm(startHidden));
        Trace("exited cleanly");
        return 0;
    }

    private static void ApplyLanguage(string[] args)
    {
        UiLanguage? forced = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                forced = Loc.Parse(args[i + 1]);
            else if (args[i].StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
                forced = Loc.Parse(args[i]["--lang=".Length..]);
        }
        Loc.SetLanguage(forced ?? Loc.Parse(SettingsStore.Load().Language));
    }

    private static bool TryBecomeSingleInstance()
    {
        try
        {
            _instance = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            return createdNew;
        }
        catch
        {
            return true; // an ACL/session problem must not lock the user out of the app
        }
    }

    /// <summary>Second launch = focus the running window instead of starting another
    /// UI+agent pair (audit P0-5).</summary>
    private static void ActivateRunningInstance()
    {
        var runningButHidden = false;
        try
        {
            var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "OptiBox");
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    if (p.Id == Environment.ProcessId) continue;
                    var handle = p.MainWindowHandle;
                    if (handle == IntPtr.Zero) { runningButHidden = true; continue; }
                    ShowWindow(handle, SwRestore);
                    SetForegroundWindow(handle);
                    return;
                }
            }
        }
        catch { /* fall through to the message */ }
        // P1-7: a window hidden in the tray has no MainWindowHandle - say where to look
        // instead of "уже запущен" with nothing on screen.
        MessageBox.Show(runningButHidden
                ? Loc.Tr($"{AppInfo.Title} уже запущен и свёрнут в трей. Значок — в области уведомлений (возможно, за стрелкой ^); двойной щелчок открывает окно.")
                : Loc.Tr($"{AppInfo.Title} уже запущен в этом сеансе Windows."),
            AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>A crash is shown AND written down: the old build closed silently.</summary>
    private static void ReportCrash(string where, Exception ex)
    {
        CrashLog.Write($"{where}: {ex}");
        try
        {
            MessageBox.Show(
                Loc.Tr($"{AppInfo.Title}: непредвиденная ошибка.\n\n{ex.GetType().Name}: {ex.Message}\n\n") +
                Loc.Tr($"Подробности записаны в файл:\n{CrashLog.FilePath}\n\n") +
                Loc.Tr("Окно можно закрыть и запустить приложение снова; уже записанные изменения остаются в журнале."),
                AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch { /* showing a dialog may fail too - the log is what matters */ }
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
