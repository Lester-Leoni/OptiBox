using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Wc.Core.Platform;

namespace Wc.Core.Clean;

public sealed record WipeOutcome(string Path, bool Ok, string Detail);

public sealed record WipeReceipt(int Wiped, int Failed, long Bytes, WipeOutcome[] Items, bool Cancelled);

/// <summary>W9: secure wipe of explicitly chosen regular files (fixed random-data passes) and
/// free space. Dedicated wipe policy is stricter than the cleaning-root policy: Windows, Program
/// Files, ProgramData, boot paths and other users' profiles are never writable targets. All file
/// writes and deletion happen on one pinned no-follow handle (FileShare.None).</summary>
[SupportedOSPlatform("windows")]
public static class SecureWipeService
{
    public const int MaxFiles = 500;
    public const int MaxPasses = 7;

    public static bool IsAllowedTarget(string path, out string reason)
    {
        if (!IsAllowedPathCore(path, out reason)) return false;
        if (SafeFileOps.IsReparsePoint(path)) { reason = "reparse point"; return false; }
        if (HasReparseAncestor(path)) { reason = "reparse ancestor directory"; return false; }
        try
        {
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.Directory)) { reason = "directory"; return false; }
            if (!SafeFileOps.IsSingleLinkFile(path)) { reason = "multi-link hardlink or uninspectable file"; return false; }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            reason = "missing";
            return false;
        }
        catch
        {
            reason = "unreadable";
            return false;
        }
        return true;
    }

    private static bool IsAllowedPathCore(string? path, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(path) || !DeletionPathPolicy.IsAllowedFile(path, out reason)) return false;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { reason = "invalid path"; return false; }

        static bool Under(string candidate, string root) =>
            root.Length > 0 && (candidate.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                               candidate.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (Under(full, windows)) { reason = "Windows directory is never a secure-wipe target"; return false; }
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (Under(full, pf) || Under(full, pfx86) || Under(full, pd))
        {
            reason = "application and ProgramData directories are not secure-wipe targets";
            return false;
        }

        var volumeRoot = Path.GetPathRoot(full) ?? "";
        var relative = full.Substring(volumeRoot.Length).TrimStart('\\');
        var segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 0)
        {
            var top = segments[0];
            if (top.Equals("Boot", StringComparison.OrdinalIgnoreCase) ||
                top.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                top.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
                top.Equals("bootmgr", StringComparison.OrdinalIgnoreCase) ||
                top.Equals("boot.ini", StringComparison.OrdinalIgnoreCase) ||
                top.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
                top.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
                top.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase))
            {
                reason = "boot, recovery, pagefile or recycle-bin location is protected";
                return false;
            }
        }

        var usersRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(UserContext.UserProfile)) ?? "";
        if (segments.Length > 0 && string.Equals(segments[0], "Users", StringComparison.OrdinalIgnoreCase)
            && usersRoot.Length > 0 && Under(full, usersRoot) && !Under(full, UserContext.UserProfile))
        {
            reason = "another user profile is never a secure-wipe target";
            return false;
        }
        return true;
    }

    private static bool HasReparseAncestor(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return true;
        var current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullPath));
        var rootTrimmed = Path.TrimEndingDirectorySeparator(root);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current) && SafeFileOps.IsReparsePoint(current)) return true;
            if (string.Equals(Path.TrimEndingDirectorySeparator(current), rootTrimmed, StringComparison.OrdinalIgnoreCase)) break;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
        return false;
    }

    private static SafeFileHandle? OpenPinnedTarget(string path, out string reason)
    {
        reason = "";
        if (!IsAllowedTarget(path, out reason)) return null;
        SafeFileHandle? handle = null;
        try
        {
            handle = SafeFileOps.OpenWriteNoFollowPinned(path);
            var final = SafeFileOps.FinalPathOf(handle)
                ?? throw new UnauthorizedAccessException("Final path is unavailable");
            if (!IsAllowedPathCore(final, out reason))
            {
                handle.Dispose();
                return null;
            }
            return handle;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            handle?.Dispose();
            reason = ex.Message;
            return null;
        }
    }

    public static WipeReceipt WipeFiles(IReadOnlyList<string> paths, int passes,
        Action<int, int>? progress = null, Func<bool>? cancelled = null)
    {
        passes = Math.Clamp(passes, 1, MaxPasses);
        var items = new List<WipeOutcome>();
        var wiped = 0;
        var failed = 0;
        long bytes = 0;
        var wasCancelled = false;
        var list = (paths ?? []).Take(MaxFiles + 1).ToArray();
        if (list.Length > MaxFiles)
            return new WipeReceipt(0, 0, 0, [new WipeOutcome("", false, Loc.Tr($"Слишком много файлов за один раз (максимум {MaxFiles})."))], false);

        var done = 0;
        foreach (var path in list)
        {
            if (cancelled?.Invoke() == true) { wasCancelled = true; break; }
            done++;
            progress?.Invoke(done, list.Length);
            var handle = OpenPinnedTarget(path, out var why);
            if (handle is null)
            {
                failed++;
                items.Add(new WipeOutcome(path, false, Loc.Tr($"Отклонено политикой: {why}")));
                continue;
            }
            using (handle)
            {
                try
                {
                    var length = new FileInfo(path).Length;
                    var buffer = new byte[1 << 20];
                    var completedPasses = 0;
                    var passInterrupted = false;
                    using (var fs = new FileStream(handle, FileAccess.Write, bufferSize: 1 << 16, isAsync: false))
                    {
                        for (var pass = 0; pass < passes; pass++)
                        {
                            if (cancelled?.Invoke() == true) { passInterrupted = true; break; }
                            fs.Position = 0;
                            long left = length;
                            while (left > 0)
                            {
                                if (cancelled?.Invoke() == true) { passInterrupted = true; break; }
                                var chunk = (int)Math.Min(buffer.Length, left);
                                RandomNumberGenerator.Fill(buffer.AsSpan(0, chunk));
                                fs.Write(buffer, 0, chunk);
                                left -= chunk;
                            }
                            if (passInterrupted) break;
                            fs.Flush(flushToDisk: true);
                            completedPasses++;
                        }
                        if (passInterrupted || completedPasses < passes)
                        {
                            // Never truncate to zero on cancel: the file is already partly
                            // overwritten, and deleting/truncating it must only happen on a full pass set.
                            if (passInterrupted) wasCancelled = true;
                            failed++;
                            items.Add(new WipeOutcome(path, false, wasCancelled
                                ? Loc.Tr("Отменено во время перезаписи: файл уже частично изменён и НЕ удалён (исходные данные частично потеряны).")
                                : Loc.Tr("Перезапись не завершена; файл не удалён.")));
                            continue;
                        }
                        fs.SetLength(0);
                        fs.Flush(flushToDisk: true);
                        // Dispose of the handle only AFTER setting delete disposition on the
                        // exact pinned file (while the FileStream still holds it open).
                        if (!SafeFileOps.TryDeleteByHandle(handle))
                            throw new IOException(Loc.Tr("Windows не подтвердила удаление затёртого файла по хэндлу."));
                    }
                    wiped++;
                    bytes += length;
                    items.Add(new WipeOutcome(path, true, Loc.Tr($"Затёрто и удалено ({passes} проход(ов)).")));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    failed++;
                    items.Add(new WipeOutcome(path, false, Loc.Tr($"Ошибка: {ex.Message}")));
                }
            }
            if (wasCancelled) break;
        }
        return new WipeReceipt(wiped, failed, bytes, items.ToArray(), wasCancelled);
    }

    /// <summary>Overwrites free space of a volume with a temporary file, keeping a 128 MB reserve.
    /// Temporary files are always removed in finally, including on errors. Ok is true only when
    /// every requested pass completed and the temporary file was removed.</summary>
    public static (long WrittenBytes, bool Ok, string Detail) WipeFreeSpace(string root, int passes,
        long maxBytes, Func<bool>? cancelled = null)
    {
        passes = Math.Clamp(passes, 1, MaxPasses);
        string? file = null;
        long written = 0;
        var completedPasses = 0;
        var cancelledSeen = false;
        string? error = null;
        var cleanupFailed = false;

        try
        {
            var fullRoot = Path.GetFullPath(root);
            var drive = new DriveInfo(fullRoot);
            if (!drive.IsReady) return (0, false, Loc.Tr("Том недоступен."));
            if (SafeFileOps.IsReparsePoint(fullRoot))
                return (0, false, Loc.Tr("Корень тома является ссылкой — отказано."));
            var limit = Math.Min(Math.Max(0, maxBytes), Math.Max(0, drive.AvailableFreeSpace - 128L * 1024 * 1024));
            if (limit <= 0) return (0, false, Loc.Tr("Недостаточно свободного места для затирания (нужен запас 128 МБ)."));
            file = Path.Combine(fullRoot, "optibox-wipe-" + Guid.NewGuid().ToString("N") + ".tmp");
            var buffer = new byte[1 << 20];

            using (var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       bufferSize: 1 << 16, options: FileOptions.WriteThrough))
            {
                for (var pass = 0; pass < passes; pass++)
                {
                    fs.Position = 0;
                    long left = limit;
                    while (left > 0)
                    {
                        if (cancelled?.Invoke() == true) { cancelledSeen = true; break; }
                        var chunk = (int)Math.Min(buffer.Length, left);
                        RandomNumberGenerator.Fill(buffer.AsSpan(0, chunk));
                        fs.Write(buffer, 0, chunk);
                        written += chunk;
                        left -= chunk;
                    }
                    if (cancelledSeen) break;
                    fs.Flush(flushToDisk: true);
                    completedPasses++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
        }
        finally
        {
            if (file is not null)
            {
                try
                {
                    if (File.Exists(file) && !SafeFileOps.IsReparsePoint(file)) File.Delete(file);
                    if (File.Exists(file)) cleanupFailed = true;
                }
                catch { cleanupFailed = true; }
            }
        }

        var ok = error is null && !cleanupFailed && !cancelledSeen && completedPasses == passes;
        var detail = error is not null
            ? Loc.Tr($"Затирание свободного места не выполнено: {error}")
            : cleanupFailed
                ? Loc.Tr("Затирание свободного места: не удалось удалить временный файл — проверьте корень диска вручную.")
                : cancelledSeen
                    ? Loc.Tr($"Затирание отменено: завершено полных проходов {completedPasses} из {passes}, записано {ByteSize.Format(written)}.")
                    : Loc.Tr($"Свободное место перезаписано: {ByteSize.Format(written)} ({completedPasses} из {passes} проход(ов)).");
        return (written, ok, detail);
    }
}
