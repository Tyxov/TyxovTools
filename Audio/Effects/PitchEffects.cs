// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Effects\PitchEffects.cs
using NAudio.Wave;
using TyxovTools.Audio.Dsp;

namespace TyxovTools.Audio.Effects;

/// <summary>
/// The reference voice: no pitch, no colour. It exists so "off" is an explicit choice
/// in the same list as every other voice rather than a separate switch, and so the
/// chain always has something valid to hold.
/// </summary>
internal sealed class NormalEffect : VoiceEffectBase
{
    public NormalEffect(ISampleProvider? source) : base(source) { }

    public override string Name => "Normal";

    protected override float ProcessSample(float input) => input;
}

/// <summary>
/// A lower, chestier voice. The pitch engine drops it three semitones into a male
/// register; the low shelf then adds the weight a larger chest gives, and the gentle
/// treble trim stands in for the formant shift the shift engine cannot do — a bigger
/// vocal tract sounds darker as well as lower.
/// </summary>
internal sealed class ManEffect : VoiceEffectBase
{
    private readonly Biquad _body;
    private readonly Biquad _warmth;

    public ManEffect(ISampleProvider? source) : base(source)
    {
        _body = Biquad.LowShelf(SampleRate, 150f, 3f);
        _warmth = Biquad.HighShelf(SampleRate, 3200f, -3f);
    }

    public override string Name => "Man";

    protected override float ProcessSample(float input) => _warmth.Process(_body.Process(input));
}

/// <summary>
/// A brighter, higher voice. Four semitones up lifts it clear of the male register,
/// the 4 kHz shelf adds the air a smaller vocal tract produces, and a mild low shelf
/// cut removes the chest the voice no longer has.
/// </summary>
internal sealed class GirlEffect : VoiceEffectBase
{
    private readonly Biquad _thin;
    private readonly Biquad _bright;

    public GirlEffect(ISampleProvider? source) : base(source)
    {
        _thin = Biquad.LowShelf(SampleRate, 220f, -4f);
        _bright = Biquad.HighShelf(SampleRate, 4000f, 2f);
    }

    public override string Name => "Girl";

    protected override float ProcessSample(float input) => _bright.Process(_thin.Process(input));
}

/// <summary>
/// A small, bright infant voice. Nine semitones up does most of the work; a high-pass
/// removes the deep body a baby simply does not have, a 6 Hz vibrato at a fifth of a
/// semitone keeps the cry unsteady, and a 5 kHz shelf adds the airy top that sells the
/// size of the head behind it.
/// </summary>
internal sealed class BabyEffect : VoiceEffectBase
{
    private readonly Biquad _thin;
    private readonly Biquad _bright;
    private readonly Vibrato _cry;

    public BabyEffect(ISampleProvider? source) : base(source)
    {
        _thin = Biquad.HighPass(SampleRate, 300f, 0.7071f);
        _bright = Biquad.HighShelf(SampleRate, 5000f, 3f);
        _cry = new Vibrato(SampleRate, 6f, 3f, 0.31f);
    }

    public override string Name => "Baby";

    protected override float ProcessSample(float input) =>
        _bright.Process(_cry.Process(_thin.Process(input)));
}

/// <summary>
/// A huge, reverberant bass. The voice is simply dropped five semitones — the size
/// comes entirely from the pitch, so nothing else is added that would fight it.
/// It is the deliberate opposite of the chipmunk.
/// </summary>
internal sealed class DeepEffect : VoiceEffectBase
{
    public DeepEffect(ISampleProvider? source) : base(source) { }

    public override string Name => "Deep";

    protected override float ProcessSample(float input) => input;
}

/// <summary>
/// The classic squeaky cartoon voice, six semitones up. As with "Deep", the pitch is
/// the whole character, so the voice is left otherwise untouched.
/// </summary>
internal sealed class ChipmunkEffect : VoiceEffectBase
{
    public ChipmunkEffect(ISampleProvider? source) : base(source) { }

    public override string Name => "Chipmunk";

    protected override float ProcessSample(float input) => input;
}
