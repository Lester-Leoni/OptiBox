using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Wc.Core.Platform;

namespace Wc.Core.Clean;

// ---------------- F2: Browser extensions inventory (read-only) ----------------

public sealed record BrowserExtensionRow(
    string Browser,
    string Id,
    string Name,
    string Version,
    int PermissionCount,
    bool SideloadedOrUnpacked,
    string SettingsUri);

/// <summary>F2: read-only inventory of installed Chrome/Edge/Brave/Firefox extensions.
/// Never modifies or deletes browser profiles; opens the browser's extensions page for removal.</summary>
public static class BrowserExtensionsService
{
    private const long MaxJsonBytes = 4 * 1024 * 1024;

    public static IReadOnlyList<BrowserExtensionRow> ReadAll()
    {
        var list = new List<BrowserExtensionRow>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        ScanChromium("Chrome", Path.Combine(local, @"Google\Chrome\User Data\Default\Extensions"), "chrome://extensions", list);
        ScanChromium("Edge", Path.Combine(local, @"Microsoft\Edge\User Data\Default\Extensions"), "edge://extensions", list);
        ScanChromium("Brave", Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data\Default\Extensions"), "brave://extensions", list);
        ScanFirefox(Path.Combine(roaming, @"Mozilla\Firefox\Profiles"), list);

        return list.OrderBy(r => r.Browser, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static BrowserExtensionRow? ParseChromiumManifest(string browser, string extId, string fallbackVersion,
        string json, string settingsUri, bool unpacked = false)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var name = root.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? extId : extId;
            if (name.StartsWith("__MSG_", StringComparison.Ordinal)) name = extId;
            var version = root.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String ? vEl.GetString() ?? fallbackVersion : fallbackVersion;
            var perms = 0;
            if (root.TryGetProperty("permissions", out var pEl) && pEl.ValueKind == JsonValueKind.Array) perms += pEl.GetArrayLength();
            if (root.TryGetProperty("host_permissions", out var hEl) && hEl.ValueKind == JsonValueKind.Array) perms += hEl.GetArrayLength();
            return new BrowserExtensionRow(browser, extId, name, version, perms, unpacked, settingsUri);
        }
        catch (JsonException) { return null; }
    }

    internal static IReadOnlyList<BrowserExtensionRow> ParseFirefoxExtensionsJson(string json)
    {
        var result = new List<BrowserExtensionRow>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("addons", out var addons) || addons.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var a in addons.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                var type = a.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
                if (!type.Equals("extension", StringComparison.OrdinalIgnoreCase)) continue;
                var location = a.TryGetProperty("location", out var lEl) ? lEl.GetString() ?? "" : "";
                if (location.Equals("app-builtin", StringComparison.OrdinalIgnoreCase)) continue;
                var id = a.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var version = a.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? "" : "";
                var name = id;
                if (a.TryGetProperty("defaultLocale", out var loc) && loc.ValueKind == JsonValueKind.Object
                    && loc.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                    name = nEl.GetString() ?? id;
                var sideloaded = location.Contains("system", StringComparison.OrdinalIgnoreCase)
                    || location.Contains("sideload", StringComparison.OrdinalIgnoreCase);
                var perms = 0;
                if (a.TryGetProperty("userPermissions", out var up) && up.ValueKind == JsonValueKind.Object
                    && up.TryGetProperty("permissions", out var pl) && pl.ValueKind == JsonValueKind.Array)
                    perms = pl.GetArrayLength();
                result.Add(new BrowserExtensionRow("Firefox", id, name, version, perms, sideloaded, "about:addons"));
            }
        }
        catch (JsonException) { }
        return result;
    }

    private static void ScanChromium(string browser, string extRoot, string uri, List<BrowserExtensionRow> sink)
    {
        try
        {
            if (!Directory.Exists(extRoot) || SafeFileOps.IsReparsePoint(extRoot)) return;
            foreach (var idDir in Directory.EnumerateDirectories(extRoot).Take(200))
            {
                if (SafeFileOps.IsReparsePoint(idDir)) continue;
                var id = Path.GetFileName(idDir);
                string? bestVer = null;
                try
                {
                    bestVer = Directory.EnumerateDirectories(idDir)
                        .Where(d => !SafeFileOps.IsReparsePoint(d))
                        .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                }
                catch { continue; }
                if (bestVer is null) continue;
                var manifestPath = Path.Combine(bestVer, "manifest.json");
                if (!File.Exists(manifestPath) || SafeFileOps.IsReparsePoint(manifestPath)) continue;
                try
                {
                    var json = SafeFileOps.ReadAllTextNoFollowLimited(manifestPath, MaxJsonBytes, Encoding.UTF8);
                    var row = ParseChromiumManifest(browser, id, Path.GetFileName(bestVer), json, uri);
                    if (row is not null) sink.Add(row);
                }
                catch { /* skip unreadable extension */ }
            }
        }
        catch { /* browser not installed */ }
    }

