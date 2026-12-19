using System.Globalization;
using System.Management;

namespace TyxovTools.Services;

/// <summary>
/// Reads static system information once via WMI and Environment APIs.
/// All queries are read-only — no system modifications.
/// </summary>
public class SystemInfoService
{
    public record SystemInfo(
        string OsCaption,
        string OsBuild,
        string CpuName,
        int CpuCores,
        int CpuLogicalProcessors,
        double RamTotalGb,
        string Uptime,
        string GpuName,
        int CpuSpeedMhz);

    public async Task<SystemInfo> GetSystemInfoAsync()
    {
        return await Task.Run(() =>
        {
            string osCaption         = GetWmiString("Win32_OperatingSystem", "Caption")       ?? "Windows (unavailable)";
            string osBuildNumber     = GetWmiString("Win32_OperatingSystem", "BuildNumber")   ?? "?";
            string cpuName           = GetWmiString("Win32_Processor",       "Name")          ?? "CPU (unavailable)";
            int    cpuCores          = GetWmiInt   ("Win32_Processor",       "NumberOfCores");
            int    cpuLogical        = GetWmiInt   ("Win32_Processor",       "NumberOfLogicalProcessors");
            double ramTotalKb        = GetWmiDouble("Win32_OperatingSystem", "TotalVisibleMemorySize");
            double ramTotalGb        = ramTotalKb > 0 ? Math.Round(ramTotalKb / 1024.0 / 1024.0, 1) : 0;
            string gpuName           = GetWmiString("Win32_VideoController", "Name") ?? "GPU (unavailable)";
            int    cpuSpeedMhz       = GetWmiInt   ("Win32_Processor",       "MaxClockSpeed");

            TimeSpan uptime          = TimeSpan.FromMilliseconds(Environment.TickCount64);
            string uptimeStr         = $"{(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m";

            return new SystemInfo(
                osCaption.Trim(),
                osBuildNumber,
                cpuName.Trim(),
                cpuCores,
                cpuLogical,
                ramTotalGb,
                uptimeStr,
                gpuName.Trim(),
                cpuSpeedMhz);
        });
    }

    // ── WMI helpers ────────────────────────────────────────────────────────

    private static string? GetWmiString(string wmiClass, string property)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT {property} FROM {wmiClass}");
            foreach (ManagementObject obj in searcher.Get())
                return obj[property]?.ToString();
        }
        catch { /* WMI unavailable or permission denied */ }
        return null;
    }

    private static int GetWmiInt(string wmiClass, string property)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT {property} FROM {wmiClass}");
            foreach (ManagementObject obj in searcher.Get())
                if (obj[property] is { } val &&
                    int.TryParse(val.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
                    return result;
        }
        catch { }
        return 0;
    }

    private static double GetWmiDouble(string wmiClass, string property)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT {property} FROM {wmiClass}");
            foreach (ManagementObject obj in searcher.Get())
                if (obj[property] is { } val &&
                    double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double result))
                    return result;
        }
        catch { }
        return 0;
    }
}
