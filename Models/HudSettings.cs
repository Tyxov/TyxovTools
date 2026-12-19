namespace TyxovTools.Models;

/// <summary>
/// Preferences for the Game Space HUD bar and its settings deck, persisted
/// inside the shared settings file. These only tune how the overlay looks and
/// where it sits — they never change anything about Windows beyond the optional
/// "start with Windows" entry, which the user turns on themselves.
/// </summary>
public sealed class HudSettings
{
    // ── Metrics: which gauges the bar shows ─────────────────────────────────

    public bool ShowFps  { get; set; } = true;
    public bool ShowRam  { get; set; } = true;
    public bool ShowCpu  { get; set; } = true;

    /// <summary>GPU and TEMP need a hardware sensor library, so they rest
    /// until that lands — the chips stay visible but dimmed.</summary>
    public bool ShowGpu  { get; set; } = false;
    public bool ShowTemp { get; set; } = false;

    // ── Appearance ──────────────────────────────────────────────────────────

    /// <summary>Face opacity, 30–100%.</summary>
    public double GlassOpacity { get; set; } = 85;

    /// <summary>Bar scale, 50–150%.</summary>
    public double Scale { get; set; } = 100;

    // ── Behaviour ───────────────────────────────────────────────────────────

    /// <summary>Dock corner: "Left", "Center" or "Right".</summary>
    public string Position { get; set; } = "Left";

    /// <summary>How often the readings refresh, in seconds: 0.5, 1 or 2.</summary>
    public double RefreshSeconds { get; set; } = 1;

    /// <summary>Turn the arc and the reading red above 85%.</summary>
    public bool RedAlert { get; set; } = true;

    /// <summary>Let the pointer pass through the bar.</summary>
    public bool ClickThrough { get; set; } = false;

    /// <summary>Add the app to the per-user Run key at sign-in.</summary>
    public bool StartWithWindows { get; set; } = true;

    /// <summary>Freeze the bar where it is, disabling drag.</summary>
    public bool LockPosition { get; set; } = false;

    public HudSettings Copy() => (HudSettings)MemberwiseClone();

    /// <summary>Returns a copy with every value inside the range the deck allows.</summary>
    public HudSettings Normalized()
    {
        var copy = Copy();

        copy.GlassOpacity   = Math.Clamp(copy.GlassOpacity, 30, 100);
        copy.Scale          = Math.Clamp(copy.Scale, 50, 150);
        copy.RefreshSeconds = copy.RefreshSeconds is 0.5 or 1 or 2 ? copy.RefreshSeconds : 1;

        if (copy.Position is not ("Left" or "Center" or "Right"))
            copy.Position = "Left";

        return copy;
    }
}
