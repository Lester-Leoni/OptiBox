using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Wc.Core.Journal;

/// <summary>
/// HMAC integrity provider for journal session files (audit H-4 + Н-1/Н-2).
///
/// DPAPI CurrentUser protects confidentiality only, and its entropy is a public
/// source constant - any process of the same user can decrypt a session file,
/// rewrite the recorded "before" state and re-encrypt it. The revert runs in the
/// ELEVATED agent, so a forged before-state would be replayed into HKLM with
/// administrator rights.
///
/// The fix: every session file is signed with HMAC-SHA256 under a machine key
/// (C:\ProgramData\OptiBox\journal.key) whose ACL grants access only to
/// SYSTEM and Administrators. The elevated agent signs and verifies; a same-user
/// (medium integrity) process cannot read the key and therefore cannot forge a
/// signature. It can still delete or corrupt files - that breaks revert
/// availability, never integrity, and surfaces as an honest refusal (M-10).
///
/// File format: "WCJ2" magic + 32-byte MAC + DPAPI ciphertext (encrypt-then-MAC).
/// Files without the magic are pre-H-4 legacy sessions. No production path
/// re-signs an unauthenticated session; read-only display is not authority to revert.
///
/// Provider states (audit Н-2а/Н-2б):
///   Ready    - key read, DACL verified and re-asserted: sign + strict verify;
///   Keyless  - key missing and could not be created: strict WITHOUT signing - unsigned
///              files are refused, nothing silently degrades to DPAPI-only;
///   Tampered - the key file exists but carries a foreign DACL/owner or is junk: never
///              accepted and never healed, every execution-path load is refused;
///   Display  - non-elevated context (UI journal page): display-only, never strict.
/// Degradation (Keyless/Tampered) is visible: DegradationNote goes into the agent trace
/// and the apply-batch DTO, which the UI prints.
/// </summary>
public sealed class JournalMac
{
    public const int MacLength = 32;
    private static readonly byte[] Magic = "WCJ2"u8.ToArray();

    public enum MacState { Ready, Keyless, Tampered, Display }

    private readonly byte[]? _key;
    private readonly MacState _state;
    private readonly bool _keyJustCreated;
    private readonly string? _degradedNote;

    private JournalMac(MacState state, byte[]? key = null, bool keyJustCreated = false,
        string? degradedNote = null, bool isProduction = false)
    {
        _state = state;
        _key = key;
        _keyJustCreated = keyJustCreated;
        _degradedNote = degradedNote;
        IsProduction = isProduction;
    }

    /// <summary>Production provider. Elevated = production semantics: verify the existing
    /// key's DACL/owner (foreign = Tampered), create when missing (Keyless if that fails).
    /// Non-elevated = Display: the hardened ACL keeps the key away by design.</summary>
    public static JournalMac Machine() =>
        MachineCore(Platform.NativeProcess.IsElevated(), MachineKeyPath, SessionIndexPath);

    /// <summary>Tail-2 (VERIFY alpha4 §3 п.2): the elevated decision is extracted so tests
    /// can exercise the REAL production provider (including per-write index ACL hardening
    /// and index DACL verification) against temp paths - Machine() keeps only the
    /// environment check. EVERY elevated branch returns isProduction: true.</summary>
    /// <param name="reader">Test seam: simulates the elevated key read (item 1).</param>
    /// <param name="harden">Test seam: production performs DACL re-assertion on the key,
    /// folder and index; tests on temp paths pass false (non-elevated processes cannot
    /// re-read admin-only files, so the hardening side effects would break the test).</param>
    internal static JournalMac MachineCore(bool elevated, string keyPath, string indexPath,
        Func<string, byte[]>? reader = null, bool harden = true)
    {
        if (!elevated)
            return new JournalMac(MacState.Display); // display: never production

        var (key, tampered, exists) = ReadAndHardenKey(keyPath, strictOwner: true, reader: reader, harden: harden);
        if (tampered) return new JournalMac(MacState.Tampered, isProduction: true);
        if (key is not null)
        {
            // round-3 item 4: re-assert the folder and index ACLs on every elevated run,
            // even when they pre-existed with a default (weak) DACL
            if (harden) HardenAcl(Path.GetDirectoryName(keyPath)!);
            if (harden && File.Exists(indexPath)) HardenAcl(indexPath);
            return new JournalMac(MacState.Ready, key, isProduction: true);
        }

        // item 1: an existing but unreadable key is NEVER silently overwritten
        if (exists)
            return new JournalMac(MacState.Keyless, degradedNote:
                Loc.Tr("ключ целостности журнала существует, но нечитается - перезапись ЗАПРЕЩЕНА, откат отказывается до разбора"),
                isProduction: true);

        // key missing: try to create it (this run becomes the one migration window)
        if (TryCreateMachineKey(keyPath, indexPath, harden, out var created))
            return new JournalMac(MacState.Ready, created, keyJustCreated: true, isProduction: true);
        return new JournalMac(MacState.Keyless, isProduction: true);
    }

