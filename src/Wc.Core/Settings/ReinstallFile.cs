using System.Text.Json;
using Wc.Core.Platform;

namespace Wc.Core.Settings;

// Immutable v1 schema: exactly these three IDs and nothing else. Neither an
// instruction nor the result of any former scan is accepted from another PC.
public static class ReinstallFile
{
    public const string Extension = ".wcprofile.json";
    internal const int MaxBytes = 4096;
    private const string Startup = "reviewStartup";
    private const string Diagnostics = "limitOptionalDiagnostics";
    private const string Apps = "reviewInstalledApps";

    public static byte[] Encode(ReinstallChoices choice)
    {
        using var output = new MemoryStream();
        using (var json = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteBoolean(Startup, choice.Startup);
            json.WriteBoolean(Diagnostics, choice.Diagnostics);
            json.WriteBoolean(Apps, choice.Apps);
            json.WriteEndObject();
        }
        return output.ToArray();
    }

    public static ReinstallChoices Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxBytes) throw new InvalidDataException();
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 1
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException();
        int present = 0, selected = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            // Identifiers are plain ASCII literals. Reject escapes and repeated names.
            if (reader.ValueIsEscaped) throw new InvalidDataException();
            int bit = reader.ValueTextEquals(Startup) ? 1 : reader.ValueTextEquals(Diagnostics) ? 2 :
                reader.ValueTextEquals(Apps) ? 4 : 0;
            if (bit == 0 || (present & bit) != 0 || !reader.Read() ||
                reader.TokenType is not (JsonTokenType.True or JsonTokenType.False)) throw new InvalidDataException();
            present |= bit;
            if (reader.GetBoolean()) selected |= bit;
        }
        if (present != 7 || reader.TokenType != JsonTokenType.EndObject || reader.Read())
            throw new InvalidDataException();
        return new((selected & 1) != 0, (selected & 2) != 0, (selected & 4) != 0);
    }

    public static ReinstallChoices Import(string path)
    {
        ReinstallProfile.CheckContext();
        ValidateLocation(path);
        using var source = SafeFileOps.OpenLocalRead(path);
        if (source.Length is <= 0 or > MaxBytes) throw new InvalidDataException();
        byte[] buffer = new byte[(int)source.Length];
        source.ReadExactly(buffer);
        if (source.ReadByte() != -1) throw new InvalidDataException();
        return Decode(buffer);
    }

    public static void Export(string path, ReinstallChoices choice)
    {
        ReinstallProfile.CheckContext();
        ValidateLocation(path);
        var data = Encode(choice);
        // Exclusive creation only: no overwriting an existing document, even
        // when another program creates the target after the Save dialog.
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        SafeFileOps.VerifyHandleSafe(file.SafeFileHandle, path);
        if (!string.Equals(SafeFileOps.FinalPathOf(file.SafeFileHandle), SafeFileOps.ExpectedFinalPath(path),
                StringComparison.OrdinalIgnoreCase)) throw new IOException();
        file.Write(data);
        file.Flush(flushToDisk: true);
        file.Position = 0;
        var check = new byte[data.Length];
        file.ReadExactly(check);
        if (file.ReadByte() != -1 || !check.AsSpan().SequenceEqual(data)) throw new IOException();
    }

    internal static bool IsLocalName(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || !path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
            || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.Contains('/')
            || path.AsSpan(2).Contains(':') || path.Any(char.IsControl) ||
            Path.GetFileName(path).Length <= Extension.Length) return false;
        foreach (var part in path[3..].Split('\\'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            string stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
                || stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]))) return false;
        }
        return string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal);
    }

    private static void ValidateLocation(string path)
    {
        if (!IsLocalName(path) || new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException();
        var directory = path[..3];
        foreach (string part in path[3..].Split('\\').SkipLast(1))
        {
            directory = Path.Combine(directory, part);
            FileAttributes attrs = File.GetAttributes(directory);
            if ((attrs & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes | FileAttributes.Directory))
                != FileAttributes.Directory) throw new IOException();
        }
    }
}
