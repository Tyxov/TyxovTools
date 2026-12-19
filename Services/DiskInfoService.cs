using System.IO;

namespace TyxovTools.Services;

/// <summary>
/// Reads drive usage from DriveInfo — no WMI, no elevated permissions required.
/// All operations are read-only.
/// </summary>
public class DiskInfoService
{
    public record DriveEntry(
        string Name,          // e.g. "C:\"
        string Label,         // volume label or empty
        string Format,        // NTFS, FAT32, etc.
        double TotalGb,
        double UsedGb,
        double FreeGb,
        double UsedPercent,
        bool   IsSystemDrive);

    public record DiskSnapshot(
        IReadOnlyList<DriveEntry> Drives,
        bool IsValid);

    public async Task<DiskSnapshot> GetDiskInfoAsync()
    {
        return await Task.Run(() =>
        {
            try
            {
                var entries = new List<DriveEntry>();

                string systemRoot = Path.GetPathRoot(Environment.GetFolderPath(
                    Environment.SpecialFolder.System)) ?? "C:\\";

                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    // Skip drives that are not ready (removable, network, empty optical)
                    if (!drive.IsReady) continue;

                    // Only fixed and network drives are relevant
                    if (drive.DriveType != DriveType.Fixed &&
                        drive.DriveType != DriveType.Network) continue;

                    double totalGb = 0, freeGb = 0, usedGb = 0, usedPct = 0;

                    try
                    {
                        totalGb  = Math.Round(drive.TotalSize       / 1_073_741_824.0, 1);
                        freeGb   = Math.Round(drive.TotalFreeSpace  / 1_073_741_824.0, 1);
                        usedGb   = Math.Round((drive.TotalSize - drive.TotalFreeSpace) / 1_073_741_824.0, 1);
                        usedPct  = totalGb > 0 ? Math.Round(usedGb / totalGb * 100.0, 1) : 0;
                    }
                    catch
                    {
                        // Drive became unavailable between IsReady check and size read
                        continue;
                    }

                    bool isSystem = string.Equals(
                        drive.RootDirectory.FullName,
                        systemRoot,
                        StringComparison.OrdinalIgnoreCase);

                    entries.Add(new DriveEntry(
                        Name:         drive.Name,
                        Label:        drive.VolumeLabel ?? string.Empty,
                        Format:       drive.DriveFormat ?? "Unknown",
                        TotalGb:      totalGb,
                        UsedGb:       usedGb,
                        FreeGb:       freeGb,
                        UsedPercent:  usedPct,
                        IsSystemDrive: isSystem));
                }

                return new DiskSnapshot(entries, IsValid: entries.Count > 0);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[DiskInfoService] Failed: {ex.Message}");
                return new DiskSnapshot(Array.Empty<DriveEntry>(), IsValid: false);
            }
        });
    }
}
