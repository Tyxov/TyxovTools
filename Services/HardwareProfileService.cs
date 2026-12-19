using System.Globalization;
using System.Management;
using Microsoft.Win32;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// Works out what the machine actually is: processor, memory, system drive,
/// graphics arrangement and whether it is a laptop. Everything here is a
/// read-only WMI/registry read — the detection itself never changes a setting.
///
/// The result is used for two things: to show the user the detected hardware and
/// to pick the tier that suits it. Tiers are capped by the weakest part of the
/// machine (memory, drive, portability) rather than by the average, because a
/// fast CPU behind 4 GB of memory does not make a fast machine.
/// </summary>
public class HardwareProfileService
{
    /// <summary>Detects the machine. Blocking WMI work — call from a background thread.</summary>
    public HardwareProfile Detect()
    {
        var cpu      = ReadCpu();
        double ramGb = ReadRamGb();
        var disk     = ReadBootDisk();
        var adapters = ReadAdapters();
        var (portable, portableReason) = ReadFormFactor();

        GraphicsKind graphics = adapters.Count == 0
            ? GraphicsKind.Unavailable
            : adapters.Any(a => a.Kind == GraphicsKind.Dedicated) && adapters.Any(a => a.Kind == GraphicsKind.Integrated)
                ? GraphicsKind.Hybrid
                : adapters.Any(a => a.Kind == GraphicsKind.Dedicated)
                    ? GraphicsKind.Dedicated
                    : GraphicsKind.Integrated;

        double largestVram = adapters
            .Where(a => a.Kind is GraphicsKind.Dedicated or GraphicsKind.Integrated)
            .Select(a => a.VramGb)
            .Where(v => v is > 0)
            .Select(v => v!.Value)
            .DefaultIfEmpty(0)
            .Max();

        double? bestVram = largestVram > 0 ? largestVram : null;

        var facts = new HardwareFacts(
            LogicalProcessors: cpu.Logical,
            PhysicalCores:     cpu.Cores,
            MaxClockMhz:       cpu.ClockMhz,
            RamTotalGb:        ramGb,
            Storage:           disk.Kind,
            Graphics:          graphics,
            VramGb:            bestVram,
            IsPortable:        portable);

        var notes = BuildNotes(facts, adapters, portableReason);

        return new HardwareProfile(
            OsCaption:         ReadOsCaption(),
            OsBuild:           ReadOsBuild(),
            CpuName:           cpu.Name,
            PhysicalCores:     cpu.Cores,
            LogicalProcessors: cpu.Logical,
            MaxClockMhz:       cpu.ClockMhz,
            RamTotalGb:        ramGb,
            Storage:           disk.Kind,
            StorageName:       disk.Model,
            Graphics:          graphics,
            Adapters:          adapters,
            IsPortable:        portable,
            Assessment:        Assess(facts, notes));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Assessment (pure — no system access, so it can be tested directly)
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Scores the machine out of 100 and points it at a tier. The score is a
    /// rough capability index, not a benchmark: processor 40 points, memory 25,
    /// graphics 25, system drive 10. Rounded down to the weaker tiers on purpose —
    /// overselling a machine is what makes an optimiser feel useless.
    /// </summary>
    public static HardwareAssessment Assess(HardwareFacts facts, IReadOnlyList<string>? extraNotes = null)
    {
        int cpuPoints = CpuPoints(facts);
        int ramPoints = RamPoints(facts.RamTotalGb);
        int gpuPoints = GraphicsPoints(facts);
        int ioPoints  = StoragePoints(facts.Storage);

        int score = Math.Clamp(cpuPoints + ramPoints + gpuPoints + ioPoints, 0, 100);

        var profile = score switch
        {
            < 22 => PerformanceProfile.VeryLowEnd,
            < 40 => PerformanceProfile.LowEnd,
            < 62 => PerformanceProfile.Balanced,
            < 82 => PerformanceProfile.Performance,
            _    => PerformanceProfile.Maximum,
        };

        // Caps: the recommendation never climbs past what the weakest part of the
        // machine can justify. The tiers stay selectable by hand — this only
        // decides what the tool suggests.
        var notes = new List<string>(extraNotes ?? Array.Empty<string>());

        if (facts.RamTotalGb is > 0 and <= 4.5)
        {
            profile = Min(profile, PerformanceProfile.LowEnd);
            notes.Add("4 GB of memory or less: Windows itself needs most of it, so the recommended tier is capped.");
        }
        else if (facts.RamTotalGb is > 4.5 and <= 8.5)
        {
            profile = Min(profile, PerformanceProfile.Performance);
            notes.Add("8 GB of memory or less: the recommended tier is capped so the desktop keeps working while you play.");
        }

        if (facts.Storage == StorageKind.HardDisk)
        {
            profile = Min(profile, PerformanceProfile.Balanced);
            notes.Add("The system drive is mechanical: disk-heavy tweaks are left alone, and the tier is capped.");
        }

        if (facts.IsPortable)
        {
            profile = Min(profile, PerformanceProfile.Performance);
            notes.Add("Battery present: the top tier is not recommended on a laptop, where power and thermals limit it.");
        }

        if (facts.Graphics == GraphicsKind.Integrated)
        {
            profile = Min(profile, PerformanceProfile.Performance);
            notes.Add("Integrated graphics: memory is shared with the processor, so closing background load helps more than GPU settings.");
        }

        if (facts.Graphics == GraphicsKind.Unavailable)
        {
            notes.Add("Graphics could not be identified, so the assessment stays conservative.");
        }

        return new HardwareAssessment(score, profile, notes);
    }

    private static PerformanceProfile Min(PerformanceProfile a, PerformanceProfile b)
        => (PerformanceProfile)Math.Min((int)a, (int)b);

    private static int CpuPoints(HardwareFacts facts)
    {
        // Threads: 2 cores scores nothing, 8 threads tops the cores part out.
        int threads = facts.LogicalProcessors > 0
            ? facts.LogicalProcessors
            : facts.PhysicalCores;

        int corePoints = Math.Clamp((threads - 2) * 4, 0, 24);

        int clockPoints = facts.MaxClockMhz switch
        {
            <= 0    => 4,   // unknown: neither rewarded nor punished
            < 1800  => 0,
            < 2200  => 4,
            < 2600  => 6,
            < 3000  => 8,
            < 3600  => 12,
            _       => 16,
        };

        return Math.Clamp(corePoints + clockPoints, 0, 40);
    }

    private static int RamPoints(double ramGb) => ramGb switch
    {
        <= 0 => 10,   // unknown: assume an ordinary machine
        < 4  => 2,
        < 6  => 6,
        < 8  => 10,
        < 12 => 14,
        < 16 => 18,
        < 24 => 21,
        < 32 => 23,
        _    => 25,
    };

    private static int GraphicsPoints(HardwareFacts facts)
    {
        if (facts.Graphics == GraphicsKind.Unavailable) return 8;

        if (facts.Graphics == GraphicsKind.Integrated) return 6;

        // Discrete: video memory is the only trustworthy signal available.
        return facts.VramGb switch
        {
            null    => 15,
            >= 8    => 25,
            >= 6    => 22,
            >= 4    => 18,
            >= 2    => 13,
            _       => 10,
        };
    }

    private static int StoragePoints(StorageKind storage) => storage switch
    {
        StorageKind.NvmeSsd  => 10,
        StorageKind.SataSsd  => 7,
        StorageKind.Unknown  => 4,
        _                    => 0,   // mechanical
    };

    private static List<string> BuildNotes(HardwareFacts facts, IReadOnlyList<GpuInfo> adapters, string? portableReason)
    {
        var notes = new List<string>();

        if (adapters.Count > 1)
            notes.Add($"{adapters.Count} display adapters detected; the strongest one is used for the assessment.");

        if (facts.Graphics == GraphicsKind.Hybrid)
            notes.Add("Hybrid graphics: games render on the discrete adapter, so the integrated one is left untouched.");

        if (portableReason is not null)
            notes.Add(portableReason);

        if (facts.Storage == StorageKind.Unknown)
            notes.Add("The system drive type could not be read, so no storage-specific change is made.");

        return notes;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Detection
    // ═════════════════════════════════════════════════════════════════════════

    private static (string Name, int Cores, int Logical, int ClockMhz) ReadCpu()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor");

            foreach (ManagementObject obj in searcher.Get())
            {
                return (
                    obj["Name"]?.ToString()?.Trim() ?? "Processor (unavailable)",
                    ToInt(obj["NumberOfCores"]),
                    ToInt(obj["NumberOfLogicalProcessors"]),
                    ToInt(obj["MaxClockSpeed"]));
            }
        }
        catch { /* WMI unavailable: the profile falls back to conservative values */ }

        return ("Processor (unavailable)", 0, Environment.ProcessorCount, 0);
    }

