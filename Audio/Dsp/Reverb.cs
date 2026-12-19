// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Dsp\Reverb.cs
namespace TyxovTools.Audio.Dsp;

/// <summary>
/// A Schroeder reverb: four parallel feedback combs build the dense, decaying tail,
/// then a short chain of all-pass sections smears it so it stops sounding like the
/// handful of discrete echoes it really is. A damping low-pass keeps the top from
/// ringing metallically. This is the engine under the cave voice, where the aim is a
/// long, echoey space rather than a believable room.
/// </summary>
internal sealed class SchroederReverb
{
    // Classic Freeverb-style prime-ish delays, in milliseconds.
    private static readonly int[] CombDelaysMs = { 29, 37, 41, 43 };
    private static readonly int[] AllPassDelaysMs = { 5, 1 };

    private readonly CombFilter[] _combs;
    private readonly AllPassFilter[] _allPasses;
    private readonly Biquad _damping;

    public SchroederReverb(int sampleRate, float feedback)
    {
        _combs = new CombFilter[CombDelaysMs.Length];
        for (int i = 0; i < CombDelaysMs.Length; i++)
            _combs[i] = new CombFilter(CombDelaysMs[i] * sampleRate / 1000, feedback);

        _allPasses = new AllPassFilter[AllPassDelaysMs.Length];
        for (int i = 0; i < AllPassDelaysMs.Length; i++)
            _allPasses[i] = new AllPassFilter(AllPassDelaysMs[i] * sampleRate / 1000, 0.5f);

        _damping = Biquad.LowPass(sampleRate, 6000f, 0.7071f);
    }

    public float Process(float input)
    {
        float accumulator = 0f;
        foreach (var comb in _combs)
            accumulator += comb.Process(input);
        accumulator /= _combs.Length;

        accumulator = _damping.Process(accumulator);
        foreach (var allPass in _allPasses)
            accumulator = allPass.Process(accumulator);

        return accumulator;
    }

    public void Clear()
    {
        foreach (var comb in _combs) comb.Clear();
        foreach (var allPass in _allPasses) allPass.Clear();
        _damping.Reset();
    }
}
