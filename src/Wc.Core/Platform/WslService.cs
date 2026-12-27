using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Wc.Core.Localization;

namespace Wc.Core.Platform;

public sealed record WslDistroInfo(
    string Name,
    bool IsDefault,
    string State,
    int Version,
    string BasePath = "",
    long? DiskBytes = null);

public sealed record WslSnapshot(
    bool Available,
    string VersionSummary,
    IReadOnlyList<WslDistroInfo> Distros,
    string? Error = null);

public sealed record WslOpResult(bool Ok, string Detail);

/// <summary>
/// Safe wrapper around wsl.exe and read-only HKCU Lxss registry metadata.
/// Uses explicit ArgumentList (never cmd/powershell shell interpolation) and
/// handles both UTF-16LE and WSL_UTF8=1 output cleanly.
/// </summary>
public static partial class WslService
{
    private const string LxssSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Lxss";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._ \-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeDistroPattern();

    [GeneratedRegex(@"^(\*)?\s*(.+?)\s{2,}(\S+)\s+(\d+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex VerboseLinePattern();

    public static bool IsValidDistroName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SafeDistroPattern().IsMatch(name.Trim());

    public static bool IsSafeLocalTargetDirectory(string? path, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = Loc.Tr("Укажите целевую папку для переноса дистрибутива.");
            return false;
        }
        var p = path.Trim();
        if (p.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(p))
        {
            reason = Loc.Tr("Сетевые (UNC) и относительные пути не поддерживаются. Выберите локальную папку.");
            return false;
        }
        string full;
        try { full = Path.GetFullPath(p); }
        catch (Exception ex) { reason = ex.Message; return false; }

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            reason = Loc.Tr("Нельзя переносить дистрибутив в корень диска — создайте подпапку (например, D:\\WSL\\Ubuntu).");
            return false;
        }
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(winDir) && (full.Equals(winDir, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(winDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            reason = Loc.Tr("Перенос в системную папку Windows запрещён.");
            return false;
        }
        if (HasReparsePointAncestor(full))
        {
            reason = Loc.Tr("Целевой путь содержит символическую ссылку или junction.");
            return false;
        }
        return true;
    }

    public static bool IsSafeExportArchivePath(string? path, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = Loc.Tr("Укажите путь к файлу резервной копии (.tar).");
            return false;
        }
        var p = path.Trim();
        if (p.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(p))
        {
            reason = Loc.Tr("Сетевые и относительные пути для экспорта не поддерживаются.");
            return false;
        }
        if (p.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 || p.IndexOf(':', 2) >= 0)
        {
            reason = Loc.Tr("Путь к файлу резервной копии содержит недопустимые символы.");
            return false;
        }
        string full;
        try { full = Path.GetFullPath(p); }
        catch (Exception ex) { reason = ex.Message; return false; }

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            reason = Loc.Tr("Путь назначения недопустим.");
            return false;
        }
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(winDir) && (full.Equals(winDir, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(winDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            reason = Loc.Tr("Экспорт в системную папку Windows запрещён.");
            return false;
        }

        var dir = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(dir) || HasReparsePointAncestor(dir))
        {
            reason = Loc.Tr("Папка назначения недопустима или содержит символическую ссылку.");
            return false;
        }
        if (Directory.Exists(full))
        {
            reason = Loc.Tr("Указанный путь является папкой, а не файлом архива.");
            return false;
        }
        if (File.Exists(full))
        {
            try { SafeFileOps.VerifyExistingTargetSafe(full); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                reason = Loc.Tr("Целевой файл является символической ссылкой, жёсткой ссылкой или недоступен.");
                return false;
            }
        }
        return true;
    }

    private static bool HasReparsePointAncestor(string path)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current) && SafeFileOps.IsReparsePoint(current))
                return true;
            var parent = Path.GetDirectoryName(current);
            if (parent == current) break;
            current = parent;
        }
        return false;
    }

    public static string DecodeWslOutput(byte[] bytes)
    {
        if (bytes.Length == 0) return string.Empty;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).Trim('\0');
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Trim('\0');

        // wsl.exe prints UTF-16LE without BOM when WSL_UTF8 is ignored (every 2nd byte is 0x00).
        if (bytes.Length >= 4 && bytes.Length % 2 == 0)
        {
            int nulOdd = 0;
            for (int i = 1; i < bytes.Length && i < 64; i += 2)
                if (bytes[i] == 0) nulOdd++;
            if (nulOdd >= Math.Min(bytes.Length / 4, 8))
                return Encoding.Unicode.GetString(bytes).Trim('\0');
        }
        return Encoding.UTF8.GetString(bytes).Replace("\0", string.Empty);
    }

    public static List<WslDistroInfo> ParseListVerbose(string text)
    {
        var list = new List<WslDistroInfo>();
        if (string.IsNullOrWhiteSpace(text)) return list;

        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in lines)
        {
            var trimmed = raw.TrimEnd();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            // Skip header row ("NAME STATE VERSION" or localized equivalents containing no digit at end).
            var m = VerboseLinePattern().Match(trimmed);
            if (!m.Success) continue;

            var isDefault = m.Groups[1].Success;
            var name = m.Groups[2].Value.Trim();
            var state = m.Groups[3].Value.Trim();
            if (!int.TryParse(m.Groups[4].Value, out var ver)) ver = 2;
            if (name.Length == 0) continue;
            list.Add(new WslDistroInfo(name, isDefault, state, ver));
        }
        return list;
    }

    [SupportedOSPlatform("windows")]
    public static Dictionary<string, (string BasePath, long? DiskBytes)> ReadLxssMetadata()
    {
        var map = new Dictionary<string, (string, long?)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = UserContext.OpenUserRoot(writable: false);
            using var lxss = root.OpenSubKey(LxssSubKey, writable: false);
            if (lxss is null) return map;

            foreach (var subName in lxss.GetSubKeyNames())
            {
                try
                {
                    using var sub = lxss.OpenSubKey(subName, writable: false);
                    var distroName = sub?.GetValue("DistributionName") as string;
                    var basePath = sub?.GetValue("BasePath") as string;
                    if (string.IsNullOrWhiteSpace(distroName) || string.IsNullOrWhiteSpace(basePath))
                        continue;

                    var normalized = basePath.Trim();
                    if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal))
                        normalized = normalized[4..];

                    long? bytes = null;
                    try
                    {
                        var vhdx = Path.Combine(normalized, "ext4.vhdx");
                        if (File.Exists(vhdx))
                            bytes = new FileInfo(vhdx).Length;
                    }
                    catch { /* access/size optional */ }

                    map[distroName] = (normalized, bytes);
                }
                catch { /* skip broken subkey */ }
            }
        }
        catch { /* registry optional */ }
        return map;
    }

    public static WslSnapshot Inspect()
    {
        var exe = FindWslExe();
        if (exe is null)
            return new WslSnapshot(false, "", [], Loc.Tr("Компонент wsl.exe не найден в системе."));

        var (ec, output) = RunWsl(exe, ["--list", "--verbose"], timeoutMs: 15_000);
        if (ec != 0 && output.Contains("no installed distributions", StringComparison.OrdinalIgnoreCase))
            return new WslSnapshot(true, ReadVersionSummary(exe), [], null);

        var parsed = ParseListVerbose(output);
        if (ec != 0 && parsed.Count == 0)
        {
            // "WSL has no installed distributions" may be localized in Russian Windows.
            var metaOnly = OperatingSystem.IsWindows() ? ReadLxssMetadata() : [];
            if (metaOnly.Count == 0)
                return new WslSnapshot(true, ReadVersionSummary(exe), [],
                    string.IsNullOrWhiteSpace(output) ? Loc.Tr("Дистрибутивы WSL не установлены или служба не активна.") : output.Trim());
        }

        var meta = OperatingSystem.IsWindows()
            ? ReadLxssMetadata()
            : new Dictionary<string, (string BasePath, long? DiskBytes)>();

        var enriched = parsed.Select(d =>
            meta.TryGetValue(d.Name, out var m)
                ? d with { BasePath = m.BasePath, DiskBytes = m.DiskBytes }
                : d).ToArray();

        return new WslSnapshot(true, ReadVersionSummary(exe), enriched, null);
    }

    private static string ReadVersionSummary(string exe)
    {
        var (ec, output) = RunWsl(exe, ["--version"], timeoutMs: 8_000);
        if (ec != 0 || string.IsNullOrWhiteSpace(output)) return "";
        var first = output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? "";
        return first;
    }

    public static WslOpResult Shutdown()
    {
        var exe = FindWslExe();
        if (exe is null) return new(false, Loc.Tr("Компонент wsl.exe не найден в системе."));
        var (ec, output) = RunWsl(exe, ["--shutdown"], timeoutMs: 30_000);
        return ec == 0
            ? new(true, Loc.Tr("Все дистрибутивы и виртуальная машина WSL2 остановлены."))
            : new(false, FirstLineOrCode(output, ec));
    }

    public static WslOpResult SetDefault(string distro)
    {
        if (!IsValidDistroName(distro))
            return new(false, Loc.Tr("Некорректное имя дистрибутива WSL."));
        var exe = FindWslExe();
        if (exe is null) return new(false, Loc.Tr("Компонент wsl.exe не найден в системе."));
        var (ec, output) = RunWsl(exe, ["--set-default", distro.Trim()], timeoutMs: 15_000);
        return ec == 0
            ? new(true, Loc.Tr($"Дистрибутив «{distro.Trim()}» выбран по умолчанию."))
            : new(false, FirstLineOrCode(output, ec));
    }

    public static WslOpResult Move(string distro, string destinationFolder)
    {
        if (!IsValidDistroName(distro))
            return new(false, Loc.Tr("Некорректное имя дистрибутива WSL."));
        if (!IsSafeLocalTargetDirectory(destinationFolder, out var reason))
            return new(false, reason);
        var exe = FindWslExe();
        if (exe is null) return new(false, Loc.Tr("Компонент wsl.exe не найден в системе."));

        var target = Path.GetFullPath(destinationFolder.Trim());
        SafeFileOps.EnsureSafeDirectory(target);
        var (ec, output) = RunWsl(exe, ["--manage", distro.Trim(), "--move", target], timeoutMs: 600_000);
        return ec == 0
            ? new(true, Loc.Tr($"Дистрибутив «{distro.Trim()}» перенесён в {target}."))
            : new(false, FirstLineOrCode(output, ec));
    }

    public static WslOpResult Export(string distro, string tarFilePath, CancellationToken cancellationToken = default)
    {
        var exe = FindWslExe();
        if (exe is null) return new(false, Loc.Tr("Компонент wsl.exe не найден в системе."));
        var name = distro.Trim();
        return ExportCore(name, tarFilePath,
            (tempTarPath, ct) => RunWsl(exe, ["--export", name, tempTarPath], timeoutMs: 600_000, ct),
            cancellationToken);
    }

    internal static WslOpResult ExportCore(
        string distro,
        string tarFilePath,
        Func<string, CancellationToken, (int ExitCode, string Output)> runExport,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidDistroName(distro))
            return new(false, Loc.Tr("Некорректное имя дистрибутива WSL."));
        if (!IsSafeExportArchivePath(tarFilePath, out var reason))
            return new(false, reason);

        var name = distro.Trim();
        var target = Path.GetFullPath(tarFilePath.Trim());
        var dir = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(dir))
            return new(false, Loc.Tr("Папка назначения недопустима или содержит символическую ссылку."));

        try
        {
            SafeFileOps.EnsureSafeDirectory(dir);
            if (File.Exists(target))
                SafeFileOps.VerifyExistingTargetSafe(target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new(false, ex.Message);
        }

        var tempPath = Path.Combine(dir, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var (ec, output) = runExport(tempPath, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return new(false, Loc.Tr("Операция экспорта WSL отменена."));
            if (ec != 0)
                return new(false, FirstLineOrCode(output, ec));

            if (!VerifyExportedTar(tempPath, out var verifyError))
                return new(false, verifyError);

            if (cancellationToken.IsCancellationRequested)
                return new(false, Loc.Tr("Операция экспорта WSL отменена."));

            if (!IsSafeExportArchivePath(target, out var finalReason))
                return new(false, finalReason);

            if (cancellationToken.IsCancellationRequested)
                return new(false, Loc.Tr("Операция экспорта WSL отменена."));

            File.Move(tempPath, target, overwrite: true);
            return new(true, Loc.Tr($"Резервная копия «{name}» сохранена в {target}."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, Loc.Tr($"Не удалось сохранить архив экспорта: {ex.Message}"));
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best-effort cleanup */ }
        }
    }

    internal static bool VerifyExportedTar(string tarPath, out string error)
    {
        error = "";
        try
        {
            if (!File.Exists(tarPath) || SafeFileOps.IsReparsePoint(tarPath))
            {
                error = Loc.Tr("Экспорт не создал корректный файл архива.");
                return false;
            }
            using var stream = SafeFileOps.OpenLocalRead(tarPath);
            if (stream.Length == 0)
            {
                error = Loc.Tr("Созданный архив экспорта пуст; прежний файл не изменён.");
                return false;
            }
            using var reader = new TarReader(stream);
            var entries = 0;
            while (reader.GetNextEntry(copyData: false) is not null)
                entries++;
            if (entries == 0)
            {
                error = Loc.Tr("Созданный архив экспорта не содержит записей; прежний файл не изменён.");
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or UnauthorizedAccessException)
        {
            error = Loc.Tr($"Проверка созданного архива .tar не пройдена; прежний файл сохранён: {ex.Message}");
            return false;
        }
    }

    public static WslOpResult Update()
    {
        var exe = FindWslExe();
        if (exe is null) return new(false, Loc.Tr("Компонент wsl.exe не найден в системе."));
        var (ec, output) = RunWsl(exe, ["--update"], timeoutMs: 180_000);
        return ec == 0
            ? new(true, string.IsNullOrWhiteSpace(output) ? Loc.Tr("Ядро и компоненты WSL обновлены.") : FirstLineOrCode(output, ec))
            : new(false, FirstLineOrCode(output, ec));
    }

    private static string? FindWslExe()
    {
        var sys = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        return File.Exists(sys) ? sys : null;
    }

    private static string FirstLineOrCode(string output, int exitCode)
    {
        var clean = output.Trim();
        return clean.Length > 0 ? clean : Loc.Tr($"wsl.exe завершился с кодом {exitCode}.");
    }

    private static (int ExitCode, string Output) RunWsl(string exe, string[] args, int timeoutMs, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return (-3, Loc.Tr("Операция экспорта WSL отменена."));

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["WSL_UTF8"] = "1";
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, Loc.Tr("Не удалось запустить wsl.exe."));

            using var reg = cancellationToken.Register(() =>
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            });

            byte[] outBytes = [], errBytes = [];
            var tOut = Task.Run(() => outBytes = ReadAllBytes(proc.StandardOutput.BaseStream));
            var tErr = Task.Run(() => errBytes = ReadAllBytes(proc.StandardError.BaseStream));

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (-2, Loc.Tr("Операция wsl.exe превысила допустимое время ожидания."));
            }

            Task.WaitAll([tOut, tErr], 3000);
            if (cancellationToken.IsCancellationRequested)
                return (-3, Loc.Tr("Операция экспорта WSL отменена."));
            var combined = (DecodeWslOutput(outBytes) + "\n" + DecodeWslOutput(errBytes)).Trim();
            return (proc.ExitCode, combined);
        }
        catch (Win32Exception ex)
        {
            return (ex.NativeErrorCode, ex.Message);
        }
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