    private static double ReadRamGb()
    {
        // Win32_ComputerSystem reports the installed total; the operating system's
        // "visible" figure leaves out hardware-reserved memory, which is not what
        // the user sees on the box or in Task Manager's "installed" line.
        double bytes = ToDouble(ReadWmiValue("Win32_ComputerSystem", "TotalPhysicalMemory"));

        if (bytes <= 0)
            bytes = ToDouble(ReadWmiValue("Win32_OperatingSystem", "TotalVisibleMemorySize")) * 1024.0;

        return bytes > 0 ? Math.Round(bytes / 1073741824.0, 1) : 0;
    }

    private static (StorageKind Kind, string Model) ReadBootDisk()
    {
        try
        {
            int index = -1;
            using (var searcher = new ManagementObjectSearcher(
                       "SELECT DiskIndex, Bootable FROM Win32_DiskPartition WHERE Bootable = TRUE"))
            {
                foreach (ManagementObject obj in searcher.Get())
                {
                    index = ToInt(obj["DiskIndex"]);
                    break;
                }
            }

            if (index < 0) return (StorageKind.Unknown, "System drive");

            string model = "System drive";

            try
            {
                using var searcher = new ManagementObjectSearcher(
                    $"SELECT Model FROM Win32_DiskDrive WHERE Index = {index}");
                foreach (ManagementObject obj in searcher.Get())
                {
                    model = obj["Model"]?.ToString()?.Trim() ?? model;
                    break;
                }
            }
            catch { }

            return (ReadStorageKind(index, model), model);
        }
        catch
        {
            return (StorageKind.Unknown, "System drive");
        }
    }

