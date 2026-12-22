using System.Text.RegularExpressions;
using Wc.Core.Elevation;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Xunit;

namespace Wc.Tests;

public sealed class UsbDriveServiceTests
{
    [Theory]
    [InlineData("E", "E:")]
    [InlineData("e:", "E:")]
    [InlineData("E:\\", "E:")]
    public void TryNormalizeDriveLetter_NormalizesValidExternalLetters(string input, string expected)
    {
        var sysLetter = Path.GetPathRoot(Environment.SystemDirectory)?[..2] ?? "C:";
        if (expected.Equals(sysLetter, StringComparison.OrdinalIgnoreCase))
            return;

        Assert.True(UsbDriveService.TryNormalizeDriveLetter(input, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\\server\share")]
    [InlineData(@"E:\subfolder")]
    [InlineData("1:")]
    public void TryNormalizeDriveLetter_RejectsInvalidPaths(string input)
    {
        Assert.False(UsbDriveService.TryNormalizeDriveLetter(input, out _));
    }

    [Fact]
    public void TryNormalizeDriveLetter_AlwaysRejectsSystemDrive()
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
        Assert.False(UsbDriveService.TryNormalizeDriveLetter(sysRoot, out _));
        Assert.False(UsbDriveService.TryNormalizeDriveLetter(sysRoot.TrimEnd('\\'), out _));
        Assert.False(UsbDriveService.TryNormalizeDriveLetter(sysRoot[..1], out _));
    }

    [Fact]
    public void IsCandidateStorageDevice_AcceptsUsbFixedAndRemovable_RejectsInternalAndSystemDisk()
    {
        // External USB HDD/SSD (Windows reports DriveType.Fixed + BusTypeUsb) -> allowed
        Assert.True(UsbDriveService.IsCandidateStorageDevice(DriveType.Fixed, UsbDriveService.BusTypeUsb, false, 2, 0));

        // Flash drive (DriveType.Removable) -> allowed
        Assert.True(UsbDriveService.IsCandidateStorageDevice(DriveType.Removable, UsbDriveService.BusTypeUsb, true, 3, 0));

        // Internal NVMe/SATA SSD (Fixed, BusTypeNvme=17 or Sata=11, non-removable) -> rejected
        Assert.False(UsbDriveService.IsCandidateStorageDevice(DriveType.Fixed, 17, false, 1, 0));

        // Partition sharing physical disk 0 with Windows OS -> always rejected
        Assert.False(UsbDriveService.IsCandidateStorageDevice(DriveType.Fixed, UsbDriveService.BusTypeUsb, false, 0, 0));

        // Unknown physical disk or unknown system disk -> fail closed
        Assert.False(UsbDriveService.IsCandidateStorageDevice(DriveType.Removable, UsbDriveService.BusTypeUsb, true, -1, 0));
        Assert.False(UsbDriveService.IsCandidateStorageDevice(DriveType.Removable, UsbDriveService.BusTypeUsb, true, 2, -1));

        // Network/CDRom -> rejected
        Assert.False(UsbDriveService.IsCandidateStorageDevice(DriveType.Network, UsbDriveService.BusTypeUsb, false, 4, 0));
    }

    [Fact]
    public void ResolveEjectableAncestor_FindsRemovableUsbDeviceWithoutCrossingIntoHub()
    {
        // Topology: 100 (USBSTOR Disk, caps=0) -> 200 (USB Device, caps=REMOVABLE(4)) -> 300 (USB Root Hub, caps=0)
        var parents = new Dictionary<uint, uint> { [100] = 200, [200] = 300, [300] = 400 };
        var caps = new Dictionary<uint, uint> { [100] = 0u, [200] = 4u, [300] = 0u, [400] = 0u };

        var ejectNode = UsbDriveService.ResolveEjectableAncestor(
            100,
            node => parents.TryGetValue(node, out var p) ? p : null,
            node => caps.TryGetValue(node, out var c) ? c : 0u);

        Assert.Equal(200u, ejectNode);

        // Card reader where disk node 500 itself is removable, parent 600 is host controller (0)
        var direct = UsbDriveService.ResolveEjectableAncestor(
            500,
            node => node == 500 ? 600u : null,
            node => node == 500 ? 4u : 0u);
        Assert.Equal(500u, direct);
    }

    [Fact]
    public void ForceEjectDrive_RefusesSystemDriveWithoutTouchingDevice()
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
        var outcome = UsbDriveService.ForceEjectDrive(sysRoot);
        Assert.False(outcome.Ok);
        Assert.False(outcome.Dismounted);
        Assert.False(outcome.DeviceEjected);

        // Localization entries for USB Eject card must exist and contain no Cyrillic.
        var titleEn = EnStrings.Map["USB и внешние диски: извлечение"];
        Assert.False(string.IsNullOrWhiteSpace(titleEn));
        Assert.DoesNotMatch(@"\p{IsCyrillic}", titleEn);
        Assert.True(Enum.IsDefined(WcCapability.ForceEjectDrive));
    }

    private sealed class FakeVolumeHandle : UsbDriveService.IVolumeHandle
    {
        public bool IdentityValid { get; init; } = true;
        public bool FlushResult { get; init; } = true;
        public bool LockResult { get; init; } = true;
        public bool DismountResult { get; init; } = true;
        public bool FlushCalled { get; private set; }
        public bool DismountCalled { get; private set; }
        public bool Disposed { get; private set; }
        public bool VerifyIdentity(out string error)
        {
            error = IdentityValid ? "" : "volume device mismatch";
            return IdentityValid;
        }
        public bool Flush() { FlushCalled = true; return FlushResult; }
        public bool Lock(out int win32Error) { win32Error = LockResult ? 0 : 5; return LockResult; }
        public bool Dismount(out int win32Error) { DismountCalled = true; win32Error = DismountResult ? 0 : 5; return DismountResult; }
        public void AllowAndEjectMedia() { }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void VerifyExpectedIdentity_DetectsLetterSwapReconnectAndCompanionChanges()
    {
        var liveE = new RemovableDriveInfo("E:\\", "E:", "USB", "SanDisk Ultra", DriveType.Removable, 2, 1000, 500, "E:, F:", "USBSTOR\\DISK1", "SN123", @"\\?\Volume{1}\");
        var liveF = new RemovableDriveInfo("F:\\", "F:", "USB2", "SanDisk Ultra", DriveType.Removable, 2, 1000, 500, "E:, F:", "USBSTOR\\DISK1", "SN123", @"\\?\Volume{2}\");
        var expected = new UsbDeviceIdentity(2, "USBSTOR\\DISK1", "SN123", "SanDisk Ultra", ["E:", "F:"], [@"\\?\Volume{1}\", @"\\?\Volume{2}\"]);

        Assert.True(UsbDriveService.VerifyExpectedIdentity(liveE, [liveE, liveF], expected, out _));
        Assert.False(UsbDriveService.VerifyExpectedIdentity(liveE, [liveE, liveF], null, out _));
        Assert.False(UsbDriveService.VerifyExpectedIdentity(liveE, [liveE, liveF], expected with { PhysicalDiskNumber = 3 }, out _));
        Assert.False(UsbDriveService.VerifyExpectedIdentity(liveE, [liveE, liveF], expected with { DeviceInstanceId = "USBSTOR\\OTHER" }, out _));
        Assert.False(UsbDriveService.VerifyExpectedIdentity(liveE, [liveE, liveF], expected with { SerialNumber = "OTHER" }, out _));
        Assert.False(UsbDriveService.VerifyExpectedIdentity(liveE, [liveE, liveF], expected with { ExpectedVolumes = ["E:"] }, out _));
        Assert.False(UsbDriveService.VerifyExpectedIdentity(liveE, [liveE, liveF], expected with { ExpectedVolumeGuids = [] }, out _));
        Assert.False(UsbDriveService.VerifyExpectedIdentity(liveE, [liveE, liveF], expected with { DeviceInstanceId = "", SerialNumber = "", ExpectedVolumeGuids = [] }, out _));
    }

    [Fact]
    public void ForceEjectCore_SeparatesRefusalPartialDismountUnconfirmedDetachAndConfirmed_AndNotifiesShellOnlyAfterPnp()
    {
        // 1. Live handle identity mismatch -> refuses BEFORE flush/lock/dismount/PnP/shell.
        var badHandle = new FakeVolumeHandle { IdentityValid = false };
        var shellNotifiedOnBadId = false;
        var idMismatch = UsbDriveService.ForceEjectCore(
            ["E:"],
            _ => (badHandle, 0),
            () => (true, 0, ""),
            _ => shellNotifiedOnBadId = true,
            _ => []);
        Assert.False(idMismatch.Ok);
        Assert.False(idMismatch.PartialDismount);
        Assert.False(badHandle.FlushCalled);
        Assert.False(badHandle.DismountCalled);
        Assert.True(badHandle.Disposed);
        Assert.False(shellNotifiedOnBadId);

        // 2. Lock failure on one volume -> refuses all dismounts, PnP and shell notification.
        var h1 = new FakeVolumeHandle { LockResult = true };
        var h2 = new FakeVolumeHandle { LockResult = false };
        var handles = new Dictionary<string, FakeVolumeHandle> { ["E:"] = h1, ["F:"] = h2 };
        var pnpCalled = false;
        var shellNotifiedOnLockFail = false;

        var lockFail = UsbDriveService.ForceEjectCore(
            ["E:", "F:"],
            vol => (handles[vol], 0),
            () => { pnpCalled = true; return (true, 0, ""); },
            _ => shellNotifiedOnLockFail = true,
            _ => [new DriveLockProcess(42, DateTime.UtcNow, "notepad", "F:\\doc.txt", true)]);

        Assert.False(lockFail.Ok);
        Assert.False(lockFail.Dismounted);
        Assert.False(lockFail.PartialDismount);
        Assert.False(lockFail.DeviceEjected);
        Assert.False(h1.DismountCalled);
        Assert.False(h2.DismountCalled);
        Assert.True(h1.Disposed);
        Assert.True(h2.Disposed);
        Assert.False(pnpCalled);
        Assert.False(shellNotifiedOnLockFail);
        Assert.Single(lockFail.BlockingProcesses);

        // 3. Partial dismount (E: dismounts, F: fails) -> PartialDismount=true, Dismounted=false, shell NOT notified.
        var p1 = new FakeVolumeHandle { DismountResult = true };
        var p2 = new FakeVolumeHandle { DismountResult = false };
        var shellNotifiedOnPartial = false;
        var partialOutcome = UsbDriveService.ForceEjectCore(
            ["E:", "F:"],
            vol => (vol == "E:" ? p1 : p2, 0),
            () => (true, 0, ""),
            _ => shellNotifiedOnPartial = true,
            _ => []);
        Assert.False(partialOutcome.Ok);
        Assert.True(partialOutcome.PartialDismount);
        Assert.False(partialOutcome.Dismounted);
        Assert.False(partialOutcome.DeviceEjected);
        Assert.False(shellNotifiedOnPartial);
        Assert.Contains("частично (E:)", partialOutcome.Detail);
        Assert.DoesNotContain("можно безопасно извлечь", partialOutcome.Detail, StringComparison.OrdinalIgnoreCase);

        // 4. All volumes lock & dismount, PnP vetoes detach -> Ok=false, Dismounted=true, PartialDismount=false, shell NOT notified!
        var l1 = new FakeVolumeHandle();
        var l2 = new FakeVolumeHandle();
        var shellNotifiedOnVeto = false;
        var vetoOutcome = UsbDriveService.ForceEjectCore(
            ["E:", "F:"],
            vol => (vol == "E:" ? l1 : l2, 0),
            () => (false, 6, "System"),
            _ => shellNotifiedOnVeto = true,
            _ => []);

        Assert.False(vetoOutcome.Ok);
        Assert.True(vetoOutcome.Flushed);
        Assert.True(vetoOutcome.Dismounted);
        Assert.False(vetoOutcome.PartialDismount);
        Assert.False(vetoOutcome.DeviceEjected);
        Assert.False(shellNotifiedOnVeto);
        Assert.Contains("PnP подтвердил отсоединение: нет", vetoOutcome.Detail);
        Assert.DoesNotContain("можно безопасно извлечь", vetoOutcome.Detail, StringComparison.OrdinalIgnoreCase);

        // 5. Only when PnP confirms detach is Ok == true and shell notified.
        var s1 = new FakeVolumeHandle();
        var shellNotifiedOnSuccess = false;
        var okOutcome = UsbDriveService.ForceEjectCore(
            ["E:"],
            _ => (s1, 0),
            () => (true, 0, ""),
            _ => shellNotifiedOnSuccess = true,
            _ => []);
        Assert.True(okOutcome.Ok);
        Assert.True(okOutcome.Flushed);
        Assert.True(okOutcome.Dismounted);
        Assert.False(okOutcome.PartialDismount);
        Assert.True(okOutcome.DeviceEjected);
        Assert.True(shellNotifiedOnSuccess);
        Assert.Contains("PnP подтвердил отсоединение: да", okOutcome.Detail);

        // Verify all ForceEjectCore outcomes localize cleanly to English without missing keys or Cyrillic.
        var prevLang = Loc.Language;
        try
        {
            Loc.SetLanguage(UiLanguage.English);
            foreach (var msg in new[]
            {
                UsbDriveService.ForceEjectCore(["E:"], _ => (new FakeVolumeHandle { IdentityValid = false }, 0), () => (true, 0, ""), _ => { }, _ => []).Detail,
                UsbDriveService.ForceEjectCore(["E:", "F:"], vol => (new FakeVolumeHandle { LockResult = vol == "E:" }, 0), () => (true, 0, ""), _ => { }, _ => []).Detail,
                UsbDriveService.ForceEjectCore(["E:", "F:"], vol => (new FakeVolumeHandle { DismountResult = vol == "E:" }, 0), () => (true, 0, ""), _ => { }, _ => []).Detail,
                UsbDriveService.ForceEjectCore(["E:"], _ => (new FakeVolumeHandle(), 0), () => (false, 6, "System"), _ => { }, _ => []).Detail,
                UsbDriveService.ForceEjectCore(["E:"], _ => (new FakeVolumeHandle(), 0), () => (true, 0, ""), _ => { }, _ => []).Detail,
            })
            {
                Assert.DoesNotMatch(@"\p{IsCyrillic}", msg);
            }
        }
        finally
        {
            Loc.SetLanguage(prevLang);
        }
    }
}
