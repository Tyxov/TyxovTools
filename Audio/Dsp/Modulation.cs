// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Dsp\Modulation.cs
namespace TyxovTools.Audio.Dsp;

/// <summary>
/// Multiplies the signal by a sine carrier running at an audio-rate frequency. When
/// the carrier sits inside the voice band (tens to hundreds of hertz) the sum and
/// difference tones it creates are what make the metallic, robotic timbre — the
/// sidebands are heard, not the carrier itself. That is the whole trick behind both
/// the robot and the alien voices.
/// </summary>
internal sealed class RingModulator
{
    private const float TwoPi = (float)(System.Math.PI * 2.0);

    private readonly int _sampleRate;
    private float _frequency;
    private float _increment;
    private float _phase;

    public RingModulator(int sampleRate, float frequency)
    {
        _sampleRate = sampleRate;
        Frequency = frequency;
    }

    /// <summary>Carrier frequency in hertz. Changing it re-derives the phase step.</summary>
    public float Frequency
    {
        get => _frequency;
        set
        {
            _frequency = value;
            _increment = TwoPi * value / _sampleRate;
        }
    }

    public float Process(float input)
    {
        float output = input * MathF.Cos(_phase);
        _phase += _increment;
        if (_phase >= TwoPi) _phase -= TwoPi;
        return output;
    }
}

/// <summary>
/// A slow amplitude wobble. Kept separate from the vibrato because the ageing voices
/// want the volume to breathe without the pitch wandering: a shallow tremolo reads
/// as an unsteady, older voice, while a deep one is the pulse behind the demon growl.
/// </summary>
internal sealed class Tremolo
{
    private const float TwoPi = (float)(System.Math.PI * 2.0);

    private readonly float _increment;
    private float _phase;

    public Tremolo(int sampleRate, float rateHz, float depth)
    {
        _increment = TwoPi * rateHz / sampleRate;
        Depth = depth;
    }

    /// <summary>How far the modulation dips the level, 0 (none) to 1 (full).</summary>
    public float Depth { get; set; }

    public float Process(float input)
    {
        float modulation = 1f - Depth * (1f - MathF.Cos(_phase)) * 0.5f;
        _phase += _increment;
        if (_phase >= TwoPi) _phase -= TwoPi;
        return input * modulation;
    }
}

/// <summary>
/// A gentle pitch wobble built by reading a delay line at a slowly moving position.
/// Sweeping the read point ahead of and behind the write point is the same as
/// momentarily speeding the tape up and down — the warble of an old recording, used
/// to keep the alien and ageing voices from sitting perfectly still.
/// </summary>
internal sealed class Vibrato
{
    private const float TwoPi = (float)(System.Math.PI * 2.0);

    private readonly DelayLine _delay;
    private readonly float _increment;
    private readonly float _centerSamples;
    private readonly float _depthSamples;
    private float _phase;

    public Vibrato(int sampleRate, float rateHz, float centerMs, float depthMs)
    {
        _centerSamples = centerMs * sampleRate / 1000f;
        _depthSamples = depthMs * sampleRate / 1000f;
        _increment = TwoPi * rateHz / sampleRate;
        _delay = new DelayLine((int)(_centerSamples + _depthSamples) + 2);
    }

    public float Process(float input)
    {
        _delay.Write(input);
        float delay = _centerSamples + MathF.Sin(_phase) * _depthSamples;
        _phase += _increment;
        if (_phase >= TwoPi) _phase -= TwoPi;
        return _delay.ReadInterpolated(delay);
    }
}
