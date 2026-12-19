// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Dsp\Delay.cs
namespace TyxovTools.Audio.Dsp;

/// <summary>
/// A fixed-size circular buffer of samples with both integer and fractional reads.
/// Almost every time-based block in the box — the echo, the reverb's comb and
/// all-pass sections, the vibrato's warble — is really just "give me what I played
/// N samples ago", so this is the one primitive they are all built from. Nothing is
/// allocated once constructed: the buffer is sized for the longest delay the block
/// will ever ask for and reused forever.
/// </summary>
internal sealed class DelayLine
{
    private readonly float[] _buffer;
    private int _write;

    public DelayLine(int maxSamples)
    {
        _buffer = new float[Math.Max(2, maxSamples)];
    }

    public int Capacity => _buffer.Length;

    /// <summary>Pushes one sample in and advances the write head.</summary>
    public void Write(float sample)
    {
        _buffer[_write] = sample;
        _write++;
        if (_write >= _buffer.Length) _write = 0;
    }

    /// <summary>The sample written <paramref name="delaySamples"/> steps ago (1 = the previous sample).</summary>
    public float Read(int delaySamples)
    {
        int index = _write - delaySamples;
        if (index < 0) index += _buffer.Length;
        return _buffer[index];
    }

    /// <summary>Fractional read with linear interpolation, used for the pitch-modulating vibrato.</summary>
    public float ReadInterpolated(float delaySamples)
    {
        if (delaySamples < 1f) delaySamples = 1f;
        int whole = (int)delaySamples;
        float frac = delaySamples - whole;
        float a = Read(whole);
        float b = Read(whole + 1);
        return a + (b - a) * frac;
    }

    public void Clear() => Array.Clear(_buffer, 0, _buffer.Length);
}

/// <summary>
/// A feedback comb: one delay line whose output is fed back into its own input.
/// It is the building block of both the echo and the reverb — stacked at slightly
/// different delays, combs turn a single impulse into the dense, slowly decaying
/// tail that reads as a room.
/// </summary>
internal sealed class CombFilter
{
    private readonly DelayLine _delay;

    public CombFilter(int delaySamples, float feedback)
    {
        _delay = new DelayLine(delaySamples + 1);
        DelaySamples = delaySamples;
        Feedback = feedback;
    }

    public int DelaySamples { get; set; }

    public float Feedback { get; set; }

    public float Process(float input)
    {
        float delayed = _delay.Read(DelaySamples);
        _delay.Write(input + delayed * Feedback);
        return delayed;
    }

    public void Clear() => _delay.Clear();
}

/// <summary>
/// A Schroeder all-pass: it lets every frequency through at the same magnitude but
/// scrambles their phases through a small delay. A reverb pairs a few of these
/// after the combs to smear the tail into something smooth instead of a set of
/// discrete echoes you could count.
/// </summary>
internal sealed class AllPassFilter
{
    private readonly DelayLine _delay;

    public AllPassFilter(int delaySamples, float feedback)
    {
        _delay = new DelayLine(delaySamples + 1);
        DelaySamples = delaySamples;
        Feedback = feedback;
    }

    public int DelaySamples { get; set; }

    public float Feedback { get; set; }

    public float Process(float input)
    {
        float delayed = _delay.Read(DelaySamples);
        float v = input + delayed * Feedback;
        _delay.Write(v);
        return delayed - v * Feedback;
    }

    public void Clear() => _delay.Clear();
}
