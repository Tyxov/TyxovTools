namespace TyxovTools.Models;

/// <summary>
/// One switch the Gaming Boost can move. Each id maps to a concrete, reversible
/// Windows change in <c>GamingBoostService</c> — there is no action here that
/// "might" work; either the machine supports it and it is applied, or it is
/// reported as unsupported with the reason.
/// </summary>
public enum BoostActionId
{
    /// <summary>Select the power plan that matches the tier (via powercfg).</summary>
    PowerPlan,

    /// <summary>Stop the heavy programs Windows launches at sign-in (via the startup backup store).</summary>
    StartupApps,

    /// <summary>Pause a short, named list of optional services, each restored exactly on revert.</summary>
    OptionalServices,

    /// <summary>Turn Windows Game Mode on (per-user registry, reversible).</summary>
    GameMode,

    /// <summary>Turn off background game capture, which costs GPU time while playing.</summary>
    GameCapture,

    /// <summary>Turn off window transparency, which keeps the compositor cheaper on weak GPUs.</summary>
    VisualEffects,

    /// <summary>Not performed by design: aggressive RAM clearing. Listed so the refusal is visible.</summary>
    StandbyMemory,

    /// <summary>Not performed by design: overclocking or voltage changes.</summary>
    Overclocking,
}

/// <summary>Where one action stands right now, from the user's point of view.</summary>
public enum BoostItemState
{
    /// <summary>Supported here and not applied yet.</summary>
    Ready,

    /// <summary>Applied by Tyxov and reversible from this screen.</summary>
    Applied,

    /// <summary>Not applicable on this machine, or deliberately not performed by this tool.</summary>
    Unsupported,

    /// <summary>Supported, but the change needs Tyxov Tools to run as administrator.</summary>
    NeedsAdministrator,
}

/// <summary>
/// One row of the boost list: what it is, what it will change, whether this
/// machine supports it, and what its state is. Rebuilt from live system state
/// after every apply or revert, so a row can never go stale.
/// </summary>
public sealed class BoostItem
{
    public BoostItem(
        BoostActionId id,
        string title,
        string summary,
        string detail,
        BoostItemState state,
        string stateReason,
        bool isRecommended)
    {
        Id            = id;
        Title         = title;
        Summary       = summary;
        Detail        = detail;
        State         = state;
        StateReason   = stateReason;
        IsRecommended = isRecommended;
    }

    public BoostActionId Id { get; }

    /// <summary>Short name for the row.</summary>
    public string Title { get; }

    /// <summary>One line: what it does.</summary>
    public string Summary { get; }

    /// <summary>The full explanation shown before anything is applied.</summary>
    public string Detail { get; }

    public BoostItemState State { get; }

    /// <summary>Why it is unsupported / blocked / already applied. Empty when it is simply ready.</summary>
    public string StateReason { get; }

    /// <summary>True when <see cref="StateReason"/> has something to show under the row.</summary>
    public bool HasStateReason => StateReason.Length > 0;

    /// <summary>True when the tier currently chosen lists this action as part of its set.</summary>
    public bool IsRecommended { get; }

    public bool IsApplied     => State == BoostItemState.Applied;
    public bool IsReady       => State == BoostItemState.Ready;
    public bool IsUnsupported => State == BoostItemState.Unsupported;
    public bool IsBlocked     => State == BoostItemState.NeedsAdministrator;

    /// <summary>Row state in two or three words, for the state chip.</summary>
    public string StateLabel => State switch
    {
        BoostItemState.Applied            => "Applied",
        BoostItemState.Unsupported        => "Not used here",
        BoostItemState.NeedsAdministrator => "Needs admin",
        _                                 => "Ready",
    };

    /// <summary>True when a change can actually be requested for this row.</summary>
    public bool CanApply => State is BoostItemState.Ready;
}

/// <summary>
/// Which actions each tier actually wants. Balanced deliberately touches almost
/// nothing: on a healthy machine the honest answer is "Windows is fine".
/// </summary>
public static class BoostRecommendations
{
    public static IReadOnlySet<BoostActionId> For(PerformanceProfile profile) => profile switch
    {
        PerformanceProfile.VeryLowEnd => new HashSet<BoostActionId>
        {
            BoostActionId.PowerPlan,
            BoostActionId.StartupApps,
            BoostActionId.OptionalServices,
            BoostActionId.GameMode,
            BoostActionId.GameCapture,
            BoostActionId.VisualEffects,
        },

        PerformanceProfile.LowEnd => new HashSet<BoostActionId>
        {
            BoostActionId.PowerPlan,
            BoostActionId.StartupApps,
            BoostActionId.OptionalServices,
            BoostActionId.GameCapture,
            BoostActionId.VisualEffects,
        },

        PerformanceProfile.Balanced => new HashSet<BoostActionId>
        {
            BoostActionId.PowerPlan,
        },

        PerformanceProfile.Performance => new HashSet<BoostActionId>
        {
            BoostActionId.PowerPlan,
            BoostActionId.StartupApps,
            BoostActionId.GameMode,
            BoostActionId.GameCapture,
        },

        _ => new HashSet<BoostActionId>
        {
            BoostActionId.PowerPlan,
            BoostActionId.StartupApps,
            BoostActionId.OptionalServices,
            BoostActionId.GameMode,
            BoostActionId.GameCapture,
            BoostActionId.VisualEffects,
        },
    };
}