    private static void ScanFirefox(string profilesRoot, List<BrowserExtensionRow> sink)
    {
        try
        {
            if (!Directory.Exists(profilesRoot) || SafeFileOps.IsReparsePoint(profilesRoot)) return;
            foreach (var profile in Directory.EnumerateDirectories(profilesRoot).Take(16))
            {
                if (SafeFileOps.IsReparsePoint(profile)) continue;
                var extJson = Path.Combine(profile, "extensions.json");
                if (!File.Exists(extJson) || SafeFileOps.IsReparsePoint(extJson)) continue;
                try
                {
                    var json = SafeFileOps.ReadAllTextNoFollowLimited(extJson, MaxJsonBytes, Encoding.UTF8);
                    sink.AddRange(ParseFirefoxExtensionsJson(json));
                }
                catch { }
            }
        }
        catch { }
    }
}

// ---------------- F3: Safe SQLite VACUUM for closed browsers (winsqlite3.dll) ----------------

public sealed record VacuumDbResult(string Path, bool Ok, long BytesBefore, long BytesAfter, string Detail);

/// <summary>F3: compacts closed browser SQLite databases using Windows built-in winsqlite3.dll
/// (zero external NuGet deps). Always verifies SQLite header, refuses running browsers, creates a
/// consistent backup, runs VACUUM and retains the backup on any post-backup failure.</summary>
public static class BrowserDatabaseVacuumService
{
    private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();
    private const long MaxDbBytes = 512L * 1024 * 1024;

    public static bool IsValidSqliteHeader(ReadOnlySpan<byte> header) =>
        header.Length >= SqliteMagic.Length && header[..SqliteMagic.Length].SequenceEqual(SqliteMagic);

    public static IReadOnlyList<(string Browser, string ProcessName, string DbPath)> DiscoverDatabases()
    {
        var list = new List<(string, string, string)>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        void AddIfExists(string browser, string proc, string path)
        {
            try
            {
                if (File.Exists(path) && !SafeFileOps.IsReparsePoint(path))
                    list.Add((browser, proc, path));
            }
            catch { }
        }

        foreach (var (browser, proc, baseRel) in new[]
        {
            ("Chrome", "chrome", @"Google\Chrome\User Data\Default"),
            ("Edge", "msedge", @"Microsoft\Edge\User Data\Default"),
            ("Brave", "brave", @"BraveSoftware\Brave-Browser\User Data\Default"),
        })
        {
            var dir = Path.Combine(local, baseRel);
            foreach (var name in new[] { "History", "Favicons", "Web Data", "Cookies", @"Network\Cookies" })
                AddIfExists(browser, proc, Path.Combine(dir, name));
        }

        try
        {
            var ffRoot = Path.Combine(roaming, @"Mozilla\Firefox\Profiles");
            if (Directory.Exists(ffRoot) && !SafeFileOps.IsReparsePoint(ffRoot))
            {
                foreach (var prof in Directory.EnumerateDirectories(ffRoot).Take(8))
                {
                    if (SafeFileOps.IsReparsePoint(prof)) continue;
                    foreach (var name in new[] { "places.sqlite", "cookies.sqlite", "favicons.sqlite" })
                        AddIfExists("Firefox", "firefox", Path.Combine(prof, name));
                }
            }
        }
        catch { }
        return list;
    }

    public static bool IsProcessRunning(string processName)
    {
        var procs = Process.GetProcessesByName(processName);
        try { return procs.Length > 0; }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    private static readonly SemaphoreSlim VacuumGate = new(1, 1);

    public static VacuumDbResult VacuumFile(string dbPath, string processName)
    {
        if (!VacuumGate.Wait(0)) return new(dbPath, false, 0, 0, Loc.Tr("Сжатие уже выполняется."));
        try { return VacuumCore(dbPath, processName); }
        finally { VacuumGate.Release(); }
    }

    internal static VacuumDbResult VacuumCore(string dbPath, string processName, Action? afterBackup = null)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !Path.IsPathFullyQualified(dbPath))
            return new(dbPath, false, 0, 0, Loc.Tr("Некорректный путь к базе данных."));
        if (IsProcessRunning(processName))
            return new(dbPath, false, 0, 0, Loc.Tr($"Браузер ({processName}) запущен — сжатие пропущено."));
        if (SafeFileOps.IsReparsePoint(dbPath) || !File.Exists(dbPath))
            return new(dbPath, false, 0, 0, Loc.Tr("Файл базы данных недоступен или является ссылкой."));

