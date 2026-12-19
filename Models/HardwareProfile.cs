namespace TyxovTools.Models;

/// <summary>What kind of drive the Windows volume lives on. Decides whether disk-heavy advice is safe.</summary>
public enum StorageKind
{
    Unknown,
    HardDisk,
    SataSsd,
    NvmeSsd,
}

/// <summary>How the machine's graphics are arranged — the single biggest factor in what a boost can honestly do.</summary>
public enum GraphicsKind
{
    /// <summary>Nothing usable was reported (headless, virtual machine, driver missing).</summary>
    Unavailable,

    /// <summary>Only integrated graphics: memory is shared with the CPU, so background load matters more than GPU settings.</summary>
    Integrated,

    /// <summary>Only discrete graphics.</summary>
    Dedicated,

    /// <summary>Both adapters present; the discrete one is the one a game will use.</summary>
    Hybrid,
}

/// <summary>One detected display adapter, with whatever the driver was willing to report.</summary>
public sealed record GpuInfo(
    string Name,
    string Vendor,
    GraphicsKind Kind,
    double? VramGb,
    string DriverVersion,
    string DriverDate)
{
    public string Summary
    {
        get
        {
            string vram = VramGb is { } gb ? $"  ·  {gb:0.#} GB" : string.Empty;
            return $"{Name}{vram}";
        }
    }
}

/// <summary>
/// The raw inputs the assessment runs on. Split out from the detected profile so
/// the scoring can be exercised without a real machine behind it.
/// </summary>
public sealed record HardwareFacts(
    int LogicalProcessors,
    int PhysicalCores,
    int MaxClockMhz,
    double RamTotalGb,
    StorageKind Storage,
    GraphicsKind Graphics,
    double? VramGb,
    bool IsPortable);

/// <summary>
/// What the assessment concluded: a score, the tier that score points at, and the
/// reasons in plain language so the user can see why the tool chose it.
/// </summary>
public sealed record HardwareAssessment(
    int Score,
    PerformanceProfile RecommendedProfile,
    IReadOnlyList<string> Notes);

/// <summary>
/// Everything detected about the machine, already resolved for display. Read-only:
/// nothing in this record is written back to Windows.
/// </summary>
public sealed record HardwareProfile(
    string OsCaption,
    string OsBuild,
    string CpuName,
    int PhysicalCores,
    int LogicalProcessors,
    int MaxClockMhz,
    double RamTotalGb,
    StorageKind Storage,
    string StorageName,
    GraphicsKind Graphics,
    IReadOnlyList<GpuInfo> Adapters,
    bool IsPortable,
    HardwareAssessment Assessment)
{
    public string CpuSummary =>
        $"{CpuName}  ·  {PhysicalCores}C/{LogicalProcessors}T"
        + (MaxClockMhz > 0 ? $"  ·  {MaxClockMhz / 1000.0:0.0} GHz" : string.Empty);

    public string RamSummary => RamTotalGb > 0 ? $"{RamTotalGb:0.#} GB installed" : "Memory size unavailable";

    public string StorageSummary => Storage switch
    {
        StorageKind.HardDisk => $"{StorageName}  ·  mechanical drive",
        StorageKind.SataSsd  => $"{StorageName}  ·  SATA SSD",
        StorageKind.NvmeSsd  => $"{StorageName}  ·  NVMe SSD",
        _                    => $"{StorageName}  ·  drive type unknown",
    };

    public string GraphicsSummary => Graphics switch
    {
        GraphicsKind.Integrated => "Integrated graphics",
        GraphicsKind.Dedicated  => "Discrete graphics",
        GraphicsKind.Hybrid     => "Hybrid (integrated + discrete)",
        _                       => "Graphics unavailable",
    };

    public string FormFactorText => IsPortable ? "Laptop (battery present)" : "Desktop / mains powered";

    public string RecommendedProfileName => PerformanceProfiles.NameOf(Assessment.RecommendedProfile);

    /// <summary>e.g. "Hardware score 39 / 100".</summary>
    public string ScoreText => $"Hardware score {Assessment.Score} / 100";
}