    /// <summary>
    /// Media type comes from the storage namespace (the only place Windows states
    /// SSD vs HDD plainly). Falls back to the model string, and to "unknown" —
    /// which makes the tool quieter, never bolder.
    /// </summary>
    private static StorageKind ReadStorageKind(int diskIndex, string model)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery($"SELECT MediaType, BusType FROM MSFT_PhysicalDisk WHERE DeviceId = '{diskIndex}'"));

            foreach (ManagementObject obj in searcher.Get())
            {
                int mediaType = ToInt(obj["MediaType"]);   // 3 = HDD, 4 = SSD, 5 = SCM
                int busType   = ToInt(obj["BusType"]);     // 17 = NVMe

                if (mediaType == 3) return StorageKind.HardDisk;
                if (mediaType is 4 or 5)
                    return busType == 17 ? StorageKind.NvmeSsd : StorageKind.SataSsd;
            }
        }
        catch { /* storage namespace unavailable (older Windows / restricted): fall through */ }

        if (model.Contains("SSD", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
            return StorageKind.SataSsd;

        return StorageKind.Unknown;
    }

    private static IReadOnlyList<GpuInfo> ReadAdapters()
    {
        var adapters = new List<GpuInfo>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID, DriverVersion, DriverDate, AdapterRAM FROM Win32_VideoController");

            foreach (ManagementObject obj in searcher.Get())
            {
                string name = obj["Name"]?.ToString()?.Trim() ?? string.Empty;
                if (name.Length == 0) continue;

                string pnp = obj["PNPDeviceID"]?.ToString() ?? string.Empty;

                if (IsVirtualAdapter(name, pnp)) continue;

                var (vendor, kind) = ClassifyAdapter(name, pnp);
                double? vram       = ReadVram(obj, name);
                string driver      = obj["DriverVersion"]?.ToString()?.Trim() ?? "unknown";
                string date        = FormatDriverDate(obj["DriverDate"]?.ToString());

                adapters.Add(new GpuInfo(name, vendor, kind, vram, driver, date));
            }
        }
        catch { }

        // Discrete first: that is the adapter a game will actually use.
        return adapters
            .OrderByDescending(a => a.Kind == GraphicsKind.Dedicated)
            .ToList();
    }

    /// <summary>Remote-desktop, virtual-machine and basic-display adapters say nothing about gaming capability.</summary>
    private static bool IsVirtualAdapter(string name, string pnp)
    {
        string[] markers =
        {
            "microsoft basic display", "microsoft remote display", "remote display adapter",
            "vmware", "virtualbox", "virtual machine", "hyper-v", "citrix", "parsec",
            "meta virtual", "basic render", "indirect display", "spacedesk", "virtual display",
        };

        string haystack = (name + " " + pnp).ToLowerInvariant();
        return markers.Any(m => haystack.Contains(m));
    }

    /// <summary>
    /// Integrated vs discrete from the adapter name. Only used to decide how much
    /// weight the GPU carries in the assessment and whether the tool should stay
    /// away from graphics settings — nothing is written to the driver either way.
    /// </summary>
    internal static (string Vendor, GraphicsKind Kind) ClassifyAdapter(string name, string pnp)
    {
        string n   = name.ToLowerInvariant();
        string pnpL = pnp.ToLowerInvariant();

        bool isNvidia = n.Contains("nvidia") || n.Contains("geforce") || n.Contains("quadro")
                        || n.Contains("rtx") || n.Contains("gtx") || pnpL.Contains("ven_10de");
        if (isNvidia) return ("NVIDIA", GraphicsKind.Dedicated);

        bool isIntel = n.Contains("intel") || pnpL.Contains("ven_8086");
        if (isIntel)
        {
            // Arc is a discrete line; everything else Intel ships is integrated.
            bool arc = n.Contains("arc a") || n.Contains("arc b") || n.Contains("arc pro")
                       || n.Contains(" arc");
            return ("Intel", arc ? GraphicsKind.Dedicated : GraphicsKind.Integrated);
        }

        bool isAmd = n.Contains("amd") || n.Contains("radeon") || n.Contains("ati ")
                     || pnpL.Contains("ven_1002");
        if (isAmd)
        {
            bool discrete = n.Contains("rx ") || n.Contains("rx 9") || n.Contains("radeon pro")
                            || n.Contains("radeon vii") || n.Contains("vega 56") || n.Contains("vega 64")
                            || n.Contains("5700") || n.Contains("6800") || n.Contains("6900")
                            || n.Contains("7800") || n.Contains("7900") || n.Contains("r9 ");
            return ("AMD", discrete ? GraphicsKind.Dedicated : GraphicsKind.Integrated);
        }

        // Unknown vendor: nothing about the name proves a discrete card, so the
        // conservative reading (integrated) is used — it caps the tier rather
        // than promising performance the adapter may not have.
        return ("Unknown", GraphicsKind.Integrated);
    }

    /// <summary>
    /// Video memory. WMI's AdapterRAM is a 32-bit field, so it cannot describe the
    /// 8 GB and 12 GB cards this feature is meant for; the driver's own
    /// qwMemorySize value is used when present, and "unknown" is reported rather
    /// than a made-up number.
    /// </summary>
    private static double? ReadVram(ManagementObject obj, string adapterName)
    {
        try
        {
            object? raw = obj["AdapterRAM"];
            if (raw is not null)
            {
                double bytes = ToDouble(raw);
                double gb    = bytes / 1073741824.0;

                // The 32-bit field saturates around 4 GB and reports nonsense below
                // 0.5 GB, so only the believable middle is used.
                if (gb is >= 0.5 and < 4.0) return Math.Round(gb, 1);
            }
        }
        catch { }

        double? fromDriver = ReadVramFromDriver(adapterName);
        if (fromDriver is > 0) return Math.Round(fromDriver.Value, 1);

        return null;
    }

    private static double? ReadVramFromDriver(string adapterName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");

            if (key is null) return null;

            foreach (string sub in key.GetSubKeyNames())
            {
                if (sub.Length != 4 || !int.TryParse(sub, out _)) continue;

                using var adapter = key.OpenSubKey(sub);
                if (adapter is null) continue;

                string desc = adapter.GetValue("DriverDesc")?.ToString() ?? string.Empty;
                if (desc.Length == 0) continue;

                if (!desc.Contains(NameKey(adapterName), StringComparison.OrdinalIgnoreCase)
                    && !adapterName.Contains(NameKey(desc), StringComparison.OrdinalIgnoreCase))
                    continue;

                object? size = adapter.GetValue("HardwareInformation.qwMemorySize");
                if (size is null) continue;

                double bytes = ToDouble(size);
                if (bytes <= 0) continue;

                return bytes / 1073741824.0;
            }
        }
        catch { }

        return null;

        // The registry description is often shorter than the WMI name
        // ("NVIDIA GeForce RTX 3060" vs "NVIDIA GeForce RTX 3060"), so compare on
        // the first few words to survive suffix differences.
        static string NameKey(string value)
        {
            var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return words.Length <= 3 ? value.Trim() : string.Join(' ', words.Take(3));
        }
    }

    private static (bool Portable, string? Reason) ReadFormFactor()
    {
        try
        {
            using (var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Battery"))
            {
                foreach (ManagementObject _ in searcher.Get())
                    return (true, "A battery was detected, so the machine is treated as a laptop.");
            }
        }
        catch { }

        try
        {
            object? systemType = ReadWmiValue("Win32_ComputerSystem", "PCSystemType");
            if (ToInt(systemType) == 2)   // 2 = Mobile
                return (true, "Windows reports this machine as a mobile system.");
        }
        catch { }

        return (false, null);
    }

    private static string ReadOsCaption()
    {
        string caption = ReadWmiValue("Win32_OperatingSystem", "Caption")?.ToString()?.Trim() ?? "Windows";
        return caption.Replace("Microsoft ", string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadOsBuild()
        => ReadWmiValue("Win32_OperatingSystem", "BuildNumber")?.ToString()?.Trim() ?? "?";

    private static object? ReadWmiValue(string wmiClass, string property)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT {property} FROM {wmiClass}");
            foreach (ManagementObject obj in searcher.Get())
                return obj[property];
        }
        catch { }

        return null;
    }

    private static string FormatDriverDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "unknown";

        // WMI hands back CIM_DATETIME, e.g. 20230412000000.000000-000
        if (raw.Length >= 8
            && DateTime.TryParseExact(raw[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
                                      DateTimeStyles.None, out DateTime date))
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return raw;
    }

    private static int ToInt(object? value)
    {
        if (value is null) return 0;
        try { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
        catch { return 0; }
    }

    private static double ToDouble(object? value)
    {
        if (value is null) return 0;
        try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch { return 0; }
    }
}