    /// <summary>item 1: the decision over a key that exists but could not be read.
    /// An existing key is NEVER silently overwritten.</summary>
    internal static JournalMac ResolveState(byte[]? key, bool tampered, bool exists)
    {
        if (tampered) return new JournalMac(MacState.Tampered, isProduction: true);
        if (key is not null) return new JournalMac(MacState.Ready, key);
        if (exists)
            return new JournalMac(MacState.Keyless, degradedNote:
                Loc.Tr("ключ целостности журнала существует, но нечитается - перезапись ЗАПРЕЩЕНА, откат отказывается до разбора"));
        if (TryCreateMachineKey(MachineKeyPath, SessionIndexPath, harden: true, out var created))
            return new JournalMac(MacState.Ready, created, keyJustCreated: true, isProduction: true);
        return new JournalMac(MacState.Keyless, isProduction: true);
    }

    /// <summary>Test provider with an explicit in-memory key (no migration trigger
    /// unless <paramref name="justCreated"/> simulates the key-creation moment).</summary>
    public static JournalMac ForKey(byte[] key, bool justCreated = false)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new JournalMac(MacState.Ready, (byte[])key.Clone(), justCreated);
    }

    /// <summary>Test provider for the Н-2б degradation: strict WITHOUT a key - unsigned
    /// files are refused and nothing can be verified.</summary>
    public static JournalMac DegradedKeyless() => new(MacState.Keyless);

    /// <summary>Test provider for the Tampered state: the key file is compromised -
    /// round-3 item 2 makes this state refuse batches entirely.</summary>
    internal static JournalMac Tampered() => new(MacState.Tampered);

    internal byte[]? DeriveSubkey(ReadOnlySpan<byte> info, int length = 32)
    {
        if (_key is null || _state != MacState.Ready) return null;
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, length, salt: null, info: info.ToArray());
    }

    /// <summary>Test provider with production semantics (ACL hardening/verification ON):
    /// lets non-elevated tests exercise the production ACL code paths on plain files.</summary>
    internal static JournalMac ForKeyProduction(byte[] key, bool justCreated = false) =>
        new JournalMac(MacState.Ready, (byte[])key.Clone(), justCreated, isProduction: true);

    /// <summary>Test/legacy provider: display semantics, files written and read unsigned.</summary>
    public static JournalMac Unsigned() => new(MacState.Display);

    public MacState State => _state;
    /// <summary>True only for the production Machine() provider: ACL hardening/verification
    /// of the key and the session index applies to production contexts only - test providers
    /// (ForKey etc.) exercise the logic on plain temp files without DACL side effects.</summary>
    public bool IsProduction { get; }
    /// <summary>True when Persist() signs the file.</summary>
    public bool CanSign => _state == MacState.Ready;
    /// <summary>True when a signature can actually be verified.</summary>
    public bool CanVerify => _state == MacState.Ready;
    /// <summary>True on production (elevated) paths: unsigned (legacy) session files are
    /// refused on the execution path even when the key itself is unavailable (Н-2б).</summary>
    public bool Strict => _state is MacState.Ready or MacState.Keyless or MacState.Tampered;
    /// <summary>True only in the elevated run that CREATED the key - the one and only
    /// migration window (audit Н-1).</summary>
    public bool KeyJustCreated => _keyJustCreated;

    /// <summary>Human-visible degradation for trace + UI ("" = healthy, audit Н-2б).</summary>
    public string DegradationNote => _degradedNote ?? (_state switch
    {
        MacState.Keyless => Loc.Tr("защита журнала ослаблена: ключ недоступен. Изменения и откат без проверяемой подписи запрещены"),
        MacState.Tampered => Loc.Tr("файл ключа целостности журнала подменён или имеет чужой DACL: откат журнала ОТКЛОНЯЕТСЯ до разбора"),
        _ => "",
    });

    public byte[]? Sign(byte[] data)
    {
        if (_key is null) return null;
        using var hmac = new HMACSHA256(_key);
        return hmac.ComputeHash(data);
    }

    public bool Verify(byte[] data, byte[] mac)
    {
        if (_key is null || mac.Length != MacLength) return false;
        using var hmac = new HMACSHA256(_key);
        return CryptographicOperations.FixedTimeEquals(hmac.ComputeHash(data), mac);
    }

    // ---------------- envelope format ----------------

    public static bool IsSignedFile(byte[] bytes) =>
        bytes.Length > Magic.Length + MacLength && bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic);

    public static (byte[] Mac, byte[] Ciphertext) SplitEnvelope(byte[] bytes)
    {
        if (!IsSignedFile(bytes))
            throw new InvalidOperationException("not a signed journal envelope");
        return (bytes[Magic.Length..(Magic.Length + MacLength)], bytes[(Magic.Length + MacLength)..]);
    }

    public static byte[] BuildEnvelope(byte[] mac, byte[] ciphertext)
    {
        var payload = new byte[Magic.Length + mac.Length + ciphertext.Length];
        Buffer.BlockCopy(Magic, 0, payload, 0, Magic.Length);
        Buffer.BlockCopy(mac, 0, payload, Magic.Length, mac.Length);
        Buffer.BlockCopy(ciphertext, 0, payload, Magic.Length + mac.Length, ciphertext.Length);
        return payload;
    }

    // ---------------- machine key ----------------

    public static string MachineKeyPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OptiBox", "journal.key");

    /// <summary>Н-3: admin-only session index next to the key - same-user processes can
    /// neither rewrite it nor rewind its timestamps.</summary>
    public static string SessionIndexPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OptiBox", "journal.index");

    /// <summary>Н-2а: reads an existing key only after its DACL passes; re-asserts the
    /// expected DACL in place (drift heals, a foreign DACL never does). A key that any
    /// non-admin principal could read is compromised - rejected, never healed-and-kept.
    /// Exists=true + Key=null means "the file is there but could not be read" - callers
    /// must NEVER overwrite it (round-3 item 1).</summary>
    internal static (byte[]? Key, bool Tampered, bool Exists) ReadAndHardenKey(string path, bool strictOwner,
        Func<string, byte[]>? reader = null, bool harden = true)
    {
        reader ??= File.ReadAllBytes;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                if (Platform.SafeFileOps.IsReparsePoint(dir))
                    return (null, true, File.Exists(path));
                if (strictOwner && string.Equals(path, MachineKeyPath, StringComparison.OrdinalIgnoreCase)
                    && !Platform.SafeFileOps.IsAdminOwnedDirectorySafe(dir))
                    return (null, true, File.Exists(path));
            }
            if (!File.Exists(path)) return (null, false, false); // missing: not tampered
            if (Platform.SafeFileOps.IsReparsePoint(path)) return (null, true, true);
            var fi = new FileInfo(path);
            var sec = fi.GetAccessControl();
            if (!DaclAcceptable(sec)) return (null, true, true);
            var key = reader(path);
            if (strictOwner && !OwnerIsAdminOrSystem(sec)) return (null, true, true);
            if (harden) HardenAcl(path); // re-assert the expected minimal DACL
            sec = fi.GetAccessControl();
            if (!DaclAcceptable(sec) || !sec.AreAccessRulesProtected) return (null, true, true);
            if (strictOwner && !OwnerIsAdminOrSystem(sec)) return (null, true, true);
            return key.Length >= 16 ? (key, false, true) : (null, true, true); // junk/short key = planted
        }
        catch (UnauthorizedAccessException)
        {
            // we are elevated and still cannot read it: foreign ACL = tampered (Н-2а)
            return (null, true, true);
        }
        catch (IOException)
        {
            // transient I/O on an EXISTING file: never overwrite, never sign (item 1)
            return (null, false, true);
        }
    }

    internal static bool DaclAcceptable(FileSecurity sec)
    {
        foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            if (rule.IdentityReference is not SecurityIdentifier sid || !IsAdminSid(sid))
                return false; // any grant to a non-admin principal = foreign key
        }
        return true;
    }

    private static bool OwnerIsAdminOrSystem(FileSecurity sec) =>
        sec.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && IsAdminSid(owner);

    private static bool IsAdminSid(SecurityIdentifier? sid) =>
        sid is not null &&
        (sid.Equals(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)) ||
         sid.Equals(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));

    private static bool TryCreateMachineKey(string keyPath, string indexPath, bool harden, out byte[]? key)
    {
        try
        {
            var dir = Path.GetDirectoryName(keyPath)!;
            var production = harden && string.Equals(keyPath, MachineKeyPath, StringComparison.OrdinalIgnoreCase);
            if (production)
            {
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var directorySecurity = new DirectorySecurity();
                directorySecurity.SetOwner(admins);
                directorySecurity.SetAccessRuleProtection(true, false);
                foreach (var sid in new[] { admins, system })
                    directorySecurity.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                directorySecurity.CreateDirectory(dir);
                if (!Platform.SafeFileOps.IsAdminOwnedDirectorySafe(dir))
                {
                    key = null;
                    return false;
                }

                var fileSecurity = new FileSecurity();
                fileSecurity.SetOwner(admins);
                fileSecurity.SetAccessRuleProtection(true, false);
                foreach (var sid in new[] { admins, system })
                    fileSecurity.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
                var newKey = RandomNumberGenerator.GetBytes(32);
                using (var stream = new FileInfo(keyPath).Create(FileMode.CreateNew, FileSystemRights.Write,
                           FileShare.None, 4096, FileOptions.WriteThrough, fileSecurity))
                {
                    stream.Write(newKey);
                    stream.Flush(flushToDisk: true);
                }
                var verified = ReadAndHardenKey(keyPath, strictOwner: true, harden: false);
                key = verified.Key;
                return key is not null;
            }

            var dirExisted = Directory.Exists(dir);
            if (dirExisted && Platform.SafeFileOps.IsReparsePoint(dir))
            {
                key = null;
                return false;
            }
            Platform.SafeFileOps.EnsureSafeDirectory(dir);
            if (Platform.SafeFileOps.IsReparsePoint(dir))
            {
                key = null;
                return false;
            }
            if (harden) HardenAcl(dir);
            // item 1: a pre-existing key file is never overwritten (belt and suspenders
            // behind the File.Exists check in MachineCore())
            if (File.Exists(keyPath))
            {
                key = null;
                return false;
            }
            key = RandomNumberGenerator.GetBytes(32);
            Platform.SafeFileOps.WriteAllBytesNoFollow(keyPath, key);
            if (harden) HardenAcl(keyPath);
            // item 3: a session index pre-existing from an unhardened era gets the same
            // admin-only DACL
            if (harden && File.Exists(indexPath)) HardenAcl(indexPath);
            return true;
        }
        catch
        {
            key = null;
            return false; // Н-2б: this becomes a VISIBLE Keyless degradation, not silence
        }
    }

    /// <summary>Replaces the inherited DACL with SYSTEM + Administrators full control only.</summary>
    internal static void HardenAcl(string path)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        if (Directory.Exists(path))
        {
            var ds = new DirectorySecurity();
            ds.SetAccessRuleProtection(true, false);
            ds.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            ds.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(ds);
        }
        else
        {
            var fs = new FileSecurity();
            fs.SetAccessRuleProtection(true, false);
            fs.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            fs.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(fs);
        }
    }
}
