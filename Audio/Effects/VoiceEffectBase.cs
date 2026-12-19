// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Effects\VoiceEffectBase.cs
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TyxovTools.Audio.Effects;

/// <summary>
/// The common machinery every voice shares, so an effect only has to describe the one
/// sample-by-sample transformation that makes it itself.
///
/// Two jobs are handled here rather than repeated fifteen times:
///
///   - Pitch. The pitch offset is the voice's identity (a man is lower, a chipmunk is
///     higher), so it is applied on the way in, ahead of the effect's own colouring.
///     The FFT pitch shifter is expensive, so it is only ever built the first time a
///     real shift is asked for; a voice that never pitches (Normal, Robot) never pays
///     for it, and the offset setter smooths the cost away entirely when it is zero.
///
///   - Amount. The dry/wet blend lives here because the deck's Amount slider is the
///     same control for every voice. The blend coefficient glides instead of jumping,
///     so dragging the slider never clicks. Pitch is deliberately outside the blend:
///     a pitch is part of what makes the voice that voice, not a mix-in.
///
/// The <see cref="Read"/> path allocates nothing and touches no UI state, so it is safe
/// to run on the audio thread.
/// </summary>
internal abstract class VoiceEffectBase : IVoiceEffect
{
    private const float MinPitchSemitones = -12f;
    private const float MaxPitchSemitones = 12f;
    private const float PitchEngageThreshold = 0.05f;
    private const float BlendSmoothing = 0.002f;

    private readonly ISampleProvider? _source;
    private SmbPitchShiftingSampleProvider? _pitch;
    private float _amount = 100f;
    private float _pitchSemitones;
    private float _blend;
    private bool _blendInitialized;

    protected VoiceEffectBase(ISampleProvider? source)
    {
        _source = source;
        Format = source?.WaveFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
    }

    /// <summary>The format this effect reads and produces.</summary>
    public WaveFormat WaveFormat => Format;

    /// <summary>The stream format, for subclasses that build filters in their constructor.</summary>
    protected WaveFormat Format { get; }

    protected int SampleRate => Format.SampleRate;

    public abstract string Name { get; }

    public float Amount
    {
        get => _amount;
        set => _amount = Math.Clamp(value, 0f, 100f);
    }

    public float PitchSemitones
    {
        get => _pitchSemitones;
        set
        {
            float clamped = Math.Clamp(value, MinPitchSemitones, MaxPitchSemitones);
            _pitchSemitones = clamped;

            // A descriptor built without a stream (the catalogue's Create(name) overload)
            // records the pitch but has nothing to shift yet.
            if (_source is null) return;

            if (MathF.Abs(clamped) < PitchEngageThreshold)
            {
                // Back to unity: keep any existing shifter alive but transparent, so
                // toggling along the slider never rebuilds the chain mid-stream.
                if (_pitch is not null) _pitch.PitchFactor = 1f;
                return;
            }

            PitchShifter.PitchFactor = (float)Math.Pow(2.0, clamped / 12.0);
        }
    }

    private SmbPitchShiftingSampleProvider PitchShifter =>
        _pitch ??= new SmbPitchShiftingSampleProvider(_source!);

    public int Read(float[] buffer, int offset, int count)
    {
        // An effect created without a source (the catalogue's parameterless factory) is
        // a descriptor only — reading it yields silence rather than throwing.
        if (_source is null) return 0;

        // Build the shifter lazily; when it exists the input runs through it, which is
        // also the "dry" every voice blends against.
        ISampleProvider input = _pitch ?? _source;
        int read = input.Read(buffer, offset, count);
        if (read <= 0) return read;

        float target = _amount * 0.01f;
        if (!_blendInitialized)
        {
            _blend = target;
            _blendInitialized = true;
        }

        float blend = _blend;
        for (int i = 0; i < read; i++)
        {
            int index = offset + i;
            float dry = buffer[index];
            float wet = ProcessSample(dry);
            blend += (target - blend) * BlendSmoothing;
            buffer[index] = dry + (wet - dry) * blend;
        }

        _blend = blend;
        return read;
    }

    /// <summary>
    /// Turns one input sample into the voice's processed output. Implementations keep
    /// whatever state they need (filters, delay lines, oscillator phase) in fields and
    /// must not allocate or touch UI state.
    /// </summary>
    protected abstract float ProcessSample(float input);
}
