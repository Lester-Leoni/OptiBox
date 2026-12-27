using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wc.Core.Platform;

namespace Wc.Core.Settings;

/// <summary>Plan v3 S8: optional second layer for protected CLI writes — one-time GUI-issued
/// confirmation tokens. Real privilege boundary remains UAC and the closed broker; these tokens
/// prevent an AI agent from silently granting itself --yes without an explicit human click.
/// Store contains ONLY SHA-256(token), RequestHash, ExpiresUtc, Used, wrapped in DPAPI CurrentUser.
/// Any IO/DPAPI/size/mutex failure in TryConsume is FAIL-CLOSED (returns false).</summary>
public sealed class CliConfirmationService
{
    public const int TokenLifetimeMinutes = 5;
    public const int TokenByteLength = 32;

    private static readonly byte[] Entropy = "OptiBox-AgentConfirmTokens-v1"u8.ToArray();
    private static readonly string MutexName = @"Local\OptiBox.AgentTokens";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _path;
    private readonly long _maxBytes;

    public CliConfirmationService(string? storePathOverride = null, long maxBytes = 256 * 1024)
    {
        _path = storePathOverride ?? Path.Combine(WcPaths.DefaultRoot, "agent-confirm-tokens.dat");
        _maxBytes = Math.Max(128, maxBytes);
    }

    public string StorePath => _path;

    private sealed class TokenRecord
    {
        public string TokenSha256 { get; set; } = "";
        public string RequestHash { get; set; } = "";
        public DateTime ExpiresUtc { get; set; }
        public bool Used { get; set; }
    }

