// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Dsp\Pipeline.cs
using NAudio.Wave;

namespace TyxovTools.Audio.Dsp;

/// <summary>
/// Applies a plain linear gain. It sits directly after the microphone so the user's
/// level control acts on the raw input, before any effect can colour or clip it, and
/// so a level change can be heard instantly without rebuilding the chain.
/// </summary>
internal sealed class GainSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;

    public GainSampleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
    }

    /// <summary>Linear gain (1 = unity).</summary>
    public float Gain { get; set; } = 1f;

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        float gain = Gain;

        for (int i = 0; i < read; i++)
            buffer[offset + i] *= gain;

        return read;
    }
}

/// <summary>
/// A simple downward gate: while the signal is louder than the threshold it passes
/// untouched, and once it drops below, a smoothed gain closes it to silence so the
/// room hiss and keyboard clatter between sentences never reach the game. The
/// smoothing avoids the hard on/off click a naive gate would produce. It is always in
/// the chain and simply bypasses when disabled, so toggling it never needs a rebuild.
/// </summary>
internal sealed class NoiseGateSampleProvider : ISampleProvider
{
    private const float EnvelopeRelease = 0.00035f;  // roughly 60 ms — how fast "loud" is forgotten
    private const float OpenSmoothing = 0.01f;       // fast enough to keep the start of a word
    private const float CloseSmoothing = 0.0004f;    // slow, so the tail of a word is not chopped

    private readonly ISampleProvider _source;
    private float _envelope;
    private float _gain;
    private float _thresholdDb = -45f;
    private float _threshold = 0.0056f;

    public NoiseGateSampleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
    }

    /// <summary>When false the gate is transparent and the signal passes unchanged.</summary>
    public bool Enabled { get; set; }

    /// <summary>Level below which the gate closes, in dBFS.</summary>
    public float ThresholdDb
    {
        get => _thresholdDb;
        set
        {
            _thresholdDb = value;
            _threshold = MathF.Pow(10f, value / 20f);
        }
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);

        for (int i = 0; i < read; i++)
        {
            int index = offset + i;
            float sample = buffer[index];

            float magnitude = MathF.Abs(sample);
            if (magnitude > _envelope)
                _envelope = magnitude;
            else
                _envelope += (magnitude - _envelope) * EnvelopeRelease;

            float target = _envelope > _threshold ? 1f : 0f;
            float smoothing = target > _gain ? OpenSmoothing : CloseSmoothing;
            _gain += (target - _gain) * smoothing;

            if (Enabled)
                buffer[index] = sample * _gain;
        }

        return read;
    }
}

/// <summary>
/// A gentle output limiter. In direct mode the processed voice leaves through the
/// speakers and comes straight back in through the microphone, so every pass of the
/// loop can be louder than the last; this keeps the peak near a fixed ceiling so the
/// runaway arrives as a swell rather than as a scream. The gain eases down fast enough
/// to catch a transient and back up slowly, which keeps the loop from pumping.
/// </summary>
internal sealed class SoftLimiterSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly float _ceiling;
    private readonly float _knee;
    private readonly float _attack;
    private readonly float _release;
    private float _gain = 1f;

    /// <summary><paramref name="ceilingDb"/> is the level the output is held to, −3 dBFS by default.</summary>
    public SoftLimiterSampleProvider(ISampleProvider source, float ceilingDb = -3f)
    {
        _source = source;
        WaveFormat = source.WaveFormat;

        _ceiling = MathF.Pow(10f, ceilingDb / 20f);
        _knee = _ceiling * 0.7f;

        float rate = source.WaveFormat.SampleRate;
        _attack  = 1f - MathF.Exp(-1f / (0.0005f * rate));   // 0.5 ms
        _release = 1f - MathF.Exp(-1f / (0.080f * rate));    // 80 ms
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);

        for (int i = 0; i < read; i++)
        {
            int index = offset + i;
            float sample = buffer[index];
            float magnitude = MathF.Abs(sample);

            float target = magnitude > _knee ? _ceiling / magnitude : 1f;
            float smoothing = target < _gain ? _attack : _release;
            _gain += (target - _gain) * smoothing;

            buffer[index] = sample * _gain;
        }

        return read;
    }
}

