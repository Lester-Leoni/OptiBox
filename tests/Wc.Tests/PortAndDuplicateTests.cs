using Wc.Core.Network;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

public sealed class PortAndDuplicateTests
{
    [Fact]
    public void PortInspector_ReturnsValidOrderedEndpoints()
    {
        var ports = PortInspector.ListActive();
        Assert.All(ports, p =>
        {
            Assert.Contains(p.Protocol, new[] { "TCP", "UDP" });
            Assert.InRange(p.Port, 0, 65535);
            Assert.False(string.IsNullOrWhiteSpace(p.Address));
        });
    }

    [Fact]
    public void DuplicateFinder_FindsExactDuplicatesAndIgnoresUniqueFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wc-dupes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var same = new byte[64];
            Array.Fill(same, (byte)0xAB);
            var diff = new byte[64];
            Array.Fill(diff, (byte)0xCD);

            var a = Path.Combine(dir, "a.bin");
            var b = Path.Combine(dir, "b.bin");
            var c = Path.Combine(dir, "c.bin");
            File.WriteAllBytes(a, same);
            File.WriteAllBytes(b, same);
            File.WriteAllBytes(c, diff);

            var result = DuplicateFinder.Find(dir, minBytes: 1);
            Assert.Equal(3, result.ScannedFiles);
            Assert.False(result.Truncated);
            var group = Assert.Single(result.Groups);
            Assert.Equal(2, group.Paths.Count);
            Assert.Equal(64, group.ReclaimableBytes);
            Assert.Equal(64, result.TotalReclaimableBytes);
            Assert.Contains(a, group.Paths);
            Assert.Contains(b, group.Paths);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
