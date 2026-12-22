using System.Security.Cryptography;
using Wc.Core.Clean;
using Wc.Core.Platform;

namespace Wc.Core.Status;

public sealed record StorageMatch(ScannedFile File, int Group = 0);
public sealed record StorageSearchResult(IReadOnlyList<StorageMatch> Matches, int TotalMatches,
    int Groups, int Skipped, bool Truncated)
{
    /// <summary>Actual size of group 1 if that group alone exceeds the entire preview budget.</summary>
    public int PartialGroupSize { get; init; }
}

public static class StorageSearch
{
    private const int ResultLimit = 1000;

    /// <summary>Read-only inventory of one local folder or volume.</summary>
    public static StorageSearchResult Find(string root, bool duplicates, long minimumBytes,
        CancellationToken cancellation, IReadOnlyCollection<string>? exclusions = null)
    {
        root = ValidateRoot(root);
        var driveRoot = Path.GetPathRoot(root)!;
        var excluded = new List<string>(exclusions ?? []);
        excluded.Add(Path.Combine(driveRoot, "$Recycle.Bin"));
        excluded.Add(Path.Combine(driveRoot, "System Volume Information"));
        var (files, truncated) = FileScanner.Scan(root, 0, excluded, cancelled: () => cancellation.IsCancellationRequested,
            skipAttributes: SafeFileOps.RemoteContentAttributes);
        cancellation.ThrowIfCancellationRequested();

        if (!duplicates)
        {
            var large = files.Where(file => file.Length >= minimumBytes).ToArray();
            var matches = large.OrderByDescending(file => file.Length)
                .Take(ResultLimit).Select(file => new StorageMatch(file)).ToArray();
            return new StorageSearchResult(matches, large.Length, 0, 0, truncated);
        }

        var skipped = 0;
        var groups = new List<List<ScannedFile>>();
        var buffer = new byte[128 * 1024];
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var size in files.Where(file => file.Length > 0).GroupBy(file => file.Length).Where(size => size.Count() > 1))
        {
            var hashes = new Dictionary<string, List<ScannedFile>>(StringComparer.Ordinal);
            foreach (var file in size)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    using var stream = SafeFileOps.OpenLocalRead(file.Path);
                    if (stream.Length != file.Length || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != file.LastWriteUtc)
                    {
                        skipped++;
                        continue;
                    }
                    int read;
                    while ((read = stream.Read(buffer)) != 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        sha256.AppendData(buffer, 0, read);
                    }
                    var hash = Convert.ToHexString(sha256.GetHashAndReset());
                    if (!hashes.TryGetValue(hash, out var matching))
                        hashes.Add(hash, matching = []);
                    matching.Add(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    sha256.GetHashAndReset();
                    skipped++;
                }
            }
            groups.AddRange(hashes.Values.Where(group => group.Count > 1));
        }
        cancellation.ThrowIfCancellationRequested();
        return BuildDuplicateResult(groups, skipped, truncated);
    }

    internal static StorageSearchResult BuildDuplicateResult(
        IReadOnlyList<List<ScannedFile>> groups, int skipped, bool truncated)
    {
        var preview = new List<StorageMatch>();
        var number = 0;
        var partialGroupSize = 0;
        foreach (var group in groups.OrderByDescending(group => group[0].Length))
        {
            var remaining = ResultLimit - preview.Count;
            if (remaining < 2) break;
            // Never leave a lone "duplicate" without its peers at the bottom of the list.
            // Only split a group when the first group alone exceeds the entire budget.
            if (group.Count > remaining)
            {
                if (preview.Count != 0) continue;
                partialGroupSize = group.Count;
            }
            number++;
            foreach (var file in group.Take(remaining)) preview.Add(new StorageMatch(file, number));
        }
        return new StorageSearchResult(preview, groups.Sum(group => group.Count), groups.Count, skipped, truncated)
        {
            PartialGroupSize = partialGroupSize,
        };
    }

    private static string ValidateRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root)) throw new IOException("Expected a local path.");
        root = Path.GetFullPath(root);
        var drive = Path.GetPathRoot(root);
        if (drive is not { Length: 3 } || drive[1] != ':' || new DriveInfo(drive).DriveType != DriveType.Fixed)
            throw new IOException("Expected a local fixed volume.");

        for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
        {
            if ((directory.Attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes)) != 0)
                throw new IOException("Cannot follow linked or offline folders.");
        }
        return root;
    }
}
