using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wc.Core.Platform;

public sealed record RemovableDriveInfo(
    string DriveRoot,
    string Letter,
    string Label,
    string ModelName,
    DriveType DriveType,
    int PhysicalDiskNumber,
    long TotalBytes,
    long FreeBytes,
    string CompanionVolumes,
    string DeviceInstanceId = "",
    string SerialNumber = "",
    string VolumeGuid = "");

public sealed record UsbDeviceIdentity(
    int PhysicalDiskNumber,
    string DeviceInstanceId,
    string SerialNumber,
    string ModelName,
    string[] ExpectedVolumes,
    string[] ExpectedVolumeGuids);

public sealed record DriveLockProcess(
    int Pid,
    DateTime StartTimeUtc,
    string ProcessName,
    string Detail,
    bool CanTerminate);

public sealed record DriveEjectOutcome(
    bool Ok,
    bool Flushed,
    bool Dismounted,
    bool DeviceEjected,
    string Detail,
    IReadOnlyList<DriveLockProcess> BlockingProcesses,
    bool PartialDismount = false);

/// <summary>
/// Discovers external USB and removable drives (including USB-attached HDD/SSD reported as DriveType.Fixed),
/// inspects processes holding open file or directory handles via kernel handle enumeration + Restart Manager,
/// and performs safe PnP eject or elevated flush + dismount + device eject.
/// </summary>
public static class UsbDriveService
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlStorageGetDeviceNumber = 0x002D1080;
    private const uint IoctlStorageMediaRemoval = 0x002D4804;
    private const uint IoctlStorageEjectMedia = 0x002D4808;
    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlDismountVolume = 0x00090020;

    internal const uint BusTypeUsb = 7;
    private const uint CmDecapRemovable = 0x00000004;
    private const uint CmDrpCapabilities = 0x00000010;
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;

    private const int SystemExtendedHandleInformation = 64;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const uint ProcessDupHandle = 0x0040;
    private const uint ProcessQueryLimitedInfo = 0x1000;
    private const uint DuplicateSameAccess = 0x0002;
    private const uint FileTypeDisk = 0x0001;
    private const uint VolumeNameNt = 0x0002;

    private const uint ShcneMediaRemoved = 0x00000040;
    private const uint ShcneDriveRemoved = 0x00000080;
    private const uint ShcnfPathW = 0x0005;

    private static readonly Guid GuidDevInterfaceDisk =
        new(0x53F56307, 0xB6BF, 0x11D0, 0x94, 0xF2, 0x00, 0xA0, 0xC9, 0x1E, 0xFB, 0x8B);

    internal static bool IsCandidateStorageDevice(
        DriveType driveType,
        uint busType,
        bool removableMedia,
        int physicalDiskNumber,
        int systemDiskNumber)
    {
        if (driveType is not (DriveType.Removable or DriveType.Fixed))
            return false;
        // Unknown disk or unknown OS physical disk must fail closed rather than slipping past the guard.
        if (physicalDiskNumber < 0 || systemDiskNumber < 0 || physicalDiskNumber == systemDiskNumber)
            return false;
        return driveType == DriveType.Removable || busType == BusTypeUsb || removableMedia;
    }

    internal static bool VerifyExpectedIdentity(
        RemovableDriveInfo target,
        IReadOnlyList<RemovableDriveInfo> liveDiskVolumes,
        UsbDeviceIdentity? expected,
        out string mismatchReason)
    {
        mismatchReason = "";
        if (expected is null || expected.PhysicalDiskNumber < 0 || target.PhysicalDiskNumber < 0)
        {
            mismatchReason = Loc.Tr("Отсутствует подтверждённая идентичность физического устройства.");
            return false;
        }
        if (target.PhysicalDiskNumber != expected.PhysicalDiskNumber)
        {
            mismatchReason = Loc.Tr("Буква диска теперь указывает на другой физический накопитель.");
            return false;
        }
        var hasAnchor = !string.IsNullOrWhiteSpace(expected.DeviceInstanceId)
            || !string.IsNullOrWhiteSpace(expected.SerialNumber)
            || expected.ExpectedVolumeGuids.Length > 0;
        if (!hasAnchor)
        {
            mismatchReason = Loc.Tr("Не удалось зафиксировать аппаратный идентификатор накопителя.");
            return false;
        }
        if (!string.IsNullOrWhiteSpace(expected.DeviceInstanceId) &&
            !string.Equals(target.DeviceInstanceId, expected.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = Loc.Tr("Идентификатор PnP-устройства изменился (возможно переподключение).");
            return false;
        }
        if (!string.IsNullOrWhiteSpace(expected.SerialNumber) &&
            !string.Equals(target.SerialNumber, expected.SerialNumber, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = Loc.Tr("Серийный номер носителя не совпадает с подтверждённым.");
            return false;
        }
        if (!string.IsNullOrWhiteSpace(expected.ModelName) &&
            !string.Equals(target.ModelName, expected.ModelName, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = Loc.Tr("Модель накопителя не совпадает с подтверждённой.");
            return false;
        }

        var liveLetters = liveDiskVolumes
            .Select(v => v.Letter)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var expectedLetters = expected.ExpectedVolumes
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (expectedLetters.Length == 0 || !liveLetters.SequenceEqual(expectedLetters, StringComparer.OrdinalIgnoreCase))
        {
            mismatchReason = Loc.Tr("Состав томов на физическом диске изменился с момента подтверждения.");
            return false;
        }

        if (expected.ExpectedVolumeGuids.Length == 0 || expected.ExpectedVolumeGuids.Length != expectedLetters.Length)
        {
            mismatchReason = Loc.Tr("Состав томов накопителя неизвестен — обновите список дисков.");
            return false;
        }

        var liveGuids = liveDiskVolumes
            .Select(v => v.VolumeGuid)
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var expGuids = expected.ExpectedVolumeGuids
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (liveGuids.Length != expectedLetters.Length || !liveGuids.SequenceEqual(expGuids, StringComparer.OrdinalIgnoreCase))
        {
            mismatchReason = Loc.Tr("Идентификаторы томов (GUID) изменились с момента подтверждения.");
            return false;
        }
        return true;
    }

    public static bool TryNormalizeDriveLetter(string? input, out string letter)
    {
        letter = "";
        if (string.IsNullOrWhiteSpace(input)) return false;
        var s = input.Trim();
        if (s.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (s.Length is < 1 or > 3) return false;
        var ch = char.ToUpperInvariant(s[0]);
        if (ch is < 'A' or > 'Z') return false;
        if (s.Length >= 2 && s[1] != ':') return false;
        if (s.Length == 3 && s[2] != '\\') return false;

        if (IsProtectedSystemLetter(ch))
            return false;

        letter = $"{ch}:";
        return true;
    }

    internal static uint ResolveEjectableAncestor(
        uint diskDevInst,
        Func<uint, uint?> getParent,
        Func<uint, uint> getCaps)
    {
        uint? removable = null;
        var cur = diskDevInst;
        for (var depth = 0; depth < 6; depth++)
        {
            if ((getCaps(cur) & CmDecapRemovable) != 0)
                removable = cur;
            else if (removable.HasValue)
                break;

            var next = getParent(cur);
            if (!next.HasValue || next.Value == 0 || next.Value == cur) break;
            cur = next.Value;
        }
        return removable ?? diskDevInst;
    }

    public static IReadOnlyList<RemovableDriveInfo> ListRemovableDrives()
    {
        var result = new List<RemovableDriveInfo>();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return result; }

        var sysDisk = GetSystemPhysicalDiskNumber();
        var rawCandidates = new List<(DriveInfo Drive, uint BusType, bool Removable, string Model, string Serial, int DiskNum, string Label, long Total, long Free, string VolGuid)>();
        var deviceIdsByDisk = new Dictionary<int, string>();

        foreach (var drive in drives.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!TryNormalizeDriveLetter(drive.Name, out var letter))
                    continue;
                if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed))
                    continue;

                var (busType, removableMedia, model, serial) = QueryStorageDescriptor(letter);
                var diskNum = QueryPhysicalDiskNumber(letter);
                if (!IsCandidateStorageDevice(drive.DriveType, busType, removableMedia, diskNum, sysDisk))
                    continue;

                if (!deviceIdsByDisk.ContainsKey(diskNum))
                    deviceIdsByDisk[diskNum] = QueryDeviceInstanceId(diskNum);

                var label = "";
                long total = 0, free = 0;
                if (drive.IsReady)
                {
                    try { label = drive.VolumeLabel; } catch { }
                    try { total = drive.TotalSize; free = drive.TotalFreeSpace; } catch { }
                }

                var volGuid = QueryVolumeGuidPath(letter);
                rawCandidates.Add((drive, busType, removableMedia, model, serial, diskNum, label, total, free, volGuid));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep enumerating remaining volumes even if one USB drive is mid-unplug.
            }
        }

        foreach (var item in rawCandidates)
        {
            var letter = item.Drive.Name.TrimEnd('\\');
            var companions = item.DiskNum >= 0
                ? string.Join(", ", rawCandidates
                    .Where(x => x.DiskNum == item.DiskNum)
                    .Select(x => x.Drive.Name.TrimEnd('\\')))
                : letter;
            deviceIdsByDisk.TryGetValue(item.DiskNum, out var instanceId);

            result.Add(new RemovableDriveInfo(
                item.Drive.Name,
                letter,
                item.Label,
                item.Model,
                item.Drive.DriveType,
                item.DiskNum,
                item.Total,
                item.Free,
                companions,
                instanceId ?? "",
                item.Serial,
                item.VolGuid));
        }

        return result;
    }

    public static IReadOnlyList<DriveLockProcess> InspectDriveLocks(string driveInput)
    {
        if (!TryNormalizeDriveLetter(driveInput, out var letter))
            return [];

        var byPid = new Dictionary<int, DriveLockProcess>();
        var dosTarget = QueryVolumeDevicePath(letter);
        if (!string.IsNullOrEmpty(dosTarget))
            ScanKernelDiskHandles(dosTarget, letter, byPid);

        // Complement with Restart Manager on the drive root if few top files exist, ignoring errors.
        try
        {
            var root = letter + "\\";
            if (Directory.Exists(root))
            {
                var topFiles = Directory.EnumerateFiles(root).Take(32).ToArray();
                if (topFiles.Length > 0)
                {
                    // Check individual top-level files via FileLockInspector when accessible.
                    foreach (var f in topFiles)
                    {
                        var rep = FileLockInspector.Inspect(f);
                        foreach (var p in rep.Processes)
                        {
                            if (!byPid.ContainsKey(p.Pid))
                            {
                                var detail = p.ServiceName.Length > 0 ? $"{p.AppName} ({p.ServiceName})" : f;
                                byPid[p.Pid] = new DriveLockProcess(p.Pid, p.StartTimeUtc, p.ProcessName, detail, p.CanTerminate);
                            }
                        }
                    }
                }
            }
        }
        catch { /* inaccessible or mid-dismount drive */ }

        return byPid.Values
            .OrderByDescending(p => p.CanTerminate)
            .ThenBy(p => p.ProcessName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static DriveEjectOutcome SafeEjectDrive(string driveInput, UsbDeviceIdentity? expected = null)
    {
        if (!TryNormalizeDriveLetter(driveInput, out var letter))
            return new(false, false, false, false, Loc.Tr("Укажите съёмный или внешний USB-диск (системный диск защищён)."), []);

        var sysDisk = GetSystemPhysicalDiskNumber();
        if (sysDisk < 0)
            return new(false, false, false, false, Loc.Tr("Операция отклонена: не удалось подтвердить физический диск системы."), []);

        var drives = ListRemovableDrives();
        var target = drives.FirstOrDefault(d => d.Letter.Equals(letter, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return new(false, false, false, false, Loc.Tr($"Диск {letter} не найден среди съёмных или внешних USB-накопителей."), []);

        var diskVolumes = drives
            .Where(d => d.PhysicalDiskNumber == target.PhysicalDiskNumber)
            .OrderBy(d => d.Letter, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (expected is not null && !VerifyExpectedIdentity(target, diskVolumes, expected, out var mismatch))
            return new(false, false, false, false, Loc.Tr($"Отказ: {mismatch}"), []);
        if (!VerifyCompleteDiskVolumeLayout(target.PhysicalDiskNumber, diskVolumes, out var layoutError))
            return new(false, false, false, false, Loc.Tr($"Отказ: {layoutError}"), []);

        var diskLetters = diskVolumes.Select(v => v.Letter).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var flushed = diskLetters.Length > 0 && diskLetters.All(TryBestEffortFlush);
        if (TryRequestDeviceEject(target.PhysicalDiskNumber, out var vetoType, out var vetoName))
        {
            NotifyShellRemoved(target.CompanionVolumes);
            return new(true, flushed, true, true,
                Loc.Tr($"Накопитель {target.CompanionVolumes} ({DisplayModel(target)}) безопасно отключён. Теперь его можно извлечь."),
                []);
        }

        var locks = InspectMultipleDriveLocks(diskLetters);
        var reason = FormatVetoMessage(vetoType, vetoName);
        var hint = locks.Count > 0
            ? Loc.Tr($"Обнаружены удерживающие процессы ({locks.Count}). Закройте мешающую задачу и повторите, либо нажмите «Принудительно отключить (UAC)».")
            : Loc.Tr("Определить удерживающий процесс не удалось. Повторите попытку или используйте «Принудительно отключить (UAC)».");
        return new(false, flushed, false, false, $"{reason} {hint}".Trim(), locks);
    }

    internal interface IVolumeHandle : IDisposable
    {
        bool VerifyIdentity(out string error);
        bool Flush();
        bool Lock(out int win32Error);
        bool Dismount(out int win32Error);
        void AllowAndEjectMedia();
    }

    private sealed class Win32VolumeHandle : IVolumeHandle
    {
        private readonly SafeFileHandle _handle;
        private readonly RemovableDriveInfo _expectedVolume;
        private readonly int _sysDisk;

        public Win32VolumeHandle(SafeFileHandle handle, RemovableDriveInfo expectedVolume, int sysDisk)
        {
            _handle = handle;
            _expectedVolume = expectedVolume;
            _sysDisk = sysDisk;
        }

        public bool VerifyIdentity(out string error)
        {
            var diskNum = QueryPhysicalDiskNumber(_handle);
            if (diskNum < 0 || diskNum == _sysDisk || diskNum != _expectedVolume.PhysicalDiskNumber)
            {
                error = Loc.Tr($"том {_expectedVolume.Letter} больше не относится к ожидаемому физическому диску");
                return false;
            }
            var (busType, removableMedia, model, serial) = QueryStorageDescriptor(_handle);
            if (!IsCandidateStorageDevice(_expectedVolume.DriveType, busType, removableMedia, diskNum, _sysDisk))
            {
                error = Loc.Tr($"том {_expectedVolume.Letter} больше не опознаётся как съёмный или USB-носитель");
                return false;
            }
            if (!string.IsNullOrWhiteSpace(_expectedVolume.SerialNumber) &&
                !string.Equals(serial, _expectedVolume.SerialNumber, StringComparison.OrdinalIgnoreCase))
            {
                error = Loc.Tr($"серийный номер устройства для {_expectedVolume.Letter} изменился");
                return false;
            }
            if (!string.IsNullOrWhiteSpace(_expectedVolume.ModelName) &&
                !string.Equals(model, _expectedVolume.ModelName, StringComparison.OrdinalIgnoreCase))
            {
                error = Loc.Tr($"модель устройства для {_expectedVolume.Letter} изменилась");
                return false;
            }
            var liveGuid = QueryVolumeGuidPath(_expectedVolume.Letter);
            if (string.IsNullOrWhiteSpace(_expectedVolume.VolumeGuid) ||
                !string.Equals(liveGuid, _expectedVolume.VolumeGuid, StringComparison.OrdinalIgnoreCase))
            {
                error = Loc.Tr($"GUID тома {_expectedVolume.Letter} изменился или недоступен");
                return false;
            }
            error = "";
            return true;
        }

        public bool Flush() => FlushFileBuffers(_handle);
        public bool Lock(out int win32Error)
        {
            var ok = DeviceIoControl(_handle, FsctlLockVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }
        public bool Dismount(out int win32Error)
        {
            var ok = DeviceIoControl(_handle, FsctlDismountVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }
        public void AllowAndEjectMedia()
        {
            byte[] allowRemoval = [0];
            _ = DeviceIoControl(_handle, IoctlStorageMediaRemoval, allowRemoval, allowRemoval.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
            _ = DeviceIoControl(_handle, IoctlStorageEjectMedia, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        public void Dispose() => _handle.Dispose();
    }

    public static DriveEjectOutcome ForceEjectDrive(string driveInput, UsbDeviceIdentity? expected = null)
    {
        if (!TryNormalizeDriveLetter(driveInput, out var letter))
            return new(false, false, false, false, Loc.Tr("Операция отклонена: выбран недопустимый или системный том."), []);

        var sysDisk = GetSystemPhysicalDiskNumber();
        if (sysDisk < 0)
            return new(false, false, false, false, Loc.Tr("Операция отклонена: не удалось подтвердить физический диск системы."), []);

        var allDrives = ListRemovableDrives();
        var target = allDrives.FirstOrDefault(d => d.Letter.Equals(letter, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return new(false, false, false, false, Loc.Tr($"Отказ: {letter} не найден среди подключённых съёмных или USB-устройств."), []);

        if (target.PhysicalDiskNumber < 0 || target.PhysicalDiskNumber == sysDisk)
            return new(false, false, false, false, Loc.Tr("Операция отклонена: неизвестный или системный физический диск."), []);

        var diskVolumes = allDrives
            .Where(d => d.PhysicalDiskNumber == target.PhysicalDiskNumber)
            .OrderBy(d => d.Letter, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!VerifyExpectedIdentity(target, diskVolumes, expected, out var mismatch))
            return new(false, false, false, false, Loc.Tr($"Отказ: {mismatch}"), []);

        if (!VerifyCompleteDiskVolumeLayout(target.PhysicalDiskNumber, diskVolumes, out var layoutError))
            return new(false, false, false, false, Loc.Tr($"Отказ: {layoutError}"), []);

        var volumesByLetter = diskVolumes.ToDictionary(v => v.Letter, StringComparer.OrdinalIgnoreCase);
        var lettersToDismount = diskVolumes.Select(d => d.Letter).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return ForceEjectCore(
            lettersToDismount,
            vol =>
            {
                if (!volumesByLetter.TryGetValue(vol, out var info) || string.IsNullOrWhiteSpace(info.VolumeGuid))
                    return (null, 87);
                var volumeDevicePath = info.VolumeGuid.TrimEnd('\\');
                var h = CreateFileW(volumeDevicePath, GenericRead | GenericWrite, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (h.IsInvalid)
                {
                    var err = Marshal.GetLastWin32Error();
                    h.Dispose();
                    return (null, err);
                }
                return (new Win32VolumeHandle(h, info, sysDisk), 0);
            },
            () =>
            {
                if (!string.IsNullOrWhiteSpace(expected?.DeviceInstanceId))
                {
                    var liveDevId = QueryDeviceInstanceId(target.PhysicalDiskNumber);
                    if (!string.Equals(liveDevId, expected.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))
                        return (false, -1, Loc.Tr("PnP-идентификатор устройства изменился перед отключением"));
                }
                int lastVetoType = 0;
                string lastVetoName = "";
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    if (TryRequestDeviceEject(target.PhysicalDiskNumber, out lastVetoType, out lastVetoName))
                        return (true, lastVetoType, lastVetoName);
                    if (attempt < 2) Thread.Sleep(250);
                }
                return (false, lastVetoType, lastVetoName);
            },
            vols =>
            {
                foreach (var vol in vols) NotifyShellRemoved(vol);
            },
            InspectMultipleDriveLocks);
    }

    internal static DriveEjectOutcome ForceEjectCore(
        IReadOnlyList<string> letters,
        Func<string, (IVolumeHandle? Handle, int Win32Error)> openVolume,
        Func<(bool Ejected, int VetoType, string VetoName)> requestDeviceEject,
        Action<IReadOnlyList<string>> notifyShell,
        Func<IReadOnlyList<string>, IReadOnlyList<DriveLockProcess>> inspectLocks)
    {
        if (letters.Count == 0)
            return new(false, false, false, false, Loc.Tr("Операция отклонена: не выбраны тома накопителя."), []);

        var opened = new List<(string Vol, IVolumeHandle Handle)>(letters.Count);
        var flushed = false;
        var dismounted = false;

        try
        {
            // Phase 1: open, verify live device/volume identity on each opened handle, flush, and acquire FSCTL_LOCK_VOLUME on ALL volumes before dismounting any.
            for (var i = 0; i < letters.Count; i++)
            {
                var vol = letters[i];
                var (handle, openErr) = openVolume(vol);
                if (handle is null)
                {
                    return new(false, false, false, false,
                        FormatEjectStatus(letters, flushed: false, dismountedState: Loc.Tr("отказ (нет)"), ejected: false,
                            Loc.Tr($"не удалось открыть том {vol} (Win32 {openErr})")),
                        inspectLocks(letters));
                }
                opened.Add((vol, handle));

                if (!handle.VerifyIdentity(out var idError))
                {
                    return new(false, false, false, false,
                        FormatEjectStatus(letters, flushed: false, dismountedState: Loc.Tr("отказ (нет)"), ejected: false, idError),
                        []);
                }

                if (!handle.Flush())
                {
                    return new(false, false, false, false,
                        FormatEjectStatus(letters, flushed: false, dismountedState: Loc.Tr("отказ (нет)"), ejected: false,
                            Loc.Tr($"сбой сброса буферов на {vol}")),
                        inspectLocks(letters));
                }

                if (!handle.Lock(out var lockErr))
                {
                    // Per Microsoft FSCTL_DISMOUNT_VOLUME guidance, do NOT dismount an unlocked volume.
                    var flushedAllBeforeFailure = i == letters.Count - 1;
                    return new(false, flushedAllBeforeFailure, false, false,
                        FormatEjectStatus(letters, flushed: flushedAllBeforeFailure, dismountedState: Loc.Tr("отказ (нет)"), ejected: false,
                            Loc.Tr($"том {vol} занят и не заблокирован (Win32 {lockErr})")),
                        inspectLocks(letters));
                }
            }
            flushed = true;

            // Phase 2: all volumes are verified, flushed, and locked; dismount every volume.
            var dismountedVols = new List<string>(opened.Count);
            foreach (var (vol, handle) in opened)
            {
                if (!handle.Dismount(out var dismountErr))
                {
                    var isPartial = dismountedVols.Count > 0;
                    var dismountedState = isPartial
                        ? Loc.Tr($"частично ({string.Join(", ", dismountedVols)})")
                        : Loc.Tr("отказ (нет)");
                    var failNote = isPartial
                        ? Loc.Tr($"частичное размонтирование: {vol} не размонтирован (Win32 {dismountErr}). Не вынимайте носитель и повторите попытку.")
                        : Loc.Tr($"ошибка размонтирования {vol} (Win32 {dismountErr})");
                    return new(false, flushed, false, false,
                        FormatEjectStatus(letters, flushed, dismountedState, ejected: false, failNote),
                        inspectLocks(letters),
                        PartialDismount: isPartial);
                }
                dismountedVols.Add(vol);
            }
            dismounted = true;
            // Issue media eject only after EVERY volume on the device has dismounted cleanly.
            foreach (var (_, handle) in opened)
                handle.AllowAndEjectMedia();
        }
        finally
        {
            // Close all volume handles (and release locks) before PnP device eject.
            foreach (var (_, handle) in opened)
                handle.Dispose();
        }

        var (ejected, vetoType, vetoName) = requestDeviceEject();
        if (ejected)
        {
            // Notify Explorer ONLY after Windows PnP confirms device detachment.
            notifyShell(letters);
            return new(true, flushed, dismounted, true,
                FormatEjectStatus(letters, flushed, Loc.Tr("да"), ejected: true, Loc.Tr("Накопитель можно безопасно извлечь.")),
                []);
        }

        var vetoDetail = vetoType == -1 && !string.IsNullOrWhiteSpace(vetoName)
            ? vetoName
            : FormatVetoMessage(vetoType, vetoName);
        return new(false, flushed, dismounted, false,
            FormatEjectStatus(letters, flushed, Loc.Tr("да"), ejected: false,
                Loc.Tr($"{vetoDetail} Не вынимайте носитель без подтверждения; устраните блокировку и повторите.")),
            inspectLocks(letters));
    }

    private static string FormatEjectStatus(
        IReadOnlyList<string> letters,
        bool flushed,
        string dismountedState,
        bool ejected,
        string note)
    {
        var list = string.Join(", ", letters);
        var yes = Loc.Tr("да");
        var no = Loc.Tr("нет");
        return Loc.Tr($"Диск {list} · буферы сброшены: {(flushed ? yes : no)}; тома размонтированы: {dismountedState}; PnP подтвердил отсоединение: {(ejected ? yes : no)}. {note}").Trim();
    }

    private static IReadOnlyList<DriveLockProcess> InspectMultipleDriveLocks(IReadOnlyList<string> letters)
    {
        var seen = new Dictionary<int, DriveLockProcess>();
        foreach (var letter in letters)
        {
            foreach (var proc in InspectDriveLocks(letter))
                seen.TryAdd(proc.Pid, proc);
        }
        return seen.Values
            .OrderByDescending(p => p.CanTerminate)
            .ThenBy(p => p.ProcessName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static (bool Ok, string Detail) TerminateLockingProcess(DriveLockProcess target) =>
        FileLockInspector.TerminateProcess(new FileLockProcess(
            target.Pid, target.StartTimeUtc, target.ProcessName, target.Detail, "", RmAppType.Unknown, target.CanTerminate));

    private static bool IsProtectedSystemLetter(char letterUpper)
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (!string.IsNullOrEmpty(sysRoot) && char.ToUpperInvariant(sysRoot[0]) == letterUpper)
            return true;
        var winRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        return !string.IsNullOrEmpty(winRoot) && char.ToUpperInvariant(winRoot[0]) == letterUpper;
    }

    private static int GetSystemPhysicalDiskNumber()
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrEmpty(sysRoot)) return -1;
        return QueryPhysicalDiskNumber(sysRoot.TrimEnd('\\'));
    }

    private static string DisplayModel(RemovableDriveInfo d) =>
        !string.IsNullOrWhiteSpace(d.ModelName) ? d.ModelName
        : !string.IsNullOrWhiteSpace(d.Label) ? d.Label
        : d.Letter;

    private static bool TryBestEffortFlush(string letter)
    {
        using var hVol = CreateFileW(@"\\.\" + letter, GenericRead | GenericWrite, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (hVol.IsInvalid) return false;
        return FlushFileBuffers(hVol);
    }

    private static void NotifyShellRemoved(string companionCsv)
    {
        foreach (var token in companionCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var root = token.EndsWith('\\') ? token : token + "\\";
            SHChangeNotify(ShcneMediaRemoved, ShcnfPathW, root, IntPtr.Zero);
            SHChangeNotify(ShcneDriveRemoved, ShcnfPathW, root, IntPtr.Zero);
        }
    }

    private static (uint BusType, bool RemovableMedia, string Model, string SerialNumber) QueryStorageDescriptor(string letter)
    {
        using var hDev = CreateFileW(@"\\.\" + letter, 0, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (hDev.IsInvalid) return (0, false, "", "");
        return QueryStorageDescriptor(hDev);
    }

    private static (uint BusType, bool RemovableMedia, string Model, string SerialNumber) QueryStorageDescriptor(SafeFileHandle hDev)
    {
        var query = new byte[12]; // STORAGE_PROPERTY_QUERY: PropertyId=0, QueryType=0
        var outBuf = new byte[1024];
        var queryPtr = Marshal.AllocHGlobal(query.Length);
        var outPtr = Marshal.AllocHGlobal(outBuf.Length);
        try
        {
            Marshal.Copy(query, 0, queryPtr, query.Length);
            if (!DeviceIoControl(hDev, IoctlStorageQueryProperty, queryPtr, (uint)query.Length, outPtr, (uint)outBuf.Length, out var returned, IntPtr.Zero)
                || returned < 32)
            {
                return (0, false, "", "");
            }

            var len = (int)Math.Min(returned, (uint)outBuf.Length);
            Marshal.Copy(outPtr, outBuf, 0, len);
            var removable = outBuf[10] != 0;
            var vendorOffset = BitConverter.ToInt32(outBuf, 12);
            var productOffset = BitConverter.ToInt32(outBuf, 16);
            var serialOffset = BitConverter.ToInt32(outBuf, 24);
            var busType = BitConverter.ToUInt32(outBuf, 28);
            var vendor = ReadNullTerminatedAscii(outBuf, vendorOffset, len);
            var product = ReadNullTerminatedAscii(outBuf, productOffset, len);
            var serial = ReadNullTerminatedAscii(outBuf, serialOffset, len);
            var model = $"{vendor} {product}".Trim();
            return (busType, removable, model, serial);
        }
        finally
        {
            Marshal.FreeHGlobal(queryPtr);
            Marshal.FreeHGlobal(outPtr);
        }
    }

    private static bool VerifyCompleteDiskVolumeLayout(int physicalDiskNumber, IReadOnlyList<RemovableDriveInfo> diskVolumes, out string error)
    {
        error = "";
        if (diskVolumes.Count == 0 || diskVolumes.Any(v => string.IsNullOrWhiteSpace(v.VolumeGuid)))
        {
            error = Loc.Tr("Состав томов на физическом диске неизвестен.");
            return false;
        }

        var expectedGuids = diskVolumes
            .Select(v => v.VolumeGuid)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var buf = new char[256];
        var find = FindFirstVolumeW(buf, (uint)buf.Length);
        if (find == IntPtr.Zero || find == new IntPtr(-1))
        {
            error = Loc.Tr("Не удалось проверить полный состав томов на физическом диске.");
            return false;
        }

        try
        {
            var foundOnDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            do
            {
                var nul = Array.IndexOf(buf, '\0');
                var volGuid = (nul >= 0 ? new string(buf, 0, nul) : new string(buf)).Trim();
                if (string.IsNullOrWhiteSpace(volGuid)) continue;
                var noSlash = volGuid.TrimEnd('\\');
                if (QueryPhysicalDiskNumber(noSlash) == physicalDiskNumber)
                {
                    if (!expectedGuids.Contains(volGuid))
                    {
                        error = Loc.Tr("На физическом диске есть скрытый или изменившийся том без подтверждённой буквы.");
                        return false;
                    }
                    foundOnDisk.Add(volGuid);
                }
            }
            while (FindNextVolumeW(find, buf, (uint)buf.Length));

            var err = Marshal.GetLastWin32Error();
            if (err != 18) // ERROR_NO_MORE_FILES
            {
                error = Loc.Tr($"Не удалось завершить перебор томов устройства (Win32 {err}).");
                return false;
            }

            if (foundOnDisk.Count != expectedGuids.Count)
            {
                error = Loc.Tr("Состав томов физического диска отличается от подтверждённого.");
                return false;
            }
            return true;
        }
        finally
        {
            FindVolumeClose(find);
        }
    }

    private static string QueryVolumeGuidPath(string letter)
    {
        var sb = new char[128];
        return GetVolumeNameForVolumeMountPointW(letter + "\\", sb, (uint)sb.Length)
            ? new string(sb, 0, Array.IndexOf(sb, '\0') is var idx && idx >= 0 ? idx : sb.Length)
            : "";
    }

    private static string ReadNullTerminatedAscii(byte[] buf, int offset, int length)
    {
        if (offset <= 0 || offset >= length) return "";
        var end = Array.IndexOf(buf, (byte)0, offset, length - offset);
        if (end < 0) end = length;
        return Encoding.ASCII.GetString(buf, offset, end - offset).Trim();
    }

    private static int QueryPhysicalDiskNumber(string letterOrDevicePath)
    {
        var path = letterOrDevicePath.StartsWith(@"\\", StringComparison.Ordinal)
            ? letterOrDevicePath
            : @"\\.\" + letterOrDevicePath;
        using var hDev = CreateFileW(path, 0, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (hDev.IsInvalid) return -1;
        return QueryPhysicalDiskNumber(hDev);
    }

    private static int QueryPhysicalDiskNumber(SafeFileHandle hDev)
    {
        var outPtr = Marshal.AllocHGlobal(12);
        try
        {
            if (!DeviceIoControl(hDev, IoctlStorageGetDeviceNumber, IntPtr.Zero, 0, outPtr, 12, out var returned, IntPtr.Zero)
                || returned < 8)
            {
                return -1;
            }
            return Marshal.ReadInt32(outPtr, 4); // STORAGE_DEVICE_NUMBER.DeviceNumber
        }
        finally
        {
            Marshal.FreeHGlobal(outPtr);
        }
    }

    private static string QueryVolumeDevicePath(string letter)
    {
        var sb = new char[512];
        var len = QueryDosDeviceW(letter, sb, (uint)sb.Length);
        if (len == 0) return "";
        var raw = new string(sb, 0, (int)len);
        var nul = raw.IndexOf('\0');
        return nul >= 0 ? raw[..nul] : raw;
    }

    private static void ScanKernelDiskHandles(string ntVolumePrefix, string letter, Dictionary<int, DriveLockProcess> byPid)
    {
        var selfPid = Environment.ProcessId;
        using var probeHandle = File.OpenHandle("NUL");
        var probeRaw = (ulong)probeHandle.DangerousGetHandle().ToInt64();

        var bufSize = 1024 * 1024;
        var ptr = IntPtr.Zero;
        try
        {
            while (bufSize <= 64 * 1024 * 1024)
            {
                ptr = Marshal.AllocHGlobal(bufSize);
                var status = (uint)NtQuerySystemInformation(SystemExtendedHandleInformation, ptr, bufSize, out var needed);
                if (status == 0) break;
                Marshal.FreeHGlobal(ptr);
                ptr = IntPtr.Zero;
                if (status != StatusInfoLengthMismatch) return;
                var nextSize = needed > (uint)(64 * 1024 * 1024 - 65536) ? int.MaxValue : (int)needed + 65536;
                bufSize = Math.Max(nextSize, bufSize > 32 * 1024 * 1024 ? int.MaxValue : bufSize * 2);
            }
            if (ptr == IntPtr.Zero) return;

            var countLong = (ulong)Marshal.ReadIntPtr(ptr).ToInt64();
            var count = (int)Math.Min(countLong, 500_000UL);
            var entrySize = Marshal.SizeOf<SystemHandleTableEntryInfoEx>();
            var headerSize = IntPtr.Size * 2;

            // Find exact ObjectTypeIndex for File handles dynamically via our own probe handle.
            ushort? fileObjectType = null;
            for (var i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<SystemHandleTableEntryInfoEx>(ptr + headerSize + i * entrySize);
                if ((int)(ulong)entry.UniqueProcessId == selfPid && (ulong)entry.HandleValue == probeRaw)
                {
                    fileObjectType = entry.ObjectTypeIndex;
                    break;
                }
            }
            if (!fileObjectType.HasValue) return;

            var procHandles = new Dictionary<int, IntPtr>();
            var procAccessDenied = new HashSet<int>();
            var currentProc = GetCurrentProcess();
            var pathBuf = new char[1024];

            try
            {
                for (var i = 0; i < count; i++)
                {
                    var entry = Marshal.PtrToStructure<SystemHandleTableEntryInfoEx>(ptr + headerSize + i * entrySize);
                    if (entry.ObjectTypeIndex != fileObjectType.Value) continue;

                    var pid = unchecked((int)(ulong)entry.UniqueProcessId);
                    if (pid <= 4 || pid == selfPid || byPid.ContainsKey(pid) || procAccessDenied.Contains(pid))
                        continue;

                    if (!procHandles.TryGetValue(pid, out var hProc))
                    {
                        hProc = OpenProcess(ProcessDupHandle | ProcessQueryLimitedInfo, false, (uint)pid);
                        if (hProc == IntPtr.Zero)
                        {
                            procAccessDenied.Add(pid);
                            continue;
                        }
                        procHandles[pid] = hProc;
                    }

                    if (!DuplicateHandle(hProc, (IntPtr)(long)(ulong)entry.HandleValue, currentProc, out var dupHandle, 0, false, DuplicateSameAccess))
                        continue;

                    try
                    {
                        // Strictly skip FILE_TYPE_PIPE / CHAR / UNKNOWN before calling GetFinalPathNameByHandleW
                        // so synchronous named pipes can never stall handle inspection.
                        if (GetFileType(dupHandle) != FileTypeDisk)
                            continue;

                        var pathLen = GetFinalPathNameByHandleW(dupHandle, pathBuf, (uint)pathBuf.Length, VolumeNameNt);
                        if (pathLen == 0 || pathLen >= pathBuf.Length)
                            continue;

                        var ntPath = new string(pathBuf, 0, (int)pathLen);
                        var isExactVolume = ntPath.Equals(ntVolumePrefix, StringComparison.OrdinalIgnoreCase);
                        var isSubPath = ntPath.StartsWith(ntVolumePrefix + "\\", StringComparison.OrdinalIgnoreCase);
                        if (!isExactVolume && !isSubPath)
                            continue;

                        var relative = isExactVolume ? letter + "\\" : letter + ntPath[ntVolumePrefix.Length..];
                        var procName = "";
                        var startUtc = DateTime.MinValue;
                        try
                        {
                            using var proc = Process.GetProcessById(pid);
                            procName = proc.ProcessName;
                            startUtc = proc.StartTime.ToUniversalTime();
                        }
                        catch { }

                        var canKill = FileLockInspector.CanTerminateProcess(pid, selfPid, procName, RmAppType.Unknown);
                        byPid[pid] = new DriveLockProcess(pid, startUtc, procName, relative, canKill);
                    }
                    finally
                    {
                        CloseHandle(dupHandle);
                    }
                }
            }
            finally
            {
                foreach (var h in procHandles.Values)
                    CloseHandle(h);
            }
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                Marshal.FreeHGlobal(ptr);
        }
    }

    private static uint FindDiskDevInst(int physicalDiskNumber)
    {
        if (physicalDiskNumber < 0) return 0;

        var diskGuid = GuidDevInterfaceDisk;
        var devInfoSet = SetupDiGetClassDevsW(ref diskGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
            return 0;

        try
        {
            var ifaceData = new SpDeviceInterfaceData { cbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };

            for (uint index = 0; SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, ref diskGuid, index, ref ifaceData); index++)
            {
                _ = SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, IntPtr.Zero, 0, out var requiredSize, IntPtr.Zero);
                if (requiredSize <= 8) continue;

                var detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    var devInfoData = new SpDevInfoData { cbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, detailBuf, requiredSize, out _, ref devInfoData))
                        continue;

                    var devicePath = Marshal.PtrToStringUni(detailBuf + 4) ?? "";
                    if (devicePath.Length > 0 && QueryPhysicalDiskNumber(devicePath) == physicalDiskNumber)
                        return devInfoData.DevInst;
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
            return 0;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    private static string QueryDeviceInstanceId(int physicalDiskNumber)
    {
        var devInst = FindDiskDevInst(physicalDiskNumber);
        if (devInst == 0) return "";
        var buf = new char[260];
        if (CM_Get_Device_IDW(devInst, buf, buf.Length, 0) != 0) return "";
        var nul = Array.IndexOf(buf, '\0');
        return (nul >= 0 ? new string(buf, 0, nul) : new string(buf)).Trim();
    }

    private static bool TryRequestDeviceEject(int physicalDiskNumber, out int vetoType, out string vetoName)
    {
        vetoType = 0;
        vetoName = "";
        var targetDevInst = FindDiskDevInst(physicalDiskNumber);
        if (targetDevInst == 0) return false;

        var ejectInst = ResolveEjectableAncestor(
            targetDevInst,
            node => CM_Get_Parent(out var parent, node, 0) == 0 ? parent : null,
            node =>
            {
                uint val = 0, len = 4, regType = 0;
                var p = Marshal.AllocHGlobal(4);
                try
                {
                    if (CM_Get_DevNode_Registry_PropertyW(node, CmDrpCapabilities, out regType, p, ref len, 0) == 0 && len >= 4)
                        val = (uint)Marshal.ReadInt32(p);
                }
                finally { Marshal.FreeHGlobal(p); }
                return val;
            });

        var vetoBuf = new char[260];
        var cr = CM_Request_Device_EjectW(ejectInst, out vetoType, vetoBuf, vetoBuf.Length, 0);
        var nul = Array.IndexOf(vetoBuf, '\0');
        vetoName = (nul >= 0 ? new string(vetoBuf, 0, nul) : new string(vetoBuf)).Trim();
        return cr == 0;
    }

    private static string FormatVetoMessage(int vetoType, string vetoName) =>
        string.IsNullOrWhiteSpace(vetoName)
            ? Loc.Tr($"Windows отказала в извлечении устройства (код вето {vetoType}).")
            : Loc.Tr($"Windows не отпускает устройство: {vetoName} (код вето {vetoType}).");

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandleTableEntryInfoEx
    {
        public IntPtr Object;
        public UIntPtr UniqueProcessId;
        public UIntPtr HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        byte[] lpInBuffer, int nInBufferSize,
        IntPtr lpOutBuffer, int nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out uint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle, IntPtr hSourceHandle, IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle, uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwOptions);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string lpszVolumeMountPoint, [Out] char[] lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolumeW([Out] char[] lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextVolumeW(IntPtr hFindVolume, [Out] char[] lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindVolumeClose(IntPtr hFindVolume);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint dnDevInst, [Out] char[] buffer, int bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_Registry_PropertyW(uint dnDevInst, uint ulProperty, out uint pulRegDataType, IntPtr buffer, ref uint pulLength, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Request_Device_EjectW(uint dnDevInst, out int pVetoType, [Out] char[] pszVetoName, int ulNameLength, int ulFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);
}
