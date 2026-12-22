namespace Wc.Core.Status;

public sealed record StorageVolume(string Root, string Label, long TotalBytes, long FreeBytes)
{
    public string Letter => Root.TrimEnd('\\');
    public int UsedPercent => TotalBytes > 0
        ? (int)Math.Round(100 * Math.Clamp((TotalBytes - FreeBytes) / (double)TotalBytes, 0, 1))
        : 0;

    public static IReadOnlyList<StorageVolume> ReadLocal()
    {
        var volumes = new List<StorageVolume>();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (IOException) { return volumes; }
        catch (UnauthorizedAccessException) { return volumes; }

        foreach (var drive in drives.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                var total = drive.TotalSize;
                if (total > 0)
                    volumes.Add(new StorageVolume(drive.Name, drive.VolumeLabel, total, drive.TotalFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A locked or disconnected volume must not hide the other drives.
            }
        }
        return volumes;
    }
}
