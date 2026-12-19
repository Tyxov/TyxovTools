// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\EffectCatalog.cs
using NAudio.Wave;
using TyxovTools.Audio.Effects;

namespace TyxovTools.Audio;

/// <summary>
/// The single source of truth for which voices exist, what they are called, and the
/// pitch each one is built around. The UI lists the names, seeds its pitch slider from
/// <see cref="PresetPitch"/> the moment a voice is chosen, and asks <see cref="Create"/>
/// for a live object to drive — so no part of the app has to hard-code a voice or know
/// how any of them work.
/// </summary>
public static class EffectCatalog
{
    /// <summary>Every voice, in the order the deck should show them.</summary>
    private static readonly string[] Ordered =
    {
        "Normal",
        "Man",
        "Girl",
        "Old man",
        "Old woman",
        "Baby",
        "Deep",
        "Chipmunk",
        "Robot",
        "Alien",
        "Demon",
        "Echo",
        "Cave",
        "Radio",
        "Megaphone",
    };

    /// <summary>All fifteen voice names, in presentation order.</summary>
    public static IReadOnlyList<string> Names { get; } = Array.AsReadOnly(Ordered);

    /// <summary>
    /// The pitch, in semitones, that a voice is designed around. Selecting a voice in
    /// the deck sets the slider to this value, after which the slider is free to move.
    /// Voices whose character is not pitch-based return zero.
    /// </summary>
    public static float PresetPitch(string name) => name switch
    {
        "Man" => -3f,
        "Girl" => 4f,
        "Old man" => -2f,
        "Old woman" => 2f,
        "Baby" => 9f,
        "Deep" => -5f,
        "Chipmunk" => 6f,
        "Robot" => -1f,
        "Alien" => 3f,
        "Demon" => -8f,
        _ => 0f,
    };

    /// <summary>
    /// Builds a voice that is not connected to any audio yet — useful for reading a
    /// voice's name and starting pitch, but it produces silence until it is wired into
    /// a stream. An unrecognised or empty name yields the reference "Normal" voice so
    /// the deck always has something it can hold.
    /// </summary>
    public static IVoiceEffect Create(string name) => Create(name, null);

    /// <summary>
    /// Builds a voice reading from <paramref name="source"/>, ready to drop into the
    /// pipeline, with its <see cref="IVoiceEffect.PitchSemitones"/> already set to the
    /// voice's <see cref="PresetPitch"/> so it sounds like itself even before the deck
    /// pushes its own values across.
    /// </summary>
    public static IVoiceEffect Create(string name, ISampleProvider? source)
    {
        if (string.IsNullOrWhiteSpace(name))
            name = "Normal";

        IVoiceEffect effect = name switch
        {
            "Man" => new ManEffect(source),
            "Girl" => new GirlEffect(source),
            "Old man" => new OldManEffect(source),
            "Old woman" => new OldWomanEffect(source),
            "Baby" => new BabyEffect(source),
            "Deep" => new DeepEffect(source),
            "Chipmunk" => new ChipmunkEffect(source),
            "Robot" => new RobotEffect(source),
            "Alien" => new AlienEffect(source),
            "Demon" => new DemonEffect(source),
            "Echo" => new EchoEffect(source),
            "Cave" => new CaveEffect(source),
            "Radio" => new RadioEffect(source),
            "Megaphone" => new MegaphoneEffect(source),
            _ => new NormalEffect(source),
        };

        effect.PitchSemitones = PresetPitch(name);
        return effect;
    }
}
