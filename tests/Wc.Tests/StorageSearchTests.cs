using System.Runtime.InteropServices;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

public sealed class StorageSearchTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("wc-storage-").FullName;

    [Fact]
    public void LargeFiles_AreSortedAndRespectExclusions()
    {
        var larger = Write("larger.bin", new byte[32]);
        var smaller = Write("smaller.bin", new byte[16]);
        var excluded = Path.Combine(_folder, "excluded");
        Directory.CreateDirectory(excluded);
        Write(@"excluded\hidden.bin", new byte[64]);
        Write("tiny.bin", [1]);

        var result = StorageSearch.Find(_folder, duplicates: false, minimumBytes: 16,
            CancellationToken.None, [excluded]);

        Assert.Equal(2, result.TotalMatches);
        Assert.Equal(new[] { larger, smaller }, result.Matches.Select(m => m.File.Path));
        Assert.True(File.Exists(larger));
        Assert.True(File.Exists(smaller));
    }

    [Fact]
    public void Duplicates_CompareContentAndSkipHardLinks()
    {
        var original = Write("original.bin", [1, 2, 3, 4]);
        var copy = Write("renamed.bin", [1, 2, 3, 4]);
        Write("same-length.bin", [4, 3, 2, 1]);
        var linked = Write("linked.bin", [9, 8, 7, 6]);
        Assert.True(CreateHardLinkW(Path.Combine(_folder, "another-path.bin"), linked, IntPtr.Zero));

        var result = StorageSearch.Find(_folder, duplicates: true, minimumBytes: 0, CancellationToken.None);

        Assert.Equal(1, result.Groups);
        Assert.Equal(2, result.TotalMatches);
        Assert.Equal(2, result.Skipped);
        Assert.Equal(new[] { original, copy }.Order(), result.Matches.Select(m => m.File.Path).Order());
    }

    [Fact]
    public void Search_RejectsNetworkPathsAndHonorsCancellation()
    {
        Assert.Throws<IOException>(() =>
            StorageSearch.Find(@"\\server\share\folder", false, 0, CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() =>
            StorageSearch.Find(_folder, true, 0, new CancellationToken(canceled: true)));
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFile, string existingFile, IntPtr reserved);
}