        long before;
        try
        {
            using var fs = SafeFileOps.OpenLocalRead(dbPath);
            before = fs.Length;
            if (before < SqliteMagic.Length || before > MaxDbBytes)
                return new(dbPath, false, before, before, Loc.Tr("Размер файла базы данных вне допустимых границ."));
            Span<byte> header = stackalloc byte[16];
            if (fs.Read(header) < 16 || !IsValidSqliteHeader(header))
                return new(dbPath, false, before, before, Loc.Tr("Файл не является корректной базой SQLite."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(dbPath, false, 0, 0, ex.Message);
        }

        var backupPath = $"{dbPath}.{Guid.NewGuid():N}.optibox-vacuum.bak";
        bool created = false, keep = false;
        IntPtr db = IntPtr.Zero;
        try
        {
            using (SafeFileOps.CreateNewNoFollow(backupPath)) { created = true; }
            Open(dbPath, out db);
            Backup(db, backupPath);
            keep = true;
            afterBackup?.Invoke();
            if (IsProcessRunning(processName)) throw new IOException(Loc.Tr("Браузер запущен."));
            Execute(db, "PRAGMA busy_timeout=2000; VACUUM;");
            CheckDatabase(db);
            var after = new FileInfo(dbPath).Length;
            keep = false;
            return new(dbPath, true, before, after, Loc.Tr("База данных успешно сжата."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException
            or EntryPointNotFoundException or InvalidOperationException)
        {
            var note = keep ? Loc.Tr($" Резервная копия сохранена: {backupPath}") : "";
            return new(dbPath, false, before, before, ex.Message + note);
        }
        finally
        {
            if (db != IntPtr.Zero) _ = SqliteCloseV2(db);
            if (created && !keep)
            {
                try { SafeFileOps.VerifyExistingTargetSafe(backupPath); File.Delete(backupPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            }
        }
    }

    private static void Open(string path, out IntPtr db)
    {
        SafeFileOps.VerifyExistingTargetSafe(path);
        var rc = SqliteOpenV2(path, out db, SqliteOpenReadWrite, IntPtr.Zero);
        if (rc != 0 || db == IntPtr.Zero) throw new IOException($"SQLite open rc={rc}");
    }

    private static void Backup(IntPtr db, string path)
    {
        IntPtr dest = IntPtr.Zero;
        try
        {
            Open(path, out dest);
            var backup = BackupInit(dest, "main", db, "main");
            if (backup == IntPtr.Zero) throw new IOException("SQLite backup_init");
            int rc, finish;
            try
            {
                // Bound restarts if another writer continuously changes the source.
                var timer = Stopwatch.StartNew();
                do { rc = BackupStep(backup, 128); }
                while (rc == 0 && timer.Elapsed < TimeSpan.FromMinutes(2));
            }
            finally { finish = BackupFinish(backup); }
            if (rc != 101 || finish != 0) throw new IOException($"SQLite backup rc={rc}/{finish}");
            CheckDatabase(dest);
        }
        finally { if (dest != IntPtr.Zero) _ = SqliteCloseV2(dest); }
    }

    private static void CheckDatabase(IntPtr db)
    {
        var ok = false;
        Execute(db, "PRAGMA quick_check;", (_, count, values, _) =>
        {
            ok = count == 1 && Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(values)) == "ok";
            return ok ? 0 : 1;
        });
        if (!ok) throw new IOException("SQLite quick_check");
    }

    private static void Execute(IntPtr db, string sql, RowCallback? callback = null)
    {
        var rc = SqliteExec(db, sql, callback, IntPtr.Zero, out var err);
        try
        {
            if (rc != 0) throw new IOException($"SQLite rc={rc}: {Marshal.PtrToStringUTF8(err)}");
        }
        finally { if (err != IntPtr.Zero) SqliteFree(err); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RowCallback(IntPtr context, int count, IntPtr values, IntPtr names);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_init", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr BackupInit(IntPtr dest, [MarshalAs(UnmanagedType.LPUTF8Str)] string to,
        IntPtr src, [MarshalAs(UnmanagedType.LPUTF8Str)] string from);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_step", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int BackupStep(IntPtr backup, int pages);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_finish", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int BackupFinish(IntPtr backup);

    private const int SqliteOpenReadWrite = 0x00000002;

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int SqliteOpenV2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr ppDb, int flags, IntPtr zVfs);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int SqliteExec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, RowCallback? callback, IntPtr arg, out IntPtr errMsg);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int SqliteCloseV2(IntPtr db);

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void SqliteFree(IntPtr ptr);
}

// ---------------- F4: Safe extension mask helper for user cleaner files ----------------

public static class CleanExtensionFilter
{
    public static readonly HashSet<string> SafeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".temp", ".log", ".bak", ".old", ".chk", ".dmp", ".cache", ".etl",
    };

    public static bool TryParseSafeMask(string? mask, out string extension)
    {
        extension = "";
        if (string.IsNullOrWhiteSpace(mask)) return false;
        var m = mask.Trim();
        if (!m.StartsWith("*.", StringComparison.Ordinal) || m.Length < 3) return false;
        var ext = m[1..];
        if (!SafeExtensions.Contains(ext)) return false;
        extension = ext.ToLowerInvariant();
        return true;
    }

    public static bool Matches(string? fileName, IReadOnlyCollection<string>? allowedExtensions)
    {
        if (allowedExtensions is null || allowedExtensions.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && allowedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> EnumerateMatchingFiles(string rootDir, string mask, int maxFiles = 10_000)
    {
        if (!TryParseSafeMask(mask, out var ext)) return [];
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir) || SafeFileOps.IsReparsePoint(rootDir))
            return [];
        var results = new List<string>();
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes,
        };
        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(rootDir));
        while (stack.Count > 0 && results.Count < maxFiles)
        {
            var cur = stack.Pop();
            try
            {
                foreach (var entry in new DirectoryInfo(cur).EnumerateFileSystemInfos("*", opts))
                {
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes)) != 0) continue;
                    if (entry is DirectoryInfo d) { stack.Push(d.FullName); continue; }
                    if (string.Equals(Path.GetExtension(entry.Name), ext, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(entry.FullName);
                        if (results.Count >= maxFiles) break;
                    }
                }
            }
            catch { }
        }
        return results;
    }
}

