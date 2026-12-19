// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Effects\SpaceEffects.cs
using NAudio.Wave;
using TyxovTools.Audio.Dsp;

namespace TyxovTools.Audio.Effects;

/// <summary>
/// A single, clear repeat. A short feedback comb keeps a copy of the voice returning
/// after a fraction of a second, and the smudged repeat is mixed back under the
/// original so it reads as an echo rather than a second speaker.
/// </summary>
internal sealed class EchoEffect : VoiceEffectBase
{
    private readonly CombFilter _comb;

    public EchoEffect(ISampleProvider? source) : base(source)
    {
        _comb = new CombFilter((int)(0.28f * SampleRate), 0.4f);
    }

    public override string Name => "Echo";

    protected override float ProcessSample(float input)
    {
        float repeat = _comb.Process(input);
        return input * 0.7f + repeat * 0.7f;
    }
}

/// <summary>
/// A long, reverberant space. A Schroeder reverb turns the voice into a dense,
/// slowly-decaying tail, so speech sounds like it is filling a cave rather than a
/// room. The dry signal is kept well under the tail to keep the size obvious.
/// </summary>
internal sealed class CaveEffect : VoiceEffectBase
{
    private readonly SchroederReverb _reverb;

    public CaveEffect(ISampleProvider? source) : base(source)
    {
        _reverb = new SchroederReverb(SampleRate, 0.93f);
    }

    public override string Name => "Cave";

    protected override float ProcessSample(float input) =>
        input * 0.35f + _reverb.Process(input) * 0.95f;
}

/// <summary>
/// A voice coming down a radio link. The signal is squeezed into the narrow telephone
/// band, given a little presence boost and driven into a soft clip so it sounds
/// transmitted and slightly overdriven rather than clean.
/// </summary>
internal sealed class RadioEffect : VoiceEffectBase
{
    private readonly Biquad _highPass;
    private readonly Biquad _lowPass;
    private readonly Biquad _presence;

    public RadioEffect(ISampleProvider? source) : base(source)
    {
        _highPass = Biquad.HighPass(SampleRate, 400f, 0.7071f);
        _lowPass = Biquad.LowPass(SampleRate, 3400f, 0.7071f);
        _presence = Biquad.Peaking(SampleRate, 1500f, 1.0f, 6f);
    }

    public override string Name => "Radio";

    protected override float ProcessSample(float input)
    {
        float sample = _highPass.Process(input);
        sample = _lowPass.Process(sample);
        sample = _presence.Process(sample);
        return Saturation.Soft(sample * 2.2f) * 0.85f;
    }
}

/// <summary>
/// The public-address bullhorn. A narrower band than the radio plus a strong resonant
/// peak around the horn's honk, driven hard into a soft clip, produces the compressed,
/// shouty quality of a megaphone.
/// </summary>
internal sealed class MegaphoneEffect : VoiceEffectBase
{
    private readonly Biquad _highPass;
    private readonly Biquad _lowPass;
    private readonly Biquad _honk;

    public MegaphoneEffect(ISampleProvider? source) : base(source)
    {
        _highPass = Biquad.HighPass(SampleRate, 500f, 0.9f);
        _lowPass = Biquad.LowPass(SampleRate, 4000f, 0.9f);
        _honk = Biquad.Peaking(SampleRate, 1200f, 2.5f, 9f);
    }

    public override string Name => "Megaphone";

    protected override float ProcessSample(float input)
    {
        float sample = _highPass.Process(input);
        sample = _lowPass.Process(sample);
        sample = _honk.Process(sample);
        return Saturation.Hard(sample * 3.4f, 0.85f) * 0.9f;
    }
}
