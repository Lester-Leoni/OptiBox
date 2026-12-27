using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wc.Core.Journal;
using Wc.Core.Platform;

namespace Wc.Core.Clean;

/// <summary>
/// Encrypted persistence for <see cref="CleanScan"/> plans (audit P2-1b).
/// Format: "WCS1" (4) || nonce (12) || GCM tag (16) || AES-256-GCM ciphertext.
/// Key: HKDF-SHA256 from <see cref="JournalMac"/> machine integrity key with domain "optibox/scan-plan/v1".
/// AAD: sessionId (16 bytes) || UTF-8(targetUserSid).
/// </summary>
public static class ScanPlanCrypto
{
    public static readonly TimeSpan PlanLifetime = TimeSpan.FromMinutes(30);
    private static readonly byte[] Magic = "WCS1"u8.ToArray();
    private static readonly byte[] LegacySignedMagic = "WCJ2"u8.ToArray();
    private static readonly byte[] HkdfInfo = "optibox/scan-plan/v1"u8.ToArray();
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static byte[]? Encrypt(CleanScan scan, JournalMac mac)
    {
        var key = mac.DeriveSubkey(HkdfInfo, 32);
        if (key is null) return null;

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(scan);
        var nonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(nonce);
        var tag = new byte[TagSize];
        var ciphertext = new byte[plaintext.Length];
        var aad = BuildAad(scan.SessionId, scan.TargetUserSid);

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(key);
        }

        var output = new byte[Magic.Length + NonceSize + TagSize + ciphertext.Length];
        Magic.CopyTo(output, 0);
        nonce.CopyTo(output, Magic.Length);
        tag.CopyTo(output, Magic.Length + NonceSize);
        ciphertext.CopyTo(output, Magic.Length + NonceSize + TagSize);
        return output;
    }

    public static CleanScan? Decrypt(byte[] envelope, JournalMac mac, Guid expectedSessionId,
        string expectedTargetSid, out string? tamperReason)
    {
        tamperReason = null;
        if (!mac.CanVerify)
        {
            tamperReason = Loc.Tr("план очистки не может быть проверен: ключ целостности недоступен — выполните СКАНИРОВАНИЕ заново");
            return null;
        }
        if (envelope.Length >= LegacySignedMagic.Length &&
            envelope.AsSpan(0, LegacySignedMagic.Length).SequenceEqual(LegacySignedMagic))
        {
            tamperReason = Loc.Tr("план очистки устарел (требуется пересканирование) — выполните СКАНИРОВАНИЕ заново");
            return null;
        }
        if (envelope.Length < Magic.Length + NonceSize + TagSize ||
            !envelope.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            tamperReason = Loc.Tr("план очистки повреждён или не зашифрован — выполните СКАНИРОВАНИЕ заново");
            return null;
        }

        var key = mac.DeriveSubkey(HkdfInfo, 32);
        if (key is null)
        {
            tamperReason = Loc.Tr("план очистки не может быть расшифрован: ключ целостности недоступен — выполните СКАНИРОВАНИЕ заново");
            return null;
        }

        var span = envelope.AsSpan();
        var nonce = span.Slice(Magic.Length, NonceSize);
        var tag = span.Slice(Magic.Length + NonceSize, TagSize);
        var ciphertext = span.Slice(Magic.Length + NonceSize + TagSize);
        var plaintext = new byte[ciphertext.Length];
        var aad = BuildAad(expectedSessionId, expectedTargetSid);

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return JsonSerializer.Deserialize<CleanScan>(plaintext);
        }
        catch (CryptographicException)
        {
            tamperReason = Loc.Tr("подпись или шифр плана очистки не совпадает (файл подменён) — выполните СКАНИРОВАНИЕ заново");
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static int CleanupExpired(string scansDir, DateTime nowUtc, TimeSpan? maxAge = null)
    {
        var limit = maxAge ?? PlanLifetime;
        if (!Directory.Exists(scansDir) || SafeFileOps.IsReparsePoint(scansDir)) return 0;
        var deleted = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(scansDir, "*.scan.json"))
            {
                try
                {
                    if (SafeFileOps.IsReparsePoint(file)) continue;
                    var age = nowUtc - File.GetLastWriteTimeUtc(file);
                    if (age > limit)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch { /* best effort */ }
            }
        }
        catch { /* best effort */ }
        return deleted;
    }

    private static byte[] BuildAad(Guid sessionId, string? targetUserSid)
    {
        var sidBytes = Encoding.UTF8.GetBytes(targetUserSid ?? "");
        var aad = new byte[16 + sidBytes.Length];
        sessionId.TryWriteBytes(aad.AsSpan(0, 16));
        sidBytes.CopyTo(aad, 16);
        return aad;
    }
}
