using System.Text.Json;
using System.Text.RegularExpressions;
using Wc.Core.Platform;

namespace Wc.Core.Systems;

public sealed record ProblemDevice(string InstanceId, string Name, string DeviceClass, string Status, int ErrorCode);

public sealed record DriverStorePackage(string PublishedName, string OriginalName, string Provider, string ClassName,
    string Version, string Date, long SizeBytes = 0);

/// <summary>W10: Driver Center read-only inventory. Problem devices come from CIM
/// (ConfigManagerErrorCode != 0); the DriverStore list is parsed from `pnputil /enum-drivers`
/// without assuming one UI language (published oemNN.inf + generic key/value heuristics).</summary>
public static class DriverCenterService
{
    public static IReadOnlyList<ProblemDevice> ReadProblemDevices()
    {
        const string script = "Get-CimInstance Win32_PnPEntity | Where-Object { $_.ConfigManagerErrorCode -ne 0 } | " +
            "Select-Object DeviceID,Name,PNPClass,Status,ConfigManagerErrorCode | ConvertTo-Json -Compress";
        var json = PowerShellProbe.RunJson(script, 25_000);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var rows = new List<ProblemDevice>();
            void Add(JsonElement e) => rows.Add(new ProblemDevice(
                Text(e, "DeviceID"), Text(e, "Name"), Text(e, "PNPClass"), Text(e, "Status"), Int(e, "ConfigManagerErrorCode")));
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in doc.RootElement.EnumerateArray()) Add(item);
            else if (doc.RootElement.ValueKind == JsonValueKind.Object) Add(doc.RootElement);
            return rows.Where(r => r.InstanceId.Length > 0)
                .OrderBy(r => r.ErrorCode).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        catch (JsonException) { return []; }
    }

    public static IReadOnlyList<DriverStorePackage> ListStore()
    {
        var packages = ReadDriverStoreInventory();
        var repo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "DriverStore", "FileRepository");
        if (!Directory.Exists(repo)) return packages;
        string[] folders;
        try { folders = Directory.EnumerateDirectories(repo).Where(d => !SafeFileOps.IsReparsePoint(d)).ToArray(); }
        catch { return packages; }
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        return packages.Select(p =>
        {
            var stem = Path.GetFileNameWithoutExtension(p.OriginalName) ?? "";
            if (!sizes.TryGetValue(stem, out var size))
            {
                size = MeasureMatchingFolders(folders, stem);
                sizes[stem] = size;
            }
            return p with { SizeBytes = size };
        }).ToArray();
    }

    internal static IReadOnlyList<DriverStorePackage> ReadDriverStoreInventory()
    {
        var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        if (!File.Exists(pnputil)) return [];
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var enc = System.Text.Encoding.GetEncoding(GetACP());
        var result = ProcessProbe.RunWithExitEncoded(pnputil, ["/enum-drivers"], 30_000, enc);
        if (result is not { ExitCode: 0 } ok) return [];
        return ParseEnumDrivers(ok.Output);
    }

    private static long MeasureMatchingFolders(string[] folders, string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return 0;
        long total = 0;
        var seen = 0;
        foreach (var dir in folders)
        {
            if (!Path.GetFileName(dir).StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)) continue;
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0 && seen < 50_000)
            {
                var current = stack.Pop();
                try
                {
                    foreach (var f in Directory.EnumerateFiles(current))
                    {
                        seen++;
                        if (SafeFileOps.IsReparsePoint(f)) continue;
                        try { total += new FileInfo(f).Length; } catch { }
                    }
                    foreach (var d in Directory.EnumerateDirectories(current))
                    {
                        if (!SafeFileOps.IsReparsePoint(d)) stack.Push(d);
                    }
                }
                catch { /* unreadable subtree */ }
            }
        }
        return total;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern int GetACP();

    /// <summary>W10: size of the DriverStore package folder (FileRepository\&lt;inf&gt;_*).
    /// Best-effort, skips reparse points and caps enumeration; 0 when unreadable.</summary>
    internal static long DriverStoreSize(string originalInf)
    {
        if (string.IsNullOrWhiteSpace(originalInf)) return 0;
        try
        {
            var repo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "DriverStore", "FileRepository");
            if (!Directory.Exists(repo)) return 0;
            var stem = Path.GetFileNameWithoutExtension(originalInf);
            long total = 0;
            var seen = 0;
            foreach (var dir in Directory.EnumerateDirectories(repo))
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)) continue;
                if (SafeFileOps.IsReparsePoint(dir)) continue;
                var stack = new Stack<string>();
                stack.Push(dir);
                while (stack.Count > 0 && seen < 50_000)
                {
                    var current = stack.Pop();
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(current))
                        {
                            seen++;
                            if (SafeFileOps.IsReparsePoint(f)) continue;
                            try { total += new FileInfo(f).Length; } catch { }
                        }
                        foreach (var d in Directory.EnumerateDirectories(current))
                        {
                            if (SafeFileOps.IsReparsePoint(d)) continue;
                            stack.Push(d);
                        }
                    }
                    catch { /* unreadable subfolder */ }
                }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    public static string FirmwareHandoffNote =>
        Loc.Tr("Прошивка BIOS/UEFI и микрокода выполняется только средствами производителя (OEM). OptiBox не прошивает firmware и не подменяет драйверы вендорскими утилитами.");

    private static readonly Regex PublishedRegex = new(@"(oem\d+\.inf)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex InfRegex = new(@"([\w\-\. \(\)]+\.inf)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex VersionRegex = new(@"\b\d+(?:\.\d+){1,3}\b", RegexOptions.CultureInvariant);
    private static readonly Regex DateRegex = new(@"(\d{1,4}[-/.]\d{1,2}[-/.]\d{1,4})", RegexOptions.CultureInvariant);
    private static readonly Regex CombinedVersionPattern = new(
        @"^(?<d>\d{1,4}[-/.]\d{1,2}[-/.]\d{1,4})\s+(?<v>\d+(?:\.\d+){1,3})$", RegexOptions.CultureInvariant);
    private static Regex CombinedVersionRegex() => CombinedVersionPattern;

    /// <summary>Parses pnputil output in any locale: blocks are separated by blank lines; each
    /// block has one oemNN.inf line, key: value pairs; the original .inf, version and date are
    /// recognized by shape, the provider/class by the order of the remaining values.</summary>
    public static IReadOnlyList<DriverStorePackage> ParseEnumDrivers(string output)
    {
        var packages = new List<DriverStorePackage>();
        var blocks = new List<List<string>>();
        var current = new List<string>();
        // CRLF must be normalized first: splitting on '\r' and '\n' separately would turn
        // every line break into an empty "block separator" and drop all key/value lines.
        var normalized = (output ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (var raw in normalized.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                if (current.Count > 0) { blocks.Add(current); current = []; }
                continue;
            }
            current.Add(line);
        }
        if (current.Count > 0) blocks.Add(current);

        foreach (var block in blocks)
        {
            string? published = null, original = null, version = null, date = null, provider = null, className = null;
            foreach (var line in block)
            {
                var pub = PublishedRegex.Match(line);
                if (pub.Success && published is null)
                {
                    published = pub.Groups[1].Value.ToLowerInvariant();
                    continue;
                }
                if (!line.Contains(':')) continue;
                var value = line[(line.IndexOf(':') + 1)..].Trim();
                if (value.Length == 0) continue;
                var label = line[..line.IndexOf(':')].Trim().ToLowerInvariant();
                if (original is null && InfRegex.IsMatch(value) && !PublishedRegex.IsMatch(value))
                {
                    original = value;
                    continue;
                }
                // Real pnputil emits one combined line: "Driver Version: 04/08/2024 6.0.0.89".
                var combined = CombinedVersionRegex().Match(value);
                if (combined.Success)
                {
                    version ??= combined.Groups["v"].Value;
                    date ??= combined.Groups["d"].Value;
                    continue;
                }
                if (version is null && VersionRegex.IsMatch(value) && !value.Contains(' '))
                {
                    version = VersionRegex.Match(value).Value;
                    continue;
                }
                if (date is null && DateRegex.IsMatch(value) && value.Length <= 24)
                {
                    date = DateRegex.Match(value).Value;
                    continue;
                }
                if ((label.Contains("driver", StringComparison.Ordinal) || label.Contains("драйвер", StringComparison.Ordinal)) && version is null)
                    continue;
                if (provider is null) { provider = value; continue; }
                if (className is null) { className = value; continue; }
            }
            if (published is null) continue;
            packages.Add(new DriverStorePackage(published, original ?? "", provider ?? "", className ?? "",
                version ?? "", date ?? ""));
        }
        return packages.OrderBy(p => p.PublishedName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Text(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p) || p.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        return p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ToString();
    }

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.TryGetInt32(out var v) ? v : 0;
}

public sealed record DriverBackupInfEntry(string PublishedName, string RelativeInfPath);

public sealed record DriverBackupFileHash(string RelativePath, string Sha256, long Length);

public sealed record DriverBackupManifest(int SchemaVersion, DateTime CreatedUtc, string BackupFolder,
    DriverBackupInfEntry[] Packages, DriverBackupFileHash[] Files, string Signature);

/// <summary>Tamper-evident backup manifests for pnputil export/restore/delete. The manifest is
/// HMAC-signed with a machine-key subkey (unreadable to non-administrators), so a backup folder in
/// a user-writable directory cannot be turned into an arbitrary driver-install or fake-backup gate.
/// Restore stages verified files into a fresh admin-only directory before invoking pnputil.</summary>
public static class DriverBackupGuard
{
    public const string ManifestFileName = "OptiBox-driver-backup.json";
    private const long MaxManifestBytes = 16 * 1024 * 1024;
    private const int MaxFiles = 50_000;
    private const long MaxTotalBytes = 16L * 1024 * 1024 * 1024;

    internal static Func<byte[]?> SigningKeyProvider { get; set; } = static () =>
        Wc.Core.Journal.JournalMac.Machine().DeriveSubkey("optibox/driver-backup/v1"u8, 32);

    private static string ComputeSignature(DriverBackupManifest manifest, byte[] key)
    {
        var unsigned = manifest with { Signature = "" };
        var json = System.Text.Json.JsonSerializer.Serialize(unsigned);
        using var hmac = new System.Security.Cryptography.HMACSHA256(key);
        return Convert.ToHexString(hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(json)));
    }

    public static bool TryCreateManifest(string root, out string detail,
        IReadOnlyList<DriverStorePackage>? inventory = null, string? signedBackupFolder = null)
    {
        try
        {
            var fullRoot = NormalizeExistingRoot(root);
            if (!IsOutsideWindows(fullRoot, out detail)) return false;
            var manifestRoot = string.IsNullOrWhiteSpace(signedBackupFolder)
                ? fullRoot
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(signedBackupFolder));
            if (!IsOutsideWindows(manifestRoot, out detail)) return false;
            if (SafeFileOps.IsReparsePoint(fullRoot)) { detail = Loc.Tr("Папка экспорта является ссылкой."); return false; }
            inventory ??= DriverCenterService.ReadDriverStoreInventory();

            var files = EnumerateSafeFiles(fullRoot).ToList();
            if (files.Count == 0 || files.Count > MaxFiles)
            {
                detail = Loc.Tr($"В папке экспорта некорректное число файлов ({files.Count}).");
                return false;
            }
            var hashes = new List<DriverBackupFileHash>(files.Count);
            var infEntries = new List<DriverBackupInfEntry>();
            long total = 0;
            foreach (var file in files)
            {
                total += new FileInfo(file).Length;
                if (total > MaxTotalBytes) { detail = Loc.Tr("Общий размер экспорта превышает лимит манифеста."); return false; }
                using var fs = SafeFileOps.OpenLocalRead(file);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
                var rel = Path.GetRelativePath(fullRoot, file);
                hashes.Add(new DriverBackupFileHash(rel, hash, new FileInfo(file).Length));

                if (file.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
                {
                    var fileName = Path.GetFileName(file);
                    string pubName = "";
                    var relParts = rel.Split(Path.DirectorySeparatorChar);
                    foreach (var seg in relParts)
                    {
                        if (System.Text.RegularExpressions.Regex.IsMatch(seg, @"^oem\d+\.inf$",
                                System.Text.RegularExpressions.RegexOptions.IgnoreCase)) { pubName = seg.ToLowerInvariant(); break; }
                    }
                    if (pubName.Length == 0 && System.Text.RegularExpressions.Regex.IsMatch(fileName, @"^oem\d+\.inf$",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase)) pubName = fileName.ToLowerInvariant();
                    if (pubName.Length == 0)
                    {
                        var matches = inventory.Where(p => string.Equals(Path.GetFileName(p.OriginalName), fileName,
                            StringComparison.OrdinalIgnoreCase)).Select(p => p.PublishedName).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                        if (matches.Length == 1) pubName = matches[0];
                    }
                    infEntries.Add(new DriverBackupInfEntry(pubName, rel));
                }
            }
            hashes.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
            infEntries.Sort((a, b) => string.Compare(a.RelativeInfPath, b.RelativeInfPath, StringComparison.OrdinalIgnoreCase));
            var manifest = new DriverBackupManifest(1, DateTime.UtcNow, manifestRoot,
                infEntries.ToArray(), hashes.ToArray(), "");
            var key = SigningKeyProvider() ?? throw new InvalidOperationException(Loc.Tr("Машинный ключ подписи бэкапа недоступен."));
            manifest = manifest with { Signature = ComputeSignature(manifest, key) };
            var path = Path.Combine(fullRoot, ManifestFileName);
            SafeFileOps.WriteAllTextNoFollow(path, System.Text.Json.JsonSerializer.Serialize(manifest));
            detail = Loc.Tr($"Манифест проверенного бэкапа драйверов сохранён (пакетов INF: {infEntries.Count}).");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            detail = Loc.Tr($"Не удалось создать манифест бэкапа драйверов: {ex.Message}");
            return false;
        }
    }

    /// <summary>Creates an empty admin-only staging folder for pnputil /export-driver so
    /// unprivileged processes cannot race to plant files before HMAC manifest signing.</summary>
    public static string CreateExportStage()
    {
        var baseRoot = CurrentStageRoot();
        SafeFileOps.EnsureSafeDirectory(baseRoot);
        if (Platform.NativeProcess.IsElevated()) Wc.Core.Journal.JournalMac.HardenAcl(baseRoot);
        var stageDir = Path.Combine(baseRoot, "stage-" + Guid.NewGuid().ToString("N"));
        SafeFileOps.EnsureSafeDirectory(stageDir);
        if (Platform.NativeProcess.IsElevated()) Wc.Core.Journal.JournalMac.HardenAcl(stageDir);
        return stageDir;
    }

    /// <summary>Signs files inside the isolated staging folder (binding the manifest to
    /// <paramref name="targetRoot"/>), then copies only the signed files and manifest into
    /// <paramref name="targetRoot"/> without following reparse points or hardlinks.</summary>
    public static bool TryPublishStagedExport(string stageDir, string targetRoot, out string detail,
        IReadOnlyList<DriverStorePackage>? inventory = null)
    {
        try
        {
            var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
            if (!IsOutsideWindows(fullTarget, out detail)) return false;
            SafeFileOps.EnsureSafeDirectory(fullTarget);
            if (SafeFileOps.IsReparsePoint(fullTarget))
            {
                detail = Loc.Tr("Папка экспорта является ссылкой.");
                return false;
            }
            if (!TryCreateManifest(stageDir, out detail, inventory, signedBackupFolder: fullTarget))
                return false;
            var manifestPath = Path.Combine(stageDir, ManifestFileName);
            DriverBackupManifest? manifest;
            using (var mfs = SafeFileOps.OpenLocalRead(manifestPath))
            using (var reader = new StreamReader(mfs, System.Text.Encoding.UTF8))
            {
                manifest = System.Text.Json.JsonSerializer.Deserialize<DriverBackupManifest>(reader.ReadToEnd(),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            if (manifest is null || manifest.Files is null)
            {
                detail = Loc.Tr("Манифест бэкапа имеет неверную структуру.");
                return false;
            }
            foreach (var f in manifest.Files)
            {
                var rel = SafeRelativePath(f.RelativePath);
                CopyFileNoFollow(Path.Combine(stageDir, rel), Path.Combine(fullTarget, rel));
            }
            CopyFileNoFollow(manifestPath, Path.Combine(fullTarget, ManifestFileName));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            detail = Loc.Tr($"Не удалось создать манифест бэкапа драйверов: {ex.Message}");
            return false;
        }
    }

    private static void CopyFileNoFollow(string sourcePath, string destinationPath)
    {
        var fullDest = Path.GetFullPath(destinationPath);
        var destDir = Path.GetDirectoryName(fullDest)
            ?? throw new InvalidOperationException($"Invalid destination path: {destinationPath}");
        SafeFileOps.EnsureSafeDirectory(destDir);
        if (File.Exists(fullDest)) SafeFileOps.VerifyExistingTargetSafe(fullDest);
        var tmpPath = Path.Combine(destDir, $"{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var input = SafeFileOps.OpenLocalRead(sourcePath))
            using (var output = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (SafeFileOps.IsReparsePoint(destDir))
                throw new UnauthorizedAccessException($"Refusing reparse-point directory: {destDir}");
            if (File.Exists(fullDest)) SafeFileOps.VerifyExistingTargetSafe(fullDest);
            File.Move(tmpPath, fullDest, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static bool TryVerifyManifest(string root, out DriverBackupManifest? manifest, out string detail)
    {
        manifest = null;
        try
        {
            var fullRoot = NormalizeExistingRoot(root);
            if (!IsOutsideWindows(fullRoot, out detail)) return false;
            var path = Path.Combine(fullRoot, ManifestFileName);
            if (!File.Exists(path)) { detail = Loc.Tr("Папка не содержит подписанного манифеста OptiBox — сначала выполните экспорт через эту кнопку."); return false; }
            if (new FileInfo(path).Length > MaxManifestBytes) { detail = Loc.Tr("Манифест бэкапа повреждён (слишком большой)."); return false; }
            string json;
            using (var fs = SafeFileOps.OpenLocalRead(path))
            using (var reader = new StreamReader(fs, System.Text.Encoding.UTF8)) json = reader.ReadToEnd();
            manifest = System.Text.Json.JsonSerializer.Deserialize<DriverBackupManifest>(json,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (manifest is null || manifest.SchemaVersion != 1 || manifest.Files is null || manifest.Packages is null ||
                string.IsNullOrWhiteSpace(manifest.Signature))
            { detail = Loc.Tr("Манифест бэкапа имеет неверную структуру."); return false; }
            if (!string.Equals(Path.GetFullPath(manifest.BackupFolder).TrimEnd('\\'), fullRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            { detail = Loc.Tr("Манифест подписан для другой папки — перенесите или создайте бэкап заново."); return false; }
            var key = SigningKeyProvider();
            if (key is null) { detail = Loc.Tr("Машинный ключ проверки бэкапа недоступен."); return false; }
            var expected = Convert.FromHexString(ComputeSignature(manifest, key));
            var actual = Convert.FromHexString(manifest.Signature);
            if (actual.Length != expected.Length || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actual, expected))
            { detail = Loc.Tr("Подпись манифеста бэкапа не совпадает — файлы или манифест изменялись вне OptiBox."); return false; }
            detail = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or FormatException)
        {
            detail = Loc.Tr($"Манифест бэкапа не прошёл проверку: {ex.Message}");
            return false;
        }
    }

    /// <summary>Copies only HMAC-verified files into a fresh admin-only staging directory and
    /// returns exact .inf paths inside it. Never passes a user-controlled folder to pnputil.</summary>
    internal static string? StageBaseDirectoryOverride { get; set; }

    private static string CurrentStageRoot() => StageBaseDirectoryOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OptiBox", "DriverStage");

    public static bool TryVerifySpecificPackage(string root, string infName, out string detail)
    {
        detail = "";
        if (!TryVerifyManifest(root, out var manifest, out detail) || manifest is null) return false;
        var entry = manifest.Packages.FirstOrDefault(p =>
            string.Equals(p.PublishedName, infName, StringComparison.OrdinalIgnoreCase));
        if (entry is null || !IsSpecificDriverBackedUp(manifest, infName))
        {
            detail = Loc.Tr($"Подписанный бэкап не содержит пакет {infName} — удаление запрещено.");
            return false;
        }
        try
        {
            var pkgDir = Path.GetDirectoryName(SafeRelativePath(entry.RelativeInfPath)) ?? "";
            foreach (var f in manifest.Files)
            {
                if (pkgDir.Length > 0 && !IsSameOrChildRelative(f.RelativePath, pkgDir)) continue;
                if (pkgDir.Length == 0 && !f.RelativePath.Equals(entry.RelativeInfPath, StringComparison.OrdinalIgnoreCase)) continue;
                var src = Path.Combine(Path.GetFullPath(root), SafeRelativePath(f.RelativePath));
                if (!File.Exists(src)) throw new IOException($"Missing {f.RelativePath}");
                using var fs = SafeFileOps.OpenLocalRead(src);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
                if (!string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase) || fs.Length != f.Length)
                    throw new IOException($"Hash mismatch for {f.RelativePath}");
            }
            detail = Loc.Tr($"Бэкап пакета {infName} подтверждён подписанным манифестом и хэшами файлов.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            detail = Loc.Tr($"Резервная копия пакета {infName} повреждена: {ex.Message}");
            return false;
        }
    }

    public static bool TryStageVerified(string root, out string stageDir, out string[] stagedInfPaths, out string detail)
    {
        stageDir = "";
        stagedInfPaths = [];
        if (!TryVerifyManifest(root, out var manifest, out detail) || manifest is null) return false;
        try
        {
            var baseRoot = CurrentStageRoot();
            SafeFileOps.EnsureSafeDirectory(baseRoot);
            if (Platform.NativeProcess.IsElevated()) Wc.Core.Journal.JournalMac.HardenAcl(baseRoot);
            stageDir = Path.Combine(baseRoot, "stage-" + Guid.NewGuid().ToString("N"));
            SafeFileOps.EnsureSafeDirectory(stageDir);
            if (Platform.NativeProcess.IsElevated()) Wc.Core.Journal.JournalMac.HardenAcl(stageDir);

            foreach (var f in manifest.Files)
            {
                var rel = SafeRelativePath(f.RelativePath);
                var src = Path.Combine(Path.GetFullPath(root), rel);
                if (!File.Exists(src)) throw new IOException($"Missing backup file: {rel}");
                var dest = Path.Combine(stageDir, rel);
                var destDir = Path.GetDirectoryName(dest)!;
                if (!Directory.Exists(destDir)) SafeFileOps.EnsureSafeDirectory(destDir);
                using var input = SafeFileOps.OpenLocalRead(src);
                using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(
                    System.Security.Cryptography.HashAlgorithmName.SHA256);
                using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[64 * 1024];
                    int n;
                    while ((n = input.Read(buf, 0, buf.Length)) > 0)
                    {
                        output.Write(buf, 0, n);
                        hasher.AppendData(buf, 0, n);
                    }
                    output.Flush(true);
                }
                var hash = Convert.ToHexString(hasher.GetHashAndReset());
                if (!hash.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase) || new FileInfo(dest).Length != f.Length)
                    throw new IOException($"Hash mismatch while staging: {rel}");
                if (rel.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)) stagedInfPaths = [.. stagedInfPaths, dest];
            }
            if (stagedInfPaths.Length == 0) { detail = Loc.Tr("В проверенном бэкапе нет INF-файлов."); CleanupStage(stageDir); return false; }
            detail = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            CleanupStage(stageDir);
            detail = Loc.Tr($"Подготовка проверенных файлов бэкапа не удалась: {ex.Message}");
            return false;
        }
    }

    public static void CleanupStage(string stageDir)
    {
        if (string.IsNullOrWhiteSpace(stageDir)) return;
        try
        {
            var baseRoot = Path.TrimEndingDirectorySeparator(CurrentStageRoot()) + "\\";
            var full = Path.GetFullPath(stageDir);
            if (!full.StartsWith(baseRoot, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("stage-", StringComparison.Ordinal)) return;
            if (Directory.Exists(full) && !SafeFileOps.IsReparsePoint(full)) Directory.Delete(full, true);
        }
        catch { /* best-effort cleanup of an admin-only staging folder */ }
    }

    public static bool IsSpecificDriverBackedUp(DriverBackupManifest manifest, string infName) =>
        infName.StartsWith("oem", StringComparison.OrdinalIgnoreCase) &&
        manifest.Packages.Any(p => string.Equals(p.PublishedName, infName, StringComparison.OrdinalIgnoreCase) &&
            p.RelativeInfPath.EndsWith(".inf", StringComparison.OrdinalIgnoreCase));

    private static bool IsSameOrChildRelative(string relative, string parent) =>
        relative.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Path.GetDirectoryName(relative), parent, StringComparison.OrdinalIgnoreCase);

    private static string SafeRelativePath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':') ||
            relative.Contains("..", StringComparison.Ordinal)) throw new ArgumentException("Unsafe relative path");
        var clean = relative.Replace('/', '\\');
        if (clean.Split('\\').Any(s => s is "" or "." or "..")) throw new ArgumentException("Unsafe relative segment");
        return clean;
    }

    private static string NormalizeExistingRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) throw new ArgumentException("Fully qualified path required");
        var full = Path.GetFullPath(root).TrimEnd('\\');
        if (full.Length <= 2 || SafeFileOps.IsReparsePoint(full) || !Directory.Exists(full)) throw new ArgumentException("Invalid backup directory");
        return full;
    }

    public static bool IsOutsideWindows(string fullPath, out string detail)
    {
        var win = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (win.Length > 0 && (fullPath.Equals(win, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            detail = Loc.Tr("Папка внутри Windows запрещена для операций с драйверами.");
            return false;
        }
        detail = "";
        return true;
    }

    private static IEnumerable<string> EnumerateSafeFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        var count = 0;
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            if (SafeFileOps.IsReparsePoint(dir)) continue;
            IEnumerable<string> dirFiles;
            try { dirFiles = Directory.EnumerateFiles(dir).ToArray(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }
            foreach (var file in dirFiles)
            {
                if (string.Equals(Path.GetFileName(file), ManifestFileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (SafeFileOps.IsReparsePoint(file)) continue;
                if (++count > MaxFiles) throw new InvalidOperationException("Too many files in backup folder");
                yield return file;
            }
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir).ToArray(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }
            foreach (var sub in subDirs)
                if (!SafeFileOps.IsReparsePoint(sub)) stack.Push(sub);
        }
    }
}
