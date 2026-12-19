using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// Hardware assessment tests. <see cref="HardwareProfileService.Assess"/> and
/// <see cref="HardwareProfileService.ClassifyAdapter"/> are pure functions — no
/// WMI, no registry, no real machine — so a weak laptop and a gaming desktop can
/// be exercised side by side. The point of these tests is that the recommendation
/// is *capped by the weakest part*: a fast CPU behind 4 GB of memory must not be
/// sold the top tier.
/// </summary>
public class HardwareProfileServiceTests
{
    private static HardwareFacts Facts(
        int logical = 8,
        int cores = 4,
        int clockMhz = 3000,
        double ramGb = 16,
        StorageKind storage = StorageKind.NvmeSsd,
        GraphicsKind graphics = GraphicsKind.Dedicated,
        double? vramGb = 8,
        bool portable = false)
        => new(logical, cores, clockMhz, ramGb, storage, graphics, vramGb, portable);

    // ── Tier selection ───────────────────────────────────────────────────────

    [Fact]
    public void VeryWeakLaptop_ScoresVeryLowEnd()
    {
        var assessment = HardwareProfileService.Assess(Facts(
            logical: 2, cores: 2, clockMhz: 1600, ramGb: 4,
            storage: StorageKind.HardDisk, graphics: GraphicsKind.Integrated,
            vramGb: null, portable: true));

        Assert.Equal(PerformanceProfile.VeryLowEnd, assessment.RecommendedProfile);
    }

    [Fact]
    public void HighEndDesktop_ScoresMaximum()
    {
        var assessment = HardwareProfileService.Assess(Facts(
            logical: 16, cores: 8, clockMhz: 3800, ramGb: 32,
            storage: StorageKind.NvmeSsd, graphics: GraphicsKind.Dedicated,
            vramGb: 12, portable: false));

        Assert.Equal(PerformanceProfile.Maximum, assessment.RecommendedProfile);
        Assert.Equal(100, assessment.Score);
    }

    [Fact]
    public void ScoreIsAlwaysWithinBounds()
    {
        int lowest  = HardwareProfileService.Assess(Facts(
            logical: 1, cores: 1, clockMhz: 800, ramGb: 0,
            storage: StorageKind.HardDisk, graphics: GraphicsKind.Unavailable,
            vramGb: null, portable: true)).Score;

        int highest = HardwareProfileService.Assess(Facts(
            logical: 64, cores: 32, clockMhz: 5000, ramGb: 128,
            storage: StorageKind.NvmeSsd, graphics: GraphicsKind.Dedicated,
            vramGb: 24, portable: false)).Score;

        Assert.InRange(lowest, 0, 100);
        Assert.InRange(highest, 0, 100);
    }

    // ── Caps: the weakest part decides ───────────────────────────────────────

