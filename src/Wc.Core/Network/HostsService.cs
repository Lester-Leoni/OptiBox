using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wc.Core.Changes;
using Wc.Core.Journal;
using Wc.Core.Platform;

namespace Wc.Core.Network;

public sealed record HostsEntry(int LineNumber, bool Enabled, string Ip, string Hostname, string Comment, string RawLine);

public enum HostsActionKind { Add, RemoveLine, RestoreDefault }

public sealed record HostsActionRequest(HostsActionKind Action, string Ip = "", string Hostname = "", int LineNumber = 0);

public sealed record HostsOpData(string Path, string Action, string BeforeContent, string AfterContent,
    string BeforeSha256, string AfterSha256);

/// <summary>Safe parser and atomic, journaled editor for Windows hosts file. Never executes external commands
/// and preserves user comments; reverts are conflict-checked by SHA-256 against the live file.</summary>
public static partial class HostsService
{
    public const int MaxHostsFileBytes = 2 * 1024 * 1024;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public const string DefaultTemplateContent =
        "# Copyright (c) 1993-2009 Microsoft Corp.\r\n" +
        "# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.\r\n" +
        "#\r\n" +
        "# 127.0.0.1       localhost\r\n" +
        "# ::1             localhost\r\n";

    public static string DefaultHostsPath => Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$", RegexOptions.CultureInvariant)]
    private static partial Regex HostnamePattern();

    public static bool IsValidIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        var s = ip.Trim();
        return !s.Any(char.IsWhiteSpace) && !s.Contains('%') && IPAddress.TryParse(s, out _);
    }

    public static bool IsValidHostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return false;
        var s = hostname.Trim().TrimEnd('.');
        return s.Length is > 0 and <= 253 && HostnamePattern().IsMatch(s);
    }

    public static (string Content, IReadOnlyList<HostsEntry> Entries, string? Error) Read(string? path = null)
    {
        var target = path ?? DefaultHostsPath;
        try
        {
            if (SafeFileOps.IsReparsePoint(target))
                return ("", [], Loc.Tr("Файл hosts является символической ссылкой — чтение заблокировано."));
            if (!File.Exists(target))
                return ("", [], null);
            using var fs = SafeFileOps.OpenLocalRead(target);
            if (fs.Length > MaxHostsFileBytes)
                return ("", [], Loc.Tr("Файл hosts превышает допустимый размер."));
            using var reader = new StreamReader(fs, Utf8NoBom);
            var text = reader.ReadToEnd();
            return (text, ParseLines(text), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ("", [], ex.Message);
        }
    }

    public static IReadOnlyList<HostsEntry> ParseLines(string content)
    {
        var list = new List<HostsEntry>();
        var lines = (content ?? "").Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var commentIdx = trimmed.IndexOf('#');
            var mapping = (commentIdx >= 0 ? trimmed[..commentIdx] : trimmed).Trim();
            var comment = commentIdx >= 0 ? trimmed[(commentIdx + 1)..].Trim() : "";
            var parts = mapping.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !IPAddress.TryParse(parts[0], out _)) continue;
            for (var p = 1; p < parts.Length; p++)
            {
                list.Add(new HostsEntry(i + 1, true, parts[0], parts[p], comment, raw));
            }
        }
        return list;
    }

    internal static string ApplyEditToText(string beforeText, HostsActionRequest req)
    {
        var normalized = (beforeText ?? "").Replace("\r\n", "\n");
        var lines = normalized.Length == 0 ? [] : normalized.Split('\n').ToList();
        // Drop single trailing empty split if file ended with newline
        bool hadTrailingNewline = beforeText?.EndsWith('\n') == true;
        if (hadTrailingNewline && lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        switch (req.Action)
        {
            case HostsActionKind.RestoreDefault:
                return DefaultTemplateContent;

            case HostsActionKind.Add:
            {
                var ip = req.Ip.Trim();
                var host = req.Hostname.Trim().TrimEnd('.').ToLowerInvariant();
                if (!IsValidIp(ip)) throw new ArgumentException(Loc.Tr("Некорректный IP-адрес."));
                if (!IsValidHostname(host)) throw new ArgumentException(Loc.Tr("Некорректное имя домена."));
                lines.Add($"{ip,-15} {host}");
                break;
            }

            case HostsActionKind.RemoveLine:
            {
                if (req.LineNumber < 1 || req.LineNumber > lines.Count)
                    throw new ArgumentException(Loc.Tr("Указанная строка не найдена в hosts."));
                lines.RemoveAt(req.LineNumber - 1);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(req.Action));
        }

        return lines.Count == 0 ? "" : string.Join("\r\n", lines) + "\r\n";
    }

    public static Change Apply(IJournalSink? journal, HostsActionRequest req, string? pathOverride = null)
    {
        var path = pathOverride ?? DefaultHostsPath;
        var dir = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("invalid hosts path");
        SafeFileOps.EnsureSafeDirectory(dir);
        if (File.Exists(path) && SafeFileOps.IsReparsePoint(path))
            return new Change(ChangeKind.Refused, path, Loc.Tr("файл hosts является ссылкой — изменение запрещено"), null, isError: true);

        string beforeText = "";
        if (File.Exists(path))
        {
            using var fs = SafeFileOps.OpenLocalRead(path);
            if (fs.Length > MaxHostsFileBytes)
                return new Change(ChangeKind.Refused, path, Loc.Tr("Файл hosts превышает допустимый размер."), null, isError: true);
            using var reader = new StreamReader(fs, Utf8NoBom);
            beforeText = reader.ReadToEnd();
        }
        var afterText = ApplyEditToText(beforeText, req);
        var beforeHash = Sha256Hex(beforeText);
        var afterHash = Sha256Hex(afterText);

        if (string.Equals(beforeHash, afterHash, StringComparison.Ordinal))
            return new Change(ChangeKind.Skip, path, Loc.Tr("файл hosts уже в нужном состоянии"), null);

        // Store beforeContent only in beforeData and afterContent only in afterData to avoid
        // triplicating a multi-megabyte hosts file inside the journal entry.
        var beforeData = new HostsOpData(path, req.Action.ToString(), beforeText, "", beforeHash, afterHash);
        var afterData = new HostsOpData(path, req.Action.ToString(), "", afterText, beforeHash, afterHash);
        var entryId = journal?.RecordPending("hosts", path, JsonSerializer.Serialize(beforeData), $"hosts {req.Action}",
            JsonSerializer.Serialize(afterData));

        try
        {
            WriteAtomic(path, afterText);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            journal?.Complete(entryId ?? "", null, "Refused");
            return new Change(ChangeKind.Refused, path, ex.Message, null, isError: true);
        }

        try
        {
            var verifyHash = Sha256Hex(SafeFileOps.ReadAllTextNoFollowLimited(path, MaxHostsFileBytes, Utf8NoBom));
            if (!string.Equals(verifyHash, afterHash, StringComparison.Ordinal))
            {
                journal?.Complete(entryId ?? "", JsonSerializer.Serialize(afterData), "Applied");
                return new Change(ChangeKind.Change, path, Loc.Tr("проверка записи hosts не прошла"),
                    new HostsRevertStep(beforeData, afterData), isError: true);
            }
            journal?.Complete(entryId ?? "", JsonSerializer.Serialize(afterData), "Applied");
            return new Change(ChangeKind.Change, path, Loc.Tr($"файл hosts обновлён ({req.Action})"),
                new HostsRevertStep(beforeData, afterData));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // WriteAtomic already succeeded, so keep the revertable journal entry as Applied.
            journal?.Complete(entryId ?? "", JsonSerializer.Serialize(afterData), "Applied");
            return new Change(ChangeKind.Change, path, ex.Message,
                new HostsRevertStep(beforeData, afterData), isError: true);
        }
    }

    internal static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path)!;
        SafeFileOps.EnsureSafeDirectory(dir);
        var wasReadOnly = false;
        if (File.Exists(path))
        {
            SafeFileOps.VerifyExistingTargetSafe(path);
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                wasReadOnly = true;
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
        }

        var tmp = Path.Combine(dir, $".hosts.{Guid.NewGuid():N}.tmp");
        var replaced = false;
        try
        {
            SafeFileOps.WriteAllTextNoFollow(tmp, content, Utf8NoBom);
            if (File.Exists(path))
                File.Replace(tmp, path, null);
            else
                File.Move(tmp, path);
            replaced = true;
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            if (wasReadOnly && !replaced && File.Exists(path))
            {
                try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly); } catch { }
            }
        }
    }

    internal static string Sha256Hex(string content) =>
        Convert.ToHexString(SHA256.HashData(Utf8NoBom.GetBytes(content ?? "")));
}