/// <summary>
/// A switchable silence. The feedback guard flips <see cref="Muted"/> to stop the
/// output for a moment without tearing the chain down, so the devices stay open and
/// the sound can simply resume.
/// </summary>
internal sealed class MuteSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;

    public MuteSampleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
    }

    /// <summary>When true the output is silent; the input is still drained so nothing stalls.</summary>
    public volatile bool Muted;

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);

        if (Muted)
            Array.Clear(buffer, offset, read);

        return read;
    }
}

/// <summary>
/// Listens for the signature of a feedback loop: the microphone level climbing its
/// way past −10 dBFS and staying there. In direct mode the speakers are the microphone's
/// input, so a level that keeps rising while the output plays means the two are feeding
/// each other. When that pattern holds for a second the detector fires once and stops
/// looking until it is reset, which lets the service mute the output and say why.
///
/// All of the arithmetic runs on the audio thread; only the fire is handed back.
/// </summary>
internal sealed class FeedbackDetectorSampleProvider : ISampleProvider
{
    private const float TriggerDb = -10f;
    private const float RunawaySeconds = 1.0f;
    private const float BlockSeconds = 0.05f;

    private readonly ISampleProvider _source;
    private readonly float _threshold;
    private readonly float _risingFloor;
    private readonly int _blockSamples;
    private readonly float _slowRise;
    private readonly float _slowFall;
    private readonly float[] _history;      // one second of slow envelopes, read a lap later
    private readonly object _sync = new();

    private float _slow;
    private float _sum;
    private int _frame;
    private int _historyIndex;
    private long _runaway;                  // consecutive samples above threshold and not falling
    private bool _armed = true;

    public FeedbackDetectorSampleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = source.WaveFormat;

        _threshold = MathF.Pow(10f, TriggerDb / 20f);
        _risingFloor = _threshold * 0.98f;

        _blockSamples = Math.Max(1, (int)(source.WaveFormat.SampleRate * BlockSeconds));
        _history = new float[Math.Max(1, (int)(RunawaySeconds / BlockSeconds))];

        _slowRise = 0.25f;
        _slowFall = 0.02f;
    }

    /// <summary>Raised on the audio thread the moment a runaway level is confirmed.</summary>
    public event Action? FeedbackDetected;

    public WaveFormat WaveFormat { get; }

    /// <summary>Clears the evidence so the guard can arm again after an output mute.</summary>
    public void Reset()
    {
        lock (_sync)
        {
            _slow = 0f;
            _runaway = 0;
            _armed = true;
            Array.Clear(_history, 0, _history.Length);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);

        for (int i = 0; i < read; i++)
        {
            float sample = buffer[offset + i];
            _sum += sample * sample;

            if (++_frame < _blockSamples) continue;

            _frame = 0;
            float rms = MathF.Sqrt(_sum / _blockSamples);
            _sum = 0f;
            Analyse(rms);
        }

        return read;
    }

    private void Analyse(float rms)
    {
        bool fire = false;

        lock (_sync)
        {
            float previous = _history[_historyIndex];
            _history[_historyIndex] = rms;
            _historyIndex = (_historyIndex + 1) % _history.Length;

            _slow += (rms - _slow) * (rms > _slow ? _slowRise : _slowFall);

            // Louder than the ceiling, and not giving ground against the level of a
            // second ago: the two ends of the loop are pushing each other up.
            bool rising = _slow >= _risingFloor && _slow >= previous * 0.98f;
            _runaway = rising ? _runaway + _blockSamples : 0;

            if (_armed && _runaway >= _blockSamples * (RunawaySeconds / BlockSeconds))
            {
                _armed = false;
                _runaway = 0;
                fire = true;
            }
        }

        if (fire)
            FeedbackDetected?.Invoke();
    }
}