// ---------------- F6: Broken shortcut (.lnk) finder ----------------

public sealed record BrokenShortcutItem(string ShortcutPath, string TargetPath, string Reason);

/// <summary>F6: finds broken .lnk shortcuts on Desktop and Start Menu whose target files no longer
/// exist. Strictly read-only — callers feed selected items into Recycle-only deletion.</summary>
public static class BrokenShortcutFinder
{
    public const int MaxShortcuts = 5_000;

    public static IReadOnlyList<BrokenShortcutItem> ScanDefaultLocations()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        }.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Scan(roots);
    }

    public static IReadOnlyList<BrokenShortcutItem> Scan(IReadOnlyList<string> roots)
    {
        var broken = new List<BrokenShortcutItem>();
        var visited = 0;
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return broken;
        object? shellObj = null;
        try
        {
            shellObj = Activator.CreateInstance(shellType);
            if (shellObj is null) return broken;
            dynamic shell = shellObj;
            foreach (var root in roots)
            {
                if (!Directory.Exists(root) || SafeFileOps.IsReparsePoint(root)) continue;
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0 && visited < MaxShortcuts)
                {
                    var dir = stack.Pop();
                    IEnumerable<FileSystemInfo> entries;
                    try
                    {
                        entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions
                        {
                            RecurseSubdirectories = false,
                            IgnoreInaccessible = true,
                            AttributesToSkip = FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes,
                        });
                    }
                    catch { continue; }
                    foreach (var e in entries)
                    {
                        if ((e.Attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes)) != 0) continue;
                        if (e is DirectoryInfo d) { stack.Push(d.FullName); continue; }
                        if (!e.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                        if (++visited > MaxShortcuts) break;
                        object? lnkObj = null;
                        try
                        {
                            lnkObj = shell.CreateShortcut(e.FullName);
                            var target = (string?)((dynamic)lnkObj).TargetPath ?? "";
                            if (IsBrokenTarget(target, out var reason))
                                broken.Add(new BrokenShortcutItem(e.FullName, target, reason));
                        }
                        catch { }
                        finally { ReleaseCom(lnkObj); }
                    }
                }
            }
        }
        finally { ReleaseCom(shellObj); }
        return broken;
    }

    internal static bool IsBrokenTarget(string? targetPath, out string reason,
        Func<string, bool>? exists = null, Func<string, bool>? driveReady = null)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(targetPath)) return false; // shell/UWP virtual shortcut
        if (!Path.IsPathFullyQualified(targetPath) || targetPath.StartsWith(@"\\", StringComparison.Ordinal))
            return false; // never falsely flag network/virtual targets
        var root = Path.GetPathRoot(targetPath);
        if (!string.IsNullOrEmpty(root))
        {
            var isReady = driveReady?.Invoke(root) ?? SafeDriveReady(root);
            if (!isReady) return false; // disconnected USB/drive is not a broken shortcut
        }
        var ok = (exists ?? (p => File.Exists(p) || Directory.Exists(p)))(targetPath);
        if (ok) return false;
        reason = Loc.Tr("Целевой файл или папка не существует.");
        return true;
    }

    private static bool SafeDriveReady(string root)
    {
        try { return new DriveInfo(root).IsReady; } catch { return false; }
    }

    private static void ReleaseCom(object? value)
    {
        if (value is null) return;
        try { if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); } catch { }
    }
}