    [Fact]
    public void FourGigabytes_CapsAtLowEnd()
    {
        var assessment = HardwareProfileService.Assess(Facts(
            logical: 8, cores: 4, clockMhz: 3200, ramGb: 4,
            storage: StorageKind.NvmeSsd, graphics: GraphicsKind.Dedicated,
            vramGb: 8, portable: false));

        Assert.Equal(PerformanceProfile.LowEnd, assessment.RecommendedProfile);
        Assert.Contains(assessment.Notes, n => n.Contains("4 GB", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EightGigabytes_CapsAtPerformance()
    {
        var assessment = HardwareProfileService.Assess(Facts(
            logical: 8, cores: 4, clockMhz: 3600, ramGb: 8,
            storage: StorageKind.NvmeSsd, graphics: GraphicsKind.Dedicated,
            vramGb: 8, portable: false));

        Assert.Equal(PerformanceProfile.Performance, assessment.RecommendedProfile);
        Assert.Contains(assessment.Notes, n => n.Contains("8 GB", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MechanicalDrive_CapsAtBalanced()
    {
        var assessment = HardwareProfileService.Assess(Facts(
            logical: 16, cores: 8, clockMhz: 3800, ramGb: 32,
            storage: StorageKind.HardDisk, graphics: GraphicsKind.Dedicated,
            vramGb: 12, portable: false));

        Assert.Equal(PerformanceProfile.Balanced, assessment.RecommendedProfile);
        Assert.Contains(assessment.Notes, n => n.Contains("mechanical", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Laptop_CapsAtPerformance()
    {
        var assessment = HardwareProfileService.Assess(Facts(
            logical: 16, cores: 8, clockMhz: 3800, ramGb: 32,
            storage: StorageKind.NvmeSsd, graphics: GraphicsKind.Dedicated,
            vramGb: 12, portable: true));

        Assert.Equal(PerformanceProfile.Performance, assessment.RecommendedProfile);
        Assert.Contains(assessment.Notes, n => n.Contains("laptop", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void IntegratedGraphics_NotesSharingWithProcessor()
    {
        var assessment = HardwareProfileService.Assess(Facts(
            logical: 8, cores: 4, clockMhz: 3600, ramGb: 16,
            storage: StorageKind.NvmeSsd, graphics: GraphicsKind.Integrated,
            vramGb: null, portable: false));

        Assert.True((int)assessment.RecommendedProfile <= (int)PerformanceProfile.Performance);
        Assert.Contains(assessment.Notes, n => n.Contains("Integrated graphics", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UnavailableGraphics_StaysConservative()
    {
        var assessment = HardwareProfileService.Assess(Facts(
            logical: 8, cores: 4, clockMhz: 3200, ramGb: 16,
            storage: StorageKind.NvmeSsd, graphics: GraphicsKind.Unavailable,
            vramGb: null, portable: false));

        Assert.Contains(assessment.Notes, n => n.Contains("could not be identified", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExtraNotes_ArePreservedAtTheFront()
    {
        var assessment = HardwareProfileService.Assess(
            Facts(),
            new[] { "Hybrid graphics detected." });

        Assert.Equal("Hybrid graphics detected.", assessment.Notes[0]);
    }

    // ── Adapter classification ───────────────────────────────────────────────

    [Theory]
    [InlineData("NVIDIA GeForce RTX 3060", GraphicsKind.Dedicated, "NVIDIA")]
    [InlineData("NVIDIA Quadro P2000", GraphicsKind.Dedicated, "NVIDIA")]
    [InlineData("Intel(R) UHD Graphics 620", GraphicsKind.Integrated, "Intel")]
    [InlineData("Intel(R) Arc(TM) A770 Graphics", GraphicsKind.Dedicated, "Intel")]
    [InlineData("AMD Radeon RX 6800 XT", GraphicsKind.Dedicated, "AMD")]
    [InlineData("AMD Radeon(TM) Graphics", GraphicsKind.Integrated, "AMD")]
    [InlineData("Some Unlabelled Adapter", GraphicsKind.Integrated, "Unknown")]
    public void ClassifyAdapter_ReadsVendorAndKind(string name, GraphicsKind expectedKind, string expectedVendor)
    {
        var (vendor, kind) = HardwareProfileService.ClassifyAdapter(name, pnp: string.Empty);

        Assert.Equal(expectedKind, kind);
        Assert.Equal(expectedVendor, vendor);
    }

    [Fact]
    public void ClassifyAdapter_UsesVendorIdWhenNameIsVague()
    {
        var (vendor, kind) = HardwareProfileService.ClassifyAdapter("Display Adapter", "PCI\\VEN_10DE&DEV_2504");

        Assert.Equal("NVIDIA", vendor);
        Assert.Equal(GraphicsKind.Dedicated, kind);
    }

    // ── Stored-tier parsing ──────────────────────────────────────────────────

    [Theory]
    [InlineData("Maximum", PerformanceProfile.Maximum)]
    [InlineData("verylowend", PerformanceProfile.VeryLowEnd)]
    [InlineData("not-a-tier", PerformanceProfile.Balanced)]
    [InlineData("", PerformanceProfile.Balanced)]
    public void ParseStoredProfile_FallsBackToBalanced(string stored, PerformanceProfile expected)
    {
        Assert.Equal(expected, PerformanceProfiles.Parse(stored));
    }
}
