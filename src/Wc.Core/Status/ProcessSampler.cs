using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Wc.Core.Platform;

namespace Wc.Core.Status;

/// <summary>W2: process sampler with CPU deltas, image path and signature status. CPU percent is
/// measured between two snapshots over real elapsed wall time (100% = all cores saturated), so the
/// caller should run it off the UI thread. PIDs are keyed together with the start time, which
/// closes the PID-reuse race. Signature checks run once per unique image path after CPU sampling
/// and are cached briefly by (path, size, mtime).</summary>
public static partial class ProcessSampler
{
    private static readonly TimeSpan SignatureCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, (long Size, long LastWriteTicks, DateTime ExpiresUtc, string Label)> SignatureCache =
        new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?:^|,\s*)O\s*=\s*""?Microsoft Corporation""?(?:,|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MicrosoftOrgPattern();

    public static IReadOnlyList<ProcessRow> Sample(int max = 300, int intervalMs = 200)
    {
        intervalMs = Math.Clamp(intervalMs, 50, 2000);
        var sw = Stopwatch.StartNew();
        var first = Snapshot();
        Thread.Sleep(intervalMs);
        var second = Snapshot();
        var wallMs = Math.Max(1.0, sw.Elapsed.TotalMilliseconds);
        var cores = Math.Max(1, Environment.ProcessorCount);
        var rows = new List<ProcessRow>();
        foreach (var (key, b) in second)
        {
            if (!first.TryGetValue(key, out var a)) continue;
            var deltaMs = Math.Max(0, (b.Total - a.Total).TotalMilliseconds);
            var cpu = Math.Clamp(deltaMs / (wallMs * cores) * 100.0, 0, 100);
            rows.Add(b.Row with { CpuPercent = Math.Round(cpu, 1) });
        }
        var top = rows.OrderByDescending(r => r.CpuPercent)
            .ThenByDescending(r => r.WorkingSetBytes)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(max, 1, 2000)).ToArray();

        // Check signatures ONLY once per unique path on the final list (never twice per process
        // inside the CPU sampling window, which previously distorted wallMs).
        for (var i = 0; i < top.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(top[i].ImagePath)) continue;
            top[i] = top[i] with { Signature = SignatureOfCached(top[i].ImagePath) };
        }
        return top;
    }

    private static string SignatureOfCached(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return "";
            var now = DateTime.UtcNow;
            if (SignatureCache.TryGetValue(path, out var cached)
                && cached.ExpiresUtc > now
                && cached.Size == info.Length
                && cached.LastWriteTicks == info.LastWriteTimeUtc.Ticks)
                return cached.Label;
            var label = SignatureOf(path);
            if (SignatureCache.Count > 2048) SignatureCache.Clear();
            SignatureCache[path] = (info.Length, info.LastWriteTimeUtc.Ticks, now + SignatureCacheTtl, label);
            return label;
        }
        catch { return Loc.Tr("н/д"); }
    }

    private static Dictionary<(int Pid, DateTime? Start), (ProcessRow Row, TimeSpan Total)> Snapshot()
    {
        var map = new Dictionary<(int, DateTime?), (ProcessRow, TimeSpan)>();
        Process[] all;
        try { all = Process.GetProcesses(); }
        catch { return map; }
        foreach (var p in all)
        {
            try
            {
                var name = SafeName(p);
                DateTime? started = null;
                try { started = p.StartTime.ToUniversalTime(); } catch { /* protected process */ }
                long ws = 0, priv = 0;
                try { ws = p.WorkingSet64; } catch { }
                try { priv = p.PrivateMemorySize64; } catch { }
                var total = TimeSpan.Zero;
                try { total = p.TotalProcessorTime; } catch { }
                var path = SafePath(p);
                map[(p.Id, started)] = (new ProcessRow(p.Id, name, ws, priv, started,
                    ProcessService.IsProtectedName(name), 0, path, ""), total);
            }
            catch { /* process exited while enumerating */ }
            finally { p.Dispose(); }
        }
        return map;
    }

    private static string SafeName(Process p)
    {
        try { return p.ProcessName; } catch { return "?"; }
    }

    private static string SafePath(Process p)
    {
        try { return p.MainModule?.FileName ?? ""; } catch { return ""; }
    }

    /// <summary>Best-effort signature label: Microsoft / signed / unsigned / n/a. Never throws.</summary>
    internal static string SignatureOf(string path) => SignatureOfCore(path, VerifyTrustOffline);

    /// <summary>Plan v3 S7: public read-only signature status for an installer path preview.</summary>
    public static string SignatureStatusForPath(string path) => SignatureOf(path);

    internal static bool IsMicrosoftSubject(string? subject) =>
        !string.IsNullOrWhiteSpace(subject) && MicrosoftOrgPattern().IsMatch(subject);

    internal static string SignatureOfCore(string path, Func<string, bool> verifyTrust)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";
        if (SafeFileOps.IsReparsePoint(path)) return Loc.Tr("н/д");
        var trusted = false;
        try { trusted = verifyTrust(path); }
        catch { trusted = false; }
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            var subject = cert?.Subject ?? "";
            if (!trusted) return Loc.Tr("Подпись недоверенная");
            return IsMicrosoftSubject(subject)
                ? Loc.Tr("Microsoft")
                : Loc.Tr("Подпись проверена");
        }
        catch (CryptographicException)
        {
            // Windows system binaries are frequently catalog-signed (.cat) with no embedded
            // PE certificate; WinVerifyTrust already checked the catalog signature above.
            return trusted ? Loc.Tr("Подпись проверена") : Loc.Tr("Без подписи");
        }
        catch
        {
            return Loc.Tr("н/д");
        }
    }

    /// <summary>Offline Authenticode verification via WinVerifyTrust (signature + chain to a
    /// trusted root, cache-only URL retrieval, no network revocation delay).</summary>
    internal static bool VerifyTrustOffline(string filePath)
    {
        if (SafeFileOps.IsReparsePoint(filePath)) return false;
        var actionId = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        using var fs = SafeFileOps.OpenLocalRead(filePath);
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath,
            hFile = fs.SafeFileHandle.DangerousGetHandle(),
        };
        var filePtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(
            System.Runtime.InteropServices.Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(fileInfo, filePtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,          // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE — offline process list must not block on CRL/OCSP
                dwUnionChoice = 1,       // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1,       // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x1000,    // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            var status = WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
            data.dwStateAction = 2;      // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
            return status == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.DestroyStructure<WINTRUST_FILE_INFO>(filePtr);
            System.Runtime.InteropServices.Marshal.FreeHGlobal(filePtr);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [System.Runtime.InteropServices.DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);
}