    /// <summary>Canonical hash over clean request parameters. Confirmation plumbing flags
    /// (confirm-token / request-token / yes) are intentionally NOT part of the parameters:
    /// changing --rules, --preset, --permanent, --elevate or --what-if changes the hash.</summary>
    public static string ComputeCleanRequestHash(string? preset, string? rules, bool elevate,
        bool permanent, bool whatIf, IEnumerable<string>? positionals = null, string verb = "clean")
    {
        var ruleIds = (rules ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(r => r.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToArray();
        var pos = string.Join('\u001f', positionals ?? []);
        var canonical = string.Join("\n", new[]
        {
            "verb=" + (verb ?? "clean").Trim().ToLowerInvariant(),
            "preset=" + (preset ?? "").Trim().ToLowerInvariant(),
            "rules=" + string.Join(',', ruleIds),
            "elevate=" + (elevate ? "1" : "0"),
            "permanent=" + (permanent ? "1" : "0"),
            "whatIf=" + (whatIf ? "1" : "0"),
            "pos=" + pos,
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static string ComputeFromOptions(string? preset, string? rules, bool elevate,
        bool permanent, bool whatIf, IEnumerable<string>? positionals = null) =>
        ComputeCleanRequestHash(preset, rules, elevate, permanent, whatIf, positionals);

    /// <summary>Human-readable description built from the exact parameters that will execute.</summary>
    public static string DescribeCleanRequest(string? preset, string? rules, bool elevate, bool permanent, bool whatIf)
    {
        var ruleText = string.IsNullOrWhiteSpace(rules) ? Loc.Tr("по выбранному пресету (или все правила в пресете)") : rules.Trim();
        var launchMode = elevate ? Loc.Tr("через повышенного агента (UAC)") : Loc.Tr("внутри процесса текущего пользователя (без UAC)");
        var deleteMode = permanent ? Loc.Tr("безвозвратно (--permanent, мимо Корзины)") : Loc.Tr("только в Корзину Windows (--permanent выключен)");
        return Loc.Tr($"Команда очистки: пресет «{(string.IsNullOrWhiteSpace(preset) ? "default" : preset)}», правила: {ruleText}. ") +
            Loc.Tr($"Режим запуска: {launchMode}, ") +
            Loc.Tr($"режим удаления: {deleteMode}. ") +
            (whatIf ? Loc.Tr("Режим --what-if: только предпросмотр без изменений.") : Loc.Tr("Режим реального изменения файлов после подтверждения."));
    }

    public string IssueToken(string requestHash, DateTime nowUtc)
    {
        if (!IsHex64(requestHash)) throw new ArgumentException("requestHash must be 64 hex characters.", nameof(requestHash));
        return WithMutex(() =>
        {
            var list = LoadRecords();
            // Drop long-expired records and keep list bounded.
            list.RemoveAll(r => r.ExpiresUtc < nowUtc.AddHours(-1) || r.Used && r.ExpiresUtc < nowUtc.AddMinutes(-30));
            var raw = RandomNumberGenerator.GetBytes(TokenByteLength);
            var token = Convert.ToBase64String(raw);
            CryptographicOperations.ZeroMemory(raw);
            list.Add(new TokenRecord
            {
                TokenSha256 = TokenHash(token),
                RequestHash = requestHash.ToLowerInvariant(),
                ExpiresUtc = nowUtc.AddMinutes(TokenLifetimeMinutes),
                Used = false,
            });
            while (list.Count > 50) list.RemoveAt(0);
            SaveRecords(list);
            return token;
        });
    }

    public bool TryConsume(string? token, string requestHash, DateTime nowUtc, out string reason)
    {
        reason = "";
        try
        {
            if (string.IsNullOrWhiteSpace(token) || !IsHex64(requestHash))
            { reason = "token-invalid-input"; return false; }
            var tokenSha = TokenHash(token.Trim());
            var reqLower = requestHash.ToLowerInvariant();

            var why = "";
            var ok = WithMutex(() =>
            {
                var list = LoadRecords();
                var rec = list.FirstOrDefault(r => ConstantTimeHexEquals(r.TokenSha256, tokenSha));
                if (rec is null) { why = "token-not-found"; return false; }
                if (rec.Used) { why = "token-already-used"; return false; }
                if (nowUtc >= rec.ExpiresUtc) { why = "token-expired"; return false; }
                if (!ConstantTimeHexEquals(rec.RequestHash, reqLower))
                { why = "request-hash-mismatch"; return false; }

                // Atomically mark used BEFORE returning so replay fails even if the caller crashes next.
                rec.Used = true;
                SaveRecords(list);
                return true;
            });
            reason = why;
            return ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or InvalidOperationException or JsonException)
        {
            reason = "token-store-fail-closed:" + ex.GetType().Name;
            return false;
        }
    }

    private T WithMutex<T>(Func<T> action)
    {
        using var m = new Mutex(initiallyOwned: false, MutexName);
        var owns = false;
        try
        {
            try { owns = m.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { owns = true; }
            if (!owns) throw new IOException("Timed out acquiring AgentTokens mutex.");
            return action();
        }
        finally
        {
            if (owns) { try { m.ReleaseMutex(); } catch { } }
        }
    }

    private List<TokenRecord> LoadRecords()
    {
        if (SafeFileOps.IsReparsePoint(_path)) throw new IOException("Token store is a reparse point.");
        if (!File.Exists(_path)) return [];
        var info = new FileInfo(_path);
        if (info.Length <= 0 || info.Length > _maxBytes) throw new IOException("Token store size out of bounds.");
        var blob = SafeFileOps.ReadAllBytesNoFollowLimited(_path, _maxBytes);
        var plain = ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<List<TokenRecord>>(plain, JsonOptions) ?? []; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void SaveRecords(List<TokenRecord> list)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(list, JsonOptions);
        try
        {
            var blob = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            SafeFileOps.WriteAllBytesNoFollow(_path, blob);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static string TokenHash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static bool IsHex64(string? s) =>
        s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' || c is >= 'a' and <= 'f' || c is >= 'A' and <= 'F');

    private static bool ConstantTimeHexEquals(string? a, string? b)
    {
        if (!IsHex64(a) || !IsHex64(b)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(a!),
            Convert.FromHexString(b!));
    }
}
