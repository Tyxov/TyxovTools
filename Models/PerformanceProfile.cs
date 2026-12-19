namespace TyxovTools.Models;

/// <summary>
/// The five optimisation tiers the Game Space can target. The tier is a
/// *description of the machine*, not a preset of magic tweaks: each one decides
/// which Windows settings are worth touching and which are better left alone.
/// The safest tier that still helps is always the right one — a 4 GB laptop is
/// not given the same set as a gaming desktop, and nothing here pretends to make
/// a slow machine fast.
/// </summary>
public enum PerformanceProfile
{
    /// <summary>Keep the machine alive: power saving, trim the background, touch nothing else.</summary>
    VeryLowEnd,

    /// <summary>Close the avoidable background load so a modest machine has headroom.</summary>
    LowEnd,

    /// <summary>Ordinary machine: performance where it is free, everyday behaviour untouched.</summary>
    Balanced,

    /// <summary>Favour the game: scheduling, power and capture settings move aside.</summary>
    Performance,

    /// <summary>Everything Windows supports on this hardware — never beyond what Windows supports.</summary>
    Maximum,
}

/// <summary>Display metadata for one tier. Kept beside the enum so the tiers cannot drift apart.</summary>
public sealed record PerformanceProfileInfo(
    PerformanceProfile Profile,
    string Name,
    string Headline,
    string Detail);

/// <summary>The tier catalogue, in escalating order.</summary>
public static class PerformanceProfiles
{
    public static IReadOnlyList<PerformanceProfileInfo> All { get; } = new[]
    {
        new PerformanceProfileInfo(
            PerformanceProfile.VeryLowEnd,
            "Very low-end",
            "Conserve resources",
            "For machines with 4 GB of memory, two cores or a mechanical system drive. " +
            "Power saving, an aggressive trim of what starts with Windows, and no " +
            "compromise of essential Windows components."),

        new PerformanceProfileInfo(
            PerformanceProfile.LowEnd,
            "Low-end",
            "Close the background load",
            "For older laptops and desktops with integrated graphics and 4–8 GB of memory. " +
            "Trims what starts with Windows and pauses optional services so the machine " +
            "is not fighting the game for CPU, memory and disk."),

        new PerformanceProfileInfo(
            PerformanceProfile.Balanced,
            "Balanced",
            "Performance where it is free",
            "For everyday machines. Keeps Windows exactly as it is and only changes " +
            "settings that cost nothing to change back, so the desktop still feels normal " +
            "when you are not playing."),

        new PerformanceProfileInfo(
            PerformanceProfile.Performance,
            "Performance",
            "Favour the game",
            "For a discrete GPU with 8 GB or more of memory. Moves power, capture and " +
            "background settings aside for the duration of the session and restores them " +
            "when you say so."),

        new PerformanceProfileInfo(
            PerformanceProfile.Maximum,
            "Maximum",
            "Everything Windows supports here",
            "Applies every setting this tool considers safe on the detected hardware. " +
            "Never overclocking, never voltage changes, never disabled security features — " +
            "just the full set of supported Windows switches."),
    };

    public static PerformanceProfileInfo For(PerformanceProfile profile)
        => All.First(p => p.Profile == profile);

    public static string NameOf(PerformanceProfile profile) => For(profile).Name;

    /// <summary>Parses a stored profile name, falling back to <see cref="PerformanceProfile.Balanced"/>.</summary>
    public static PerformanceProfile Parse(string? stored)
        => Enum.TryParse<PerformanceProfile>(stored, ignoreCase: true, out var profile)
           && Enum.IsDefined(profile)
            ? profile
            : PerformanceProfile.Balanced;
}
