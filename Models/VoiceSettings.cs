namespace TyxovTools.Models;

/// <summary>
/// Preferences for the voice changer, persisted inside the shared settings
/// file. A desktop app cannot invent a microphone, so the processed voice is
/// played into a virtual cable the game then picks up as its mic input.
/// </summary>
public sealed class VoiceSettings
{
    /// <summary>Master switch: route the mic through the effect chain.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// How the processed voice reaches the game: "Cable" plays it into a virtual
    /// cable the game reads as its mic, "Direct" plays it out of the speakers so the
    /// game's own microphone hears it again.
    /// </summary>
    public string Mode { get; set; } = "Cable";

    /// <summary>Capture device id, or empty for the system default.</summary>
    public string MicrophoneId { get; set; } = "";

    /// <summary>Render device id the processed voice is played into.</summary>
    public string OutputId { get; set; } = "";

    /// <summary>Selected effect, stored by name so the list can grow.</summary>
    public string Effect { get; set; } = "Normal";

    /// <summary>Pitch in semitones, -12 to +12. Presets jump it, then it is free.</summary>
    public double Pitch { get; set; } = 0;

    /// <summary>How much of the processed signal is mixed in, 0–100%.</summary>
    public double Amount { get; set; } = 70;

    /// <summary>Microphone gain before the effect, 0–200%.</summary>
    public double Gain { get; set; } = 100;

    /// <summary>Monitor the processed voice on the default output.</summary>
    public bool HearMyself { get; set; } = false;

    /// <summary>Silence the input below the threshold.</summary>
    public bool NoiseGate { get; set; } = false;

    /// <summary>Noise-gate threshold in dB, -60 to -20.</summary>
    public double GateThreshold { get; set; } = -45;

    public VoiceSettings Copy() => (VoiceSettings)MemberwiseClone();

    /// <summary>Returns a copy with every value inside the range the deck allows.</summary>
    public VoiceSettings Normalized()
    {
        var copy = Copy();

        copy.Pitch         = Math.Clamp(copy.Pitch, -12, 12);
        copy.Amount        = Math.Clamp(copy.Amount, 0, 100);
        copy.Gain          = Math.Clamp(copy.Gain, 0, 200);
        copy.GateThreshold = Math.Clamp(copy.GateThreshold, -60, -20);

        if (string.IsNullOrWhiteSpace(copy.Effect))
            copy.Effect = "Normal";

        // Only two modes exist. Direct mode plays the voice out of the speakers, so
        // monitoring it would double the sound — it is forced off rather than trusted.
        copy.Mode = string.Equals(copy.Mode, "Direct", StringComparison.OrdinalIgnoreCase) ? "Direct" : "Cable";
        if (copy.Mode == "Direct")
            copy.HearMyself = false;

        return copy;
    }
}
