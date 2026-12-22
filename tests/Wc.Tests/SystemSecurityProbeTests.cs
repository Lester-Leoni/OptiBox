using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

public sealed class SystemSecurityProbeTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(2, null)]
    [InlineData(null, null)]
    public void ParseDwordFlag_HandlesKnownAndUnknownValues(int? raw, bool? expected)
    {
        Assert.Equal(expected, SystemSecurityProbe.ParseDwordFlag(raw));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(1, true)]
    [InlineData(4, false)]
    [InlineData(0, false)]
    [InlineData(99, null)]
    [InlineData(null, null)]
    public void ParseTamperProtection_HandlesDefenderValues(int? raw, bool? expected)
    {
        Assert.Equal(expected, SystemSecurityProbe.ParseTamperProtection(raw));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, null)]
    [InlineData(null, null)]
    public void ParseTrimEnabled_InvertsNtfsDisableDeleteNotify(int? raw, bool? expected)
    {
        Assert.Equal(expected, SystemSecurityProbe.ParseTrimEnabled(raw));
    }

    [Fact]
    public void Read_InspectsSystemFilesWithoutThrowing()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wc-secprobe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var empty = SystemSecurityProbe.Read(tempRoot);
            Assert.Equal(0, empty.HiberfilBytes);
            Assert.False(empty.WindowsOldPresent);

            File.WriteAllBytes(Path.Combine(tempRoot, "hiberfil.sys"), new byte[128]);
            Directory.CreateDirectory(Path.Combine(tempRoot, "Windows.old"));

            var populated = SystemSecurityProbe.Read(tempRoot);
            Assert.Equal(128, populated.HiberfilBytes);
            Assert.True(populated.WindowsOldPresent);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
