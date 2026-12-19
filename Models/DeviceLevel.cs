using System.Windows.Media;

namespace TyxovTools.Models;

/// <summary>
/// Where a machine sits on the ladder, from "only just usable" to "eats
/// anything". This describes what the hardware *is*, which is a different
/// question from <see cref="PerformanceProfile"/>: that enum says what the
/// optimiser should safely do, and is deliberately capped by the weakest part
/// of the machine. A laptop with a huge GPU is still a beast even though the
/// tool would never push the top tier on it.
/// </summary>
public enum DeviceLevel
{
    VeryLowEnd,
    LowEnd,
    Average,
    AboveAverage,
    HighEnd,
    Excellent,
    Beast,
}

/// <summary>Everything one rung of the ladder needs in order to be drawn and explained.</summary>
public sealed record DeviceLevelInfo(
    DeviceLevel Level,
    string Grade,
    string Name,
    string Blurb,
    int Floor,
    double BarFraction,
    Color Accent);

/// <summary>The ladder itself, and the one question asked of it: which rung is this score on.</summary>
public static class DeviceLevels
{
    /// <summary>
    /// Best first, which is also the order it is drawn in, so the chart reads
    /// top-down from what a machine can be at its best to what it is at its
    /// worst.
    ///
    /// <see cref="DeviceLevelInfo.Floor"/> is the lowest score that still lands
    /// on the rung, so the rungs cover 0–100 without a gap. The floors descend,
    /// which is what lets <see cref="For"/> stop at the first match.
    ///
    /// <see cref="DeviceLevelInfo.BarFraction"/> is how far that rung's bar is
    /// filled. The bars taper as the ladder descends on purpose: the shape of
    /// the chart says "less capable" before a single word is read.
    /// </summary>
    public static IReadOnlyList<DeviceLevelInfo> All { get; } = new[]
    {
        new DeviceLevelInfo(
            DeviceLevel.Beast, "S+", "BEAST / EXTREME",
            "High-end gaming, rendering, heavy workloads",
            Floor: 92, BarFraction: 1.00, Accent: Color.FromRgb(0xA8, 0x55, 0xF7)),

        new DeviceLevelInfo(
            DeviceLevel.Excellent, "S", "EXCELLENT",
            "Powerful gaming and multitasking",
            Floor: 80, BarFraction: 0.88, Accent: Color.FromRgb(0x3B, 0x82, 0xF6)),

        new DeviceLevelInfo(
            DeviceLevel.HighEnd, "A", "HIGH-END",
            "Modern games and demanding applications",
            Floor: 66, BarFraction: 0.76, Accent: Color.FromRgb(0x22, 0xD3, 0xEE)),

        new DeviceLevelInfo(
            DeviceLevel.AboveAverage, "B", "ABOVE AVERAGE",
            "Good gaming and productivity",
            Floor: 50, BarFraction: 0.62, Accent: Color.FromRgb(0x22, 0xC5, 0x5E)),

        new DeviceLevelInfo(
            DeviceLevel.Average, "C", "AVERAGE",
            "Daily tasks and light gaming",
            Floor: 35, BarFraction: 0.48, Accent: Color.FromRgb(0x84, 0xCC, 0x16)),

        new DeviceLevelInfo(
            DeviceLevel.LowEnd, "D", "LOW-END",
            "Basic tasks, browsing, office work",
            Floor: 20, BarFraction: 0.34, Accent: Color.FromRgb(0xEA, 0xB3, 0x08)),

        new DeviceLevelInfo(
            DeviceLevel.VeryLowEnd, "E", "VERY LOW-END",
            "Limited performance, older hardware",
            Floor: 0, BarFraction: 0.20, Accent: Color.FromRgb(0xF9, 0x73, 0x16)),
    };

    /// <summary>
    /// The rung a hardware score lands on. Scores arrive from
    /// <see cref="HardwareAssessment.Score"/>, already clamped to 0–100, and the
    /// bottom rung starts at 0 — so there is always an answer.
    /// </summary>
    public static DeviceLevelInfo For(int score)
        => All.First(level => score >= level.Floor);
}
