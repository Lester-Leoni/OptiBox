using System.Globalization;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using Wc.Core.Changes;
using Wc.Core.Journal;

namespace Wc.Core.Primitives;

/// <summary>Path parsing helpers. Catalog paths use the "HKLM:\..." PS-style form;
/// reg.exe needs "HKLM\..." (BleachBit lesson: always the 64-bit view).</summary>
public static class RegistryPath
{
    /// <summary>HKCU:\ resolves to the TARGET user's hive (HKEY_USERS\SID) when the agent
    /// was elevated with another account's credentials - see <see cref="Platform.UserContext"/>.
    /// Round-3 item 13: HKEY_USERS paths are accepted ONLY for the target/current user's
    /// own hive (defense in depth - no arbitrary hive probing, no S-1-5-18).</summary>
    public static (RegistryHive Hive, string SubKey) Parse(string path)
    {
        var p = path.Replace('/', '\\');
        if (p.StartsWith(@"HKLM:\", StringComparison.OrdinalIgnoreCase)) return (RegistryHive.LocalMachine, p[6..]);
        if (p.StartsWith(@"HKCU:\", StringComparison.OrdinalIgnoreCase))
            return Platform.UserContext.TargetSid is { } sid
                ? (RegistryHive.Users, sid + "\\" + p[6..])
                : (RegistryHive.CurrentUser, p[6..]);
        if (p.StartsWith(@"HKEY_USERS\", StringComparison.OrdinalIgnoreCase))
        {
            var rest = p[11..];
            var own = Platform.UserContext.TargetSid ?? CurrentSid();
            if (!rest.StartsWith(own + "\\", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(rest, own, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(
                    $"HKEY_USERS path is outside the target user's hive: {path}");
            return (RegistryHive.Users, rest);
        }
        throw new ArgumentException($"Unsupported registry path root: {path}");
    }

    private static string CurrentSid()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return id.User?.Value ?? "";
    }

    public static string ToRegExeForm(string path)
    {
        var p = path.Replace('/', '\\');
        if (p.StartsWith(@"HKLM:\", StringComparison.OrdinalIgnoreCase)) return "HKLM\\" + p[6..];
        if (p.StartsWith(@"HKCU:\", StringComparison.OrdinalIgnoreCase))
            return Platform.UserContext.TargetSid is { } sid ? $@"HKU\{sid}\{p[6..]}" : "HKCU\\" + p[6..];
        if (p.StartsWith(@"HKEY_USERS\", StringComparison.OrdinalIgnoreCase)) return p;
        throw new ArgumentException($"Unsupported registry path root: {path}");
    }
}

/// <summary>Snapshot of one registry value at a point in time. Raw is the unexpanded payload.</summary>
public sealed record RegistryBefore(bool Existed, RegistryValueKind Kind, object? Raw);

/// <summary>Serializable state of one value (goes into the DPAPI journal).
/// CreatedShellKey (round-3 item 15): the full subkey form when the apply had to CREATE
/// the whole key path - its revert deletes that empty shell, not just the value.
/// Null for pre-alpha4 journal records (legacy) and for ops on existing keys.</summary>
public sealed record RegistryOpData(string Path, string Name, bool Existed, int Kind, string? RawText,
    string? CreatedShellKey = null);

/// <summary>
/// THE single write point for registry values. Every write/remove: read "before" →
/// journal pending → Skip when already equal → mutate → read-back verify → Change with
/// a conflict-aware revert step. Access denied becomes a Refused change, never a silent no-op.
/// </summary>
public sealed class RegistryService
{
    private readonly IJournalSink? _journal;
    public RegistryService(IJournalSink? journal = null) => _journal = journal;

    public Change Write(ChangeSet cs, string path, string name, RegistryValueKind type, string value, bool remove = false)
    {
        var target = $"{path}\\{name}";
        var before = ReadValue(path, name);

        Change change;
        if (remove)
        {
            change = before is null
                ? new Change(ChangeKind.NotApplicable, target, "registry key does not exist", null)
                : !before.Existed
                    ? new Change(ChangeKind.Skip, target, "value already absent", null)
                    : RemoveValue(target, path, name, before);
        }
        else
        {
            var raw = ToRawValue(type, value);
            change = before is { Existed: true } && SameValue(before.Kind, before.Raw, raw)
                ? new Change(ChangeKind.Skip, target, $"already equals target ({FormatValue(raw)})", null)
                : SetValue(target, path, name, type, raw, before);
        }

        cs.Add(change);
        return change;
    }

    private Change SetValue(string target, string path, string name, RegistryValueKind type, object? raw, RegistryBefore? before)
    {
        var beforeData = StateOf(path, name, before);
        // item 15: did the whole KEY path exist before this write? If not, this apply
        // created it - the revert deletes the empty shell, not only the value.
        var shellCreated = !KeyExists(path);
        var afterData = new RegistryOpData(path, name, true, (int)type, RawToText(type, raw),
            shellCreated ? path : null);
        var entryId = _journal?.RecordPending("registry", target, JsonSerializer.Serialize(beforeData), $"set {type} = {FormatValue(raw)}",
            JsonSerializer.Serialize(afterData));

        try
        {
            if (raw is null)
                throw new InvalidOperationException($"Cannot write a null payload: {target}");
            using var key = OpenWritable(path);
            key.SetValue(name, raw, type);
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            if (entryId is not null) _journal!.Complete(entryId, null, "Refused");
            return new Change(ChangeKind.Refused, target, $"access denied: {ex.Message}", null);
        }

        // read-back verify: applied means applied
        var after = ReadValue(path, name);
        if (after is not { Existed: true } || !SameValue(after.Kind, after.Raw, raw))
        {
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Failed");
            throw new InvalidOperationException($"Registry write not verified after apply: {target}");
        }

        var step = new RegistryValueRevertStep(path, name, beforeData, afterData);
        if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
        return new Change(ChangeKind.Change, target, $"was {FormatState(before)} -> set {FormatValue(raw)}", step);
    }

    private Change RemoveValue(string target, string path, string name, RegistryBefore before)
    {
        var beforeData = StateOf(path, name, before);
        var afterData = new RegistryOpData(path, name, false, (int)RegistryValueKind.None, null);
        var entryId = _journal?.RecordPending("registry", target, JsonSerializer.Serialize(beforeData), "remove value",
            JsonSerializer.Serialize(afterData));

        try
        {
            using var key = OpenWritable(path);
            key.DeleteValue(name, throwOnMissingValue: true);
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            if (entryId is not null) _journal!.Complete(entryId, null, "Refused");
            return new Change(ChangeKind.Refused, target, $"access denied: {ex.Message}", null);
        }

        var check = ReadValue(path, name);
        if (check is { Existed: true })
        {
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Failed");
            throw new InvalidOperationException($"Registry delete not verified after apply: {target}");
        }

        var step = new RegistryValueRevertStep(path, name, beforeData, afterData);
        if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
        return new Change(ChangeKind.Change, target, $"was {FormatState(before)} -> value removed", step);
    }

    // ---------------- read / compare helpers ----------------

    public static RegistryBefore? ReadValue(string path, string name)
    {
        var (hive, sub) = RegistryPath.Parse(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(sub);
        if (key is null) return null; // whole key missing
        var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null) return new RegistryBefore(false, RegistryValueKind.None, null);
        RegistryValueKind kind;
        try { kind = key.GetValueKind(name); }
        catch { kind = RegistryValueKind.Unknown; }
        return new RegistryBefore(true, kind, raw);
    }

    internal static object? ToRawValue(RegistryValueKind type, string value) => type switch
    {
        RegistryValueKind.DWord => int.Parse(value, CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => long.Parse(value, CultureInfo.InvariantCulture),
        RegistryValueKind.String or RegistryValueKind.ExpandString => value,
        RegistryValueKind.MultiString => value.Split('\n'),
        RegistryValueKind.Binary => Convert.FromBase64String(value),
        _ => throw new ArgumentException($"Unsupported registry value kind: {type}"),
    };

    internal static bool SameValue(RegistryValueKind kind, object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        try
        {
            return kind switch
            {
                RegistryValueKind.DWord or RegistryValueKind.QWord =>
                    Convert.ToInt64(a, CultureInfo.InvariantCulture) == Convert.ToInt64(b, CultureInfo.InvariantCulture),
                RegistryValueKind.String or RegistryValueKind.ExpandString =>
                    string.Equals(a.ToString(), b.ToString(), StringComparison.Ordinal),
                RegistryValueKind.MultiString => a is string[] sa && b is string[] sb && sa.SequenceEqual(sb),
                RegistryValueKind.Binary => a is byte[] ba && b is byte[] bb && ba.SequenceEqual(bb),
                _ => string.Equals(a.ToString(), b.ToString(), StringComparison.Ordinal),
            };
        }
        catch
        {
            return false;
        }
    }

    private static RegistryKey OpenWritable(string path)
    {
        var (hive, sub) = RegistryPath.Parse(path);
        var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        var key = root.CreateSubKey(sub, writable: true);
        root.Dispose();
        return key;
    }

    private static bool KeyExists(string path)
    {
        var (hive, sub) = RegistryPath.Parse(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(sub);
        return key is not null;
    }

    private static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException or SecurityException;

    // ---------------- journal (de)serialization ----------------

    public static RegistryOpData StateOf(string path, string name, RegistryBefore? b) => b is null || !b.Existed
        ? new RegistryOpData(path, name, false, (int)RegistryValueKind.None, null)
        : new RegistryOpData(path, name, true, (int)b.Kind, RawToText(b.Kind, b.Raw));

    internal static string? RawToText(RegistryValueKind kind, object? raw) => raw switch
    {
        null => null,
        byte[] bytes => Convert.ToBase64String(bytes),
        string[] multi => string.Join('\n', multi),
        _ => Convert.ToString(raw, CultureInfo.InvariantCulture),
    };

    public static object? TextToRaw(RegistryValueKind kind, string? text) => (kind, text) switch
    {
        (_, null) or (RegistryValueKind.None, _) => null,
        (RegistryValueKind.DWord, var t) => int.Parse(t, CultureInfo.InvariantCulture),
        (RegistryValueKind.QWord, var t) => long.Parse(t, CultureInfo.InvariantCulture),
        (RegistryValueKind.Binary, var t) => Convert.FromBase64String(t),
        (RegistryValueKind.MultiString, var t) => t.Split('\n'),
        (_, var t) => t,
    };

    public static string SerializeState(string path, string name, RegistryBefore? b) =>
        JsonSerializer.Serialize(StateOf(path, name, b));

    public static RegistryValueRevertStep DeserializeStep(string beforeJson, string afterJson)
    {
        var b = JsonSerializer.Deserialize<RegistryOpData>(beforeJson)!;
        var a = JsonSerializer.Deserialize<RegistryOpData>(afterJson)!;
        return new RegistryValueRevertStep(b.Path, b.Name, b, a);
    }

    private static string FormatState(RegistryBefore? b) => b switch
    {
        null => "(key missing)",
        { Existed: false } => "(absent)",
        { } s => $"{s.Kind}={FormatValue(s.Raw)}",
    };

    internal static string FormatValue(object? raw) => raw switch
    {
        null => "(null)",
        string[] m => $"[{string.Join("; ", m)}]",
        byte[] bytes => $"bin[{bytes.Length}]",
        _ => Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "(null)",
    };
}

/// <summary>Conflict-aware revert of one registry value (Kudu rule: newer foreign values
/// are never overwritten; re-read live state and classify before touching anything).</summary>
public sealed class RegistryValueRevertStep : IRevertStep
{
    public RegistryOpData Before { get; }
    public RegistryOpData After { get; }
    private readonly string _path;
    private readonly string _name;

    public RegistryValueRevertStep(string path, string name, RegistryOpData before, RegistryOpData after)
    {
        _path = path;
        _name = name;
        Before = before;
        After = after;
    }

    public string Description => $"registry {_path}\\{_name}";

    public RevertOutcome Revert()
    {
        var live = RegistryService.ReadValue(_path, _name);
        var liveState = live is null
            ? new RegistryBefore(false, RegistryValueKind.None, null)
            : new RegistryBefore(live.Existed, live.Kind, live.Raw);

        if (Matches(liveState, Before)) return RevertOutcome.AlreadyRestored;
        if (!Matches(liveState, After)) return RevertOutcome.Conflict;

        Restore();
        var check = RegistryService.ReadValue(_path, _name);
        var checkState = check is null
            ? new RegistryBefore(false, RegistryValueKind.None, null)
            : new RegistryBefore(check.Existed, check.Kind, check.Raw);
        if (!Matches(checkState, Before)) return RevertOutcome.Failed;

        // item 15: a key path CREATED by this apply is deleted as an empty shell after
        // the value is restored/removed. Only keys with no values and no subkeys are
        // removed; deeper shells are cleaned by their own (reversed-order) reverts.
        if (After.CreatedShellKey is { } shell && !Before.Existed)
        {
            try
            {
                var (hive, sub) = RegistryPath.Parse(shell);
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var shellKey = root.OpenSubKey(sub, writable: true);
                if (shellKey is not null && shellKey.SubKeyCount == 0 && shellKey.ValueCount == 0)
                {
                    using var parent = root.OpenSubKey(ParentOf(sub), writable: true);
                    parent?.DeleteSubKey(LeafOf(sub), throwOnMissingSubKey: false);
                }
            }
            catch { /* a shell that is not empty (someone added data) stays - honest */ }
        }
        return RevertOutcome.Restored;
    }

    private static string ParentOf(string sub) => sub.Contains('\\')
        ? sub[..sub.LastIndexOf('\\')]
        : sub;

    private static string LeafOf(string sub) => sub.Contains('\\')
        ? sub[(sub.LastIndexOf('\\') + 1)..]
        : sub;

    private void Restore()
    {
        var (hive, sub) = RegistryPath.Parse(_path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.CreateSubKey(sub, writable: true);
        if (Before.Existed)
        {
            var raw = RegistryService.TextToRaw((RegistryValueKind)Before.Kind, Before.RawText)
                      ?? throw new InvalidOperationException($"Cannot restore empty value: {_path}\\{_name}");
            key.SetValue(_name, raw, (RegistryValueKind)Before.Kind);
        }
        else
        {
            key.DeleteValue(_name, throwOnMissingValue: false);
        }
    }

    private static bool Matches(RegistryBefore live, RegistryOpData state)
    {
        if (live.Existed != state.Existed) return false;
        if (!live.Existed) return true;
        var raw = RegistryService.TextToRaw((RegistryValueKind)state.Kind, state.RawText);
        return RegistryService.SameValue((RegistryValueKind)state.Kind, live.Raw, raw);
    }
}