/// <summary>
/// Watches the peak of the signal and exposes it as a 0–1 level for the deck's meter.
/// The envelope jumps up the instant a louder sample arrives (instant attack) but
/// eases back down over roughly a quarter of a second, which is the decay that makes
/// a meter look steady rather than flickering. Only cheap arithmetic runs here — the
/// actual publishing to the UI happens off the audio thread.
/// </summary>
internal sealed class MeterSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly float _releaseCoefficient;
    private float _level;

    public MeterSampleProvider(ISampleProvider source, int releaseMilliseconds = 250)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
        _releaseCoefficient =
            1f - MathF.Exp(-1f / (releaseMilliseconds / 1000f * source.WaveFormat.SampleRate));
    }

    /// <summary>Current peak level, 0 (silence) to 1 (full scale).</summary>
    public float Level => _level;

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);

        float peak = 0f;
        for (int i = 0; i < read; i++)
        {
            float magnitude = MathF.Abs(buffer[offset + i]);
            if (magnitude > peak) peak = magnitude;
        }

        if (peak >= _level)
            _level = peak;
        else
            _level += (peak - _level) * _releaseCoefficient;

        return read;
    }
}

/// <summary>
/// Folds any channel layout down to a single mono stream by averaging the channels.
/// The whole effect chain runs mono — every voice is designed for one channel, and
/// stereo only reappears at the very end — so this is the point where the capture
/// device's layout stops mattering. Mono input passes straight through untouched.
/// </summary>
internal sealed class MonoDownmixSampleProvider : ISampleProvider
{
    private const int ScratchFrames = 16384;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float[] _scratch;

    public MonoDownmixSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        if (_channels < 1)
            throw new ArgumentException("The source has no channels to downmix.", nameof(source));

        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        _scratch = new float[ScratchFrames * _channels];
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_channels == 1)
            return _source.Read(buffer, offset, count);

        int framesWanted = count;
        int samplesWanted = framesWanted * _channels;
        EnsureScratch(samplesWanted);

        int read = _source.Read(_scratch, 0, samplesWanted);
        int framesRead = read / _channels;

        for (int frame = 0; frame < framesRead; frame++)
        {
            int baseIndex = frame * _channels;
            float sum = 0f;
            for (int channel = 0; channel < _channels; channel++)
                sum += _scratch[baseIndex + channel];
            buffer[offset + frame] = sum / _channels;
        }

        return framesRead;
    }

    private void EnsureScratch(int samples)
    {
        if (samples <= _scratch.Length) return;
        // Only ever grows once, at the very start of a stream — never in steady state.
        Array.Resize(ref _scratch, samples);
    }
}

/// <summary>
/// Copies everything it reads into a second buffer without disturbing the original.
/// This is how the hear-myself monitor taps the processed voice: the main output
/// still gets the samples, and an identical copy is pushed to the speakers so the
/// user can hear themselves. The byte staging buffer is sized once so the steady
/// state does no allocation.
/// </summary>
internal sealed class TeeSampleProvider : ISampleProvider
{
    private const int StagingBytes = 65536;

    private readonly ISampleProvider _source;
    private readonly BufferedWaveProvider _sink;
    private byte[] _bytes = new byte[StagingBytes];

    public TeeSampleProvider(ISampleProvider source, BufferedWaveProvider sink)
    {
        _source = source;
        _sink = sink;
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (read <= 0) return read;

        int needed = read * 4; // 32-bit float samples
        if (needed > _bytes.Length)
            _bytes = new byte[needed];

        Buffer.BlockCopy(buffer, offset * 4, _bytes, 0, needed);

        try
        {
            _sink.AddSamples(_bytes, 0, needed);
        }
        catch
        {
            // A monitor that has fallen behind can drop a block; never break the main path.
        }

        return read;
    }
}
