// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Dsp\Biquad.cs
using NAudio.Dsp;

namespace TyxovTools.Audio.Dsp;

/// <summary>
/// A single second-order IIR section, wrapped around NAudio's RBJ biquad maths so
/// the effects can build a filter in one line and then just pour samples through
/// it. The wrapper earns its keep in two ways the raw filter does not offer: a
/// uniform Process call that reads like every other block in this folder, and a
/// Reset so a filter's history can be cleared when the chain is rebuilt or a lost
/// device comes back, otherwise the old ringing would bleed into the new stream.
/// </summary>
internal sealed class Biquad
{
    private readonly Func<BiQuadFilter> _factory;
    private BiQuadFilter _filter;

    private Biquad(Func<BiQuadFilter> factory)
    {
        _factory = factory;
        _filter = factory();
    }

    public static Biquad LowPass(float sampleRate, float frequency, float q = 0.7071f) =>
        new(() => BiQuadFilter.LowPassFilter(sampleRate, frequency, q));

    public static Biquad HighPass(float sampleRate, float frequency, float q = 0.7071f) =>
        new(() => BiQuadFilter.HighPassFilter(sampleRate, frequency, q));

    public static Biquad BandPass(float sampleRate, float frequency, float q = 0.7071f) =>
        new(() => BiQuadFilter.BandPassFilterConstantSkirtGain(sampleRate, frequency, q));

    public static Biquad LowShelf(float sampleRate, float frequency, float gainDb, float slope = 1f) =>
        new(() => BiQuadFilter.LowShelf(sampleRate, frequency, slope, gainDb));

    public static Biquad HighShelf(float sampleRate, float frequency, float gainDb, float slope = 1f) =>
        new(() => BiQuadFilter.HighShelf(sampleRate, frequency, slope, gainDb));

    public static Biquad Peaking(float sampleRate, float frequency, float q, float gainDb) =>
        new(() => BiQuadFilter.PeakingEQ(sampleRate, frequency, q, gainDb));

    public float Process(float sample) => _filter.Transform(sample);

    public void Reset() => _filter = _factory();
}