public sealed class HostsRevertStep : IRevertStep
{
    private readonly HostsOpData _before;
    private readonly HostsOpData _after;

    public HostsRevertStep(HostsOpData before, HostsOpData after) => (_before, _after) = (before, after);

    public string Description => $"hosts ({_before.Path})";

    public RevertOutcome Revert()
    {
        try
        {
            if (SafeFileOps.IsReparsePoint(_before.Path)) return RevertOutcome.Failed;
            var live = File.Exists(_before.Path)
                ? SafeFileOps.ReadAllTextNoFollowLimited(_before.Path, HostsService.MaxHostsFileBytes, new UTF8Encoding(false))
                : "";
            var liveHash = HostsService.Sha256Hex(live);
            if (string.Equals(liveHash, _before.BeforeSha256, StringComparison.Ordinal))
                return RevertOutcome.AlreadyRestored;
            if (!string.Equals(liveHash, _after.AfterSha256, StringComparison.Ordinal))
                return RevertOutcome.Conflict;

            HostsService.WriteAtomic(_before.Path, _before.BeforeContent);
            var verify = HostsService.Sha256Hex(SafeFileOps.ReadAllTextNoFollowLimited(_before.Path, HostsService.MaxHostsFileBytes, new UTF8Encoding(false)));
            return string.Equals(verify, _before.BeforeSha256, StringComparison.Ordinal)
                ? RevertOutcome.Restored
                : RevertOutcome.Failed;
        }
        catch { return RevertOutcome.Failed; }
    }
}
