// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Effects\CharacterEffects.cs
using NAudio.Wave;
using TyxovTools.Audio.Dsp;

namespace TyxovTools.Audio.Effects;

/// <summary>
/// An older, frailer male voice. Two semitones down does the bulk of the ageing, but
/// the age itself is the unsteadiness: a slow amplitude waver, a faster tiny pitch
/// flutter and a little breath noise over a gentle low-pass. The vibrato depth is the
/// 0.3 semitones the voice needs, converted to the delay swing that produces it.
/// </summary>
internal sealed class OldManEffect : VoiceEffectBase
{
    private readonly Tremolo _waver;
    private readonly Vibrato _flutter;
    private readonly Biquad _muffle;

    public OldManEffect(ISampleProvider? source) : base(source)
    {
        _waver = new Tremolo(SampleRate, 5f, 0.15f);
        _flutter = new Vibrato(SampleRate, 4.5f, 3f, 0.62f);
        _muffle = Biquad.LowPass(SampleRate, 5000f, 0.7071f);
    }

    public override string Name => "Old man";

    protected override float ProcessSample(float input) =>
        _waver.Process(_flutter.Process(_muffle.Process(input))) + Noise.At(-40f);
}

/// <summary>
/// An older female voice, the counterpart to "Old man": the same recipe a little
/// higher and a touch faster, with a slightly drier breath so the two never sound like
/// the same person with the pitch moved.
/// </summary>
internal sealed class OldWomanEffect : VoiceEffectBase
{
    private readonly Tremolo _waver;
    private readonly Vibrato _flutter;
    private readonly Biquad _muffle;

    public OldWomanEffect(ISampleProvider? source) : base(source)
    {
        _waver = new Tremolo(SampleRate, 5.5f, 0.12f);
        _flutter = new Vibrato(SampleRate, 5f, 3f, 0.75f);
        _muffle = Biquad.LowPass(SampleRate, 6000f, 0.7071f);
    }

    public override string Name => "Old woman";

    protected override float ProcessSample(float input) =>
        _waver.Process(_flutter.Process(_muffle.Process(input))) + Noise.At(-42f);
}

/// <summary>
/// The mechanical voice. Ring modulation by a 50 Hz sine carrier creates metallic
/// sidebands either side of the speech; mixing the ring output level with the dry
/// signal leaves enough of the original behind that the words stay intelligible while
/// the tone reads as a machine. The voice sits one semitone down.
/// </summary>
internal sealed class RobotEffect : VoiceEffectBase
{
    private readonly RingModulator _ring;

    public RobotEffect(ISampleProvider? source) : base(source)
    {
        _ring = new RingModulator(SampleRate, 50f);
    }

    public override string Name => "Robot";

    protected override float ProcessSample(float input)
    {
        float ringed = _ring.Process(input);
        return input * 0.5f + ringed * 1.1f;
    }
}

/// <summary>
/// A warbling, non-human voice. Three semitones up plus a 6 Hz vibrato is the whole
/// effect: the pitch makes it not-quite-human and the constant sliding keeps it from
/// ever settling on a note, which is what separates it from the steady robot.
/// </summary>
internal sealed class AlienEffect : VoiceEffectBase
{
    private readonly Vibrato _warble;

    public AlienEffect(ISampleProvider? source) : base(source)
    {
        _warble = new Vibrato(SampleRate, 6f, 3f, 0.78f);
    }

    public override string Name => "Alien";

    protected override float ProcessSample(float input) => _warble.Process(input);
}

/// <summary>
/// A growling, monstrous voice. Eight semitones down supplies the size; a short
/// reverb is all that is added, so the voice sounds like it is standing in a small
/// stone space rather than being processed — anything more would make the words
/// impossible to follow.
/// </summary>
internal sealed class DemonEffect : VoiceEffectBase
{
    private readonly SchroederReverb _room;

    public DemonEffect(ISampleProvider? source) : base(source)
    {
        _room = new SchroederReverb(SampleRate, 0.7f);
    }

    public override string Name => "Demon";

    protected override float ProcessSample(float input) =>
        input * 0.7f + _room.Process(input) * 0.55f;
}

/// <summary>
/// The faint white noise breathed under the ageing voices. It is generated at a level
/// set in dBFS so the spec's "-40 dB" can be read straight off the call.
/// </summary>
internal static class Noise
{
    /// <summary>One sample of white noise at <paramref name="decibels"/> below full scale.</summary>
    public static float At(float decibels) =>
        (Random.Shared.NextSingle() * 2f - 1f) * MathF.Pow(10f, decibels / 20f);
}
