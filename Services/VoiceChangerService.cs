// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Services\VoiceChangerService.cs
using System.ComponentModel;
using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using TyxovTools.Audio;
using TyxovTools.Audio.Dsp;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// A selectable audio endpoint: the microphone we listen to, or the device the
/// processed voice is played into.
/// </summary>
public sealed record VoiceDevice(string Id, string Name, bool IsDefault)
{
    /// <summary>The dropdowns show the friendly endpoint name, not the record dump.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// The engine behind the voice changer. It captures the microphone, pushes the sound
/// through a fixed chain of blocks, and plays the result into a device — normally a
/// virtual cable that the game then reads as its microphone.
///
/// The chain, in order, is:
///
///   microphone -> capture buffer -> downmix to mono -> resample to 48 kHz ->
///   gain -> noise gate -> voice effect (with its own pitch and dry/wet) ->
///   duplicate to stereo -> optional hear-myself tap -> meter -> output device
///
/// Everything the audio thread touches is allocation-free, and no audio-thread code
/// ever calls into the UI: the meter is the one thing that reaches the deck, and it
/// does so on a timer through the captured synchronization context.
///
/// The service is deliberately hard to crash. A device that disappears mid-sentence
/// ends with a short "Device lost" status rather than an exception, and a device that
/// cannot be opened at all ends with a plain-language reason. It never lies about
/// being on: <see cref="IsRunning"/> is true only while the output is actually playing.
/// </summary>
public sealed class VoiceChangerService : INotifyPropertyChanged, IDisposable
{
    /// <summary>Everything is processed as 48 kHz IEEE float from here on.</summary>
    private const int OutputSampleRate = 48000;

    /// <summary>Shared-mode capture block size. Small enough to feel live, big enough to be stable.</summary>
    private const int CaptureBufferMilliseconds = 20;

    /// <summary>Shared-mode playback latency, inside the responsive 30–40 ms band.</summary>
    private const int OutputLatencyMilliseconds = 40;

    private const int MeterIntervalMilliseconds = 16;

    /// <summary>How long the output stays silent after the feedback guard trips.</summary>
    private const int FeedbackMuteMilliseconds = 2000;

    private readonly SynchronizationContext? _syncContext;
    private readonly object _lifecycle = new();

    private VoiceSettings _settings = new();

    private WasapiCapture? _capture;
    private BufferedWaveProvider? _captureBuffer;
    private WasapiOut? _output;
    private WasapiOut? _monitor;
    private BufferedWaveProvider? _monitorBuffer;
    private GainSampleProvider? _gain;
    private NoiseGateSampleProvider? _gateProvider;
    private IVoiceEffect? _effect;
    private MuteSampleProvider? _mute;
    private FeedbackDetectorSampleProvider? _detector;
    private System.Threading.Timer? _feedbackTimer;
    private MeterSampleProvider? _meter;
    private System.Threading.Timer? _meterTimer;

    private bool _isRunning;
    private string _status = "Stopped";
    private bool _disposed;

    public VoiceChangerService()
    {
        _syncContext = SynchronizationContext.Current;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Live peak level of the processed voice, 0 to 1, published a few dozen times a second.</summary>
    public event Action<float>? LevelChanged;

    /// <summary>True only while the output device is actually playing.</summary>
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (_isRunning == value) return;
            _isRunning = value;
            OnPropertyChanged(nameof(IsRunning));
        }
    }

    /// <summary>A short, human-readable state line for under the meter — never longer than about forty characters.</summary>
    public string Status
    {
        get => _status;
        private set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged(nameof(Status));
        }
    }

    /// <summary>Round-trip latency estimate in milliseconds: the capture block plus the playback buffer.</summary>
    public int LatencyMilliseconds => CaptureBufferMilliseconds + OutputLatencyMilliseconds;

    /// <summary>
    /// True when the voice is played out of the speakers rather than into a cable, so
    /// the game hears it back through its own microphone.
    /// </summary>
    public bool IsDirect => string.Equals(_settings.Mode, "Direct", StringComparison.OrdinalIgnoreCase);

    /// <summary>The rate the engine processes at, for display alongside the latency.</summary>
    public int SampleRate => OutputSampleRate;

    /// <summary>
    /// Every active capture device, default first-class. Safe to call from the UI thread:
    /// the list comes from a short-lived cache, so a click never waits on the audio stack.
    /// </summary>
    public static IReadOnlyList<VoiceDevice> GetMicrophones()
    {
        EnsureDeviceCache();
        return _microphoneCache;
    }

    /// <summary>
    /// Every active playback device, default first-class. Safe to call from the UI thread,
    /// for the same reason as <see cref="GetMicrophones"/>.
    /// </summary>
    public static IReadOnlyList<VoiceDevice> GetOutputs()
    {
        EnsureDeviceCache();
        return _outputCache;
    }

    /// <summary>
    /// The virtual cable's input endpoint, if one is installed. This is the device the
    /// processed voice should be aimed at, because the game picks the cable up as a
    /// microphone. Returns null when no cable is present.
    /// </summary>
    public static VoiceDevice? FindVirtualCable()
    {
        foreach (var output in GetOutputs())
        {
            if (output.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
                return output;
        }

        return null;
    }

    /// <summary>
    /// Opens the devices and starts the chain. Values are normalised first, so a caller
    /// cannot push the engine outside the ranges the deck allows. A failure here leaves
    /// the engine stopped and the reason in <see cref="Status"/> rather than throwing.
    /// </summary>
    public void Start(VoiceSettings settings)
    {
        if (_disposed) return;

        lock (_lifecycle)
        {
            if (IsRunning) return;

            _settings = (settings ?? new VoiceSettings()).Normalized();

            try
            {
                BuildPipeline();
                IsRunning = true;
                SetStatus("Running");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[VoiceChangerService] Start failed: {ex.Message}");
                TearDown();
                IsRunning = false;
                SetStatus(Describe(ex));
            }
        }
    }

    /// <summary>Stops the chain and releases the devices. Safe to call when already stopped.</summary>
    public void Stop()
    {
        if (_disposed) return;

        lock (_lifecycle)
        {
            TearDown();
            IsRunning = false;
            SetStatus("Stopped");
        }
    }

    /// <summary>
    /// Applies a new set of settings. While the engine is stopped this only remembers
    /// them. While it is running, controls that can change live (gain, gate, amount,
    /// pitch) are pushed straight through; anything that changes the shape of the chain
    /// — the device, the chosen voice, the hear-myself monitor — is rebuilt.
    /// </summary>
    public void Apply(VoiceSettings settings)
    {
        if (_disposed) return;

        lock (_lifecycle)
        {
            var next = (settings ?? new VoiceSettings()).Normalized();
            var previous = _settings;
            _settings = next;

            if (!IsRunning)
            {
                SetStatus("Stopped");
                return;
            }

            bool structural =
                !string.Equals(previous.Effect, next.Effect, StringComparison.Ordinal) ||
                !string.Equals(previous.Mode, next.Mode, StringComparison.Ordinal) ||
                !string.Equals(previous.MicrophoneId, next.MicrophoneId, StringComparison.Ordinal) ||
                !string.Equals(previous.OutputId, next.OutputId, StringComparison.Ordinal) ||
                previous.HearMyself != next.HearMyself;

            if (structural)
            {
                TearDown();
                try
                {
                    BuildPipeline();
                    SetStatus("Running");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VoiceChangerService] Reconfigure failed: {ex.Message}");
                    TearDown();
                    IsRunning = false;
                    SetStatus(Describe(ex));
                }
            }
            else
            {
                PushLiveParameters();
            }
        }
    }

    /// <summary>
    /// Plays a short tone into the chosen output so the user can hear where the voice
    /// will land — a quick, harmless way to confirm the routing without speaking.
    /// </summary>
    public void PlayTest()
    {
        if (_disposed) return;

        var settings = _settings;
        Task.Run(() => PlayTestTone(settings));
    }

    private void PlayTestTone(VoiceSettings settings)
    {
        WasapiOut? output = null;
        try
        {
            var device = ResolveDevice(settings.OutputId, DataFlow.Render, Role.Multimedia);

            const double seconds = 0.6;
            const double frequency = 520.0;
            int frames = (int)(OutputSampleRate * seconds);
            var tones = new byte[frames * 2 * sizeof(short)];

            for (int frame = 0; frame < frames; frame++)
            {
                double fade = 1.0 - (double)frame / frames;
                short value = (short)(Math.Sin(2.0 * Math.PI * frequency * frame / OutputSampleRate)
                                      * fade * 0.25 * short.MaxValue);
                int index = frame * 4;
                tones[index] = (byte)(value & 0xFF);
                tones[index + 1] = (byte)((value >> 8) & 0xFF);
                tones[index + 2] = (byte)(value & 0xFF);
                tones[index + 3] = (byte)((value >> 8) & 0xFF);
            }

            var buffer = new BufferedWaveProvider(new WaveFormat(OutputSampleRate, 16, 2))
            {
                DiscardOnBufferOverflow = true,
            };
            buffer.AddSamples(tones, 0, tones.Length);

            output = device is not null
                ? new WasapiOut(device, AudioClientShareMode.Shared, false, OutputLatencyMilliseconds)
                : new WasapiOut(AudioClientShareMode.Shared, OutputLatencyMilliseconds);
            output.Init(buffer);
            output.Play();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceChangerService] Test tone failed: {ex.Message}");
        }
        finally
        {
            try { output?.Dispose(); } catch { /* nothing to release */ }
        }
    }

    private void BuildPipeline()
    {
        var captureDevice = ResolveDevice(_settings.MicrophoneId, DataFlow.Capture, Role.Communications);
        var outputDevice = ResolveDevice(_settings.OutputId, DataFlow.Render, Role.Multimedia);

        _capture = captureDevice is not null
            ? new WasapiCapture(captureDevice, false, CaptureBufferMilliseconds)
            : new WasapiCapture();

        _captureBuffer = new BufferedWaveProvider(_capture.WaveFormat)
        {
            DiscardOnBufferOverflow = true,
            BufferDuration = TimeSpan.FromMilliseconds(200),
            ReadFully = true,
        };
        _capture.DataAvailable += OnCaptureDataAvailable;
        _capture.RecordingStopped += OnCaptureStopped;

        ISampleProvider reader = _captureBuffer.ToSampleProvider();
        reader = new MonoDownmixSampleProvider(reader);
        if (reader.WaveFormat.SampleRate != OutputSampleRate)
            reader = new WdlResamplingSampleProvider(reader, OutputSampleRate);

        // Direct mode plays into the room, so the microphone can hear the output and
        // the two can feed each other. Watch the raw input for that climb.
        bool direct = IsDirect;
        if (direct)
        {
            _detector = new FeedbackDetectorSampleProvider(reader);
            _detector.FeedbackDetected += OnFeedbackDetected;
            _feedbackTimer = new System.Threading.Timer(OnFeedbackMuteElapsed, null, Timeout.Infinite, Timeout.Infinite);
            reader = _detector;
        }

        _gain = new GainSampleProvider(reader) { Gain = (float)(_settings.Gain / 100.0) };
        _gateProvider = new NoiseGateSampleProvider(_gain)
        {
            Enabled = _settings.NoiseGate,
            ThresholdDb = (float)_settings.GateThreshold,
        };

        _effect = EffectCatalog.Create(_settings.Effect, _gateProvider);
        _effect.Amount = (float)_settings.Amount;
        _effect.PitchSemitones = (float)_settings.Pitch;

        ISampleProvider stereo = new MonoToStereoSampleProvider(_effect);

        // The speakers sit in the same room as the microphone, so the output is held
        // under a soft ceiling and can be silenced outright by the feedback guard.
        if (direct)
        {
            _mute = new MuteSampleProvider(new SoftLimiterSampleProvider(stereo));
            stereo = _mute;
        }

        if (_settings.HearMyself && !direct)
            stereo = AttachHearMyself(stereo, outputDevice?.ID ?? string.Empty);

        _meter = new MeterSampleProvider(stereo);

        _output = outputDevice is not null
            ? new WasapiOut(outputDevice, AudioClientShareMode.Shared, false, OutputLatencyMilliseconds)
            : new WasapiOut(AudioClientShareMode.Shared, OutputLatencyMilliseconds);
        _output.PlaybackStopped += OnOutputStopped;
        _output.Init(_meter.ToWaveProvider());
        _output.Play();

        _capture.StartRecording();

        _meterTimer = new System.Threading.Timer(PublishLevel, null, MeterIntervalMilliseconds, MeterIntervalMilliseconds);
    }

    /// <summary>
    /// Adds the hear-myself monitor: the processed voice is played on the default
    /// speakers at the same time it goes to the chosen output. If the monitor would
    /// just be the same device as the main output there is nothing to add, and if the
    /// monitor cannot start the main path is left untouched.
    /// </summary>
    private ISampleProvider AttachHearMyself(ISampleProvider stereo, string outputDeviceId)
    {
        try
        {
            var monitorDevice = ResolveDevice(string.Empty, DataFlow.Render, Role.Multimedia);
            if (monitorDevice is not null &&
                !string.IsNullOrEmpty(outputDeviceId) &&
                string.Equals(monitorDevice.ID, outputDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return stereo;
            }

            _monitorBuffer = new BufferedWaveProvider(stereo.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(200),
                ReadFully = true,
            };

            _monitor = monitorDevice is not null
                ? new WasapiOut(monitorDevice, AudioClientShareMode.Shared, false, OutputLatencyMilliseconds)
                : new WasapiOut(AudioClientShareMode.Shared, OutputLatencyMilliseconds);
            _monitor.PlaybackStopped += OnOutputStopped;
            _monitor.Init(_monitorBuffer);
            _monitor.Play();

            return new TeeSampleProvider(stereo, _monitorBuffer);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceChangerService] Hear-myself monitor failed: {ex.Message}");
            try { _monitor?.Dispose(); } catch { /* nothing to release */ }
            _monitor = null;
            _monitorBuffer = null;
            return stereo;
        }
    }

    private void PushLiveParameters()
    {
        if (_gain is not null)
            _gain.Gain = (float)(_settings.Gain / 100.0);

        if (_gateProvider is not null)
        {
            _gateProvider.Enabled = _settings.NoiseGate;
            _gateProvider.ThresholdDb = (float)_settings.GateThreshold;
        }

        if (_effect is not null)
        {
            _effect.Amount = (float)_settings.Amount;
            _effect.PitchSemitones = (float)_settings.Pitch;
        }
    }

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        var buffer = _captureBuffer;
        if (buffer is null || e.BytesRecorded <= 0) return;

        try
        {
            buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceChangerService] Capture buffer rejected a block: {ex.Message}");
        }
    }

    private void OnCaptureStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed || e.Exception is null) return;
        Debug.WriteLine($"[VoiceChangerService] Capture stopped: {e.Exception.Message}");
        HandleDeviceLoss();
    }

    private void OnOutputStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed || e.Exception is null) return;
        Debug.WriteLine($"[VoiceChangerService] Output stopped: {e.Exception.Message}");
        HandleDeviceLoss();
    }

    private void HandleDeviceLoss()
    {
        // The stopped event arrives on a WASAPI thread; tear down back on the UI
        // context so device objects are released where the rest of the app expects.
        void Work()
        {
            lock (_lifecycle)
            {
                if (!IsRunning) return;
                TearDown();
                IsRunning = false;
                SetStatus("Device lost");
            }
        }

        if (_syncContext is not null)
            _syncContext.Post(_ => Work(), null);
        else
            Task.Run(Work);
    }

    /// <summary>
    /// The guard heard the microphone and the speakers driving each other. Called on
    /// the audio thread, so the mute is applied back on the UI context and lifted
    /// again a couple of seconds later.
    /// </summary>
    private void OnFeedbackDetected()
    {
        void Work()
        {
            lock (_lifecycle)
            {
                if (_disposed || !IsRunning || !IsDirect) return;

                var mute = _mute;
                if (mute is null) return;

                mute.Muted = true;
                SetStatus("Feedback detected - lower the speaker volume");
                _feedbackTimer?.Change(FeedbackMuteMilliseconds, Timeout.Infinite);
            }
        }

        if (_syncContext is not null)
            _syncContext.Post(_ => Work(), null);
        else
            Work();
    }

    private void OnFeedbackMuteElapsed(object? state)
    {
        lock (_lifecycle)
        {
            if (_disposed) return;

            var mute = _mute;
            if (mute is not null) mute.Muted = false;

            _detector?.Reset();

            if (IsRunning) SetStatus("Running");
        }
    }

    private void PublishLevel(object? state)
    {
        if (_disposed) return;

        var meter = _meter;
        var handler = LevelChanged;
        if (meter is null || handler is null) return;

        float level = meter.Level;
        if (_syncContext is not null)
            _syncContext.Post(_ => handler(level), null);
        else
            handler(level);
    }

    private void TearDown()
    {
        _meterTimer?.Dispose();
        _meterTimer = null;

        _feedbackTimer?.Dispose();
        _feedbackTimer = null;

        if (_detector is not null)
        {
            _detector.FeedbackDetected -= OnFeedbackDetected;
            _detector = null;
        }

        _mute = null;

        var capture = _capture;
        _capture = null;
        if (capture is not null)
        {
            capture.DataAvailable -= OnCaptureDataAvailable;
            capture.RecordingStopped -= OnCaptureStopped;
            try { capture.StopRecording(); } catch { /* already stopping */ }
        }

        var output = _output;
        _output = null;
        if (output is not null)
        {
            output.PlaybackStopped -= OnOutputStopped;
            try { output.Stop(); } catch { /* already stopping */ }
        }

        var monitor = _monitor;
        _monitor = null;
        if (monitor is not null)
        {
            monitor.PlaybackStopped -= OnOutputStopped;
            try { monitor.Stop(); } catch { /* already stopping */ }
        }

        try { capture?.Dispose(); } catch { /* nothing to release */ }
        try { output?.Dispose(); } catch { /* nothing to release */ }
        try { monitor?.Dispose(); } catch { /* nothing to release */ }

        _captureBuffer = null;
        _monitorBuffer = null;
        _gain = null;
        _gateProvider = null;
        _effect = null;
        _meter = null;
    }

    private MMDevice? ResolveDevice(string id, DataFlow flow, Role role)
    {
        try
        {
            // A fresh enumerator per call keeps the COM object on the calling thread,
            // which matters because the test tone resolves a device from a worker
            // thread. The device itself carries its own COM pointer, so it outlives
            // the enumerator that produced it.
            using var enumerator = new MMDeviceEnumerator();

            if (!string.IsNullOrWhiteSpace(id))
            {
                try
                {
                    return enumerator.GetDevice(id);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VoiceChangerService] Requested device '{id}' is unavailable: {ex.Message}");
                }
            }

            return enumerator.GetDefaultAudioEndpoint(flow, role);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceChangerService] No usable {flow} endpoint: {ex.Message}");
            return null;
        }
    }

    // ── Endpoint cache ──────────────────────────────────────────────────────
    // Enumerating endpoints is a round trip into the audio stack: tens of
    // milliseconds normally, far longer while a device is waking or the audio
    // service is restarting. The deck asks for both lists every time it opens,
    // and that ask sits between the click and the panel being allowed to move —
    // so the lists are held briefly and refreshed behind the UI instead.

    private static readonly TimeSpan DeviceCacheLifetime = TimeSpan.FromSeconds(4);
    private static readonly object DeviceCacheLock = new();

    private static IReadOnlyList<VoiceDevice> _microphoneCache = Array.Empty<VoiceDevice>();
    private static IReadOnlyList<VoiceDevice> _outputCache = Array.Empty<VoiceDevice>();
    private static DateTime _deviceCacheTaken = DateTime.MinValue;
    private static bool _deviceRefreshRunning;

    /// <summary>
    /// Serves the cached endpoint lists, kicking off a refresh when they are stale.
    /// Only the very first ask — before anything has ever been listed — has to wait.
    /// </summary>
    private static void EnsureDeviceCache()
    {
        bool first;

        lock (DeviceCacheLock)
        {
            if (DateTime.UtcNow - _deviceCacheTaken < DeviceCacheLifetime) return;
            if (_deviceRefreshRunning) return;

            _deviceRefreshRunning = true;
            first = _deviceCacheTaken == DateTime.MinValue;
        }

        // With nothing to show yet the caller has to wait; after that the stale
        // list is good enough until the fresh one lands.
        if (first)
            RefreshDeviceCache();
        else
            Task.Run(RefreshDeviceCache);
    }

    private static void RefreshDeviceCache()
    {
        try
        {
            var microphones = Enumerate(DataFlow.Capture, Role.Communications);
            var outputs     = Enumerate(DataFlow.Render, Role.Multimedia);

            lock (DeviceCacheLock)
            {
                _microphoneCache  = microphones;
                _outputCache      = outputs;
                _deviceCacheTaken = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceChangerService] Endpoint cache refresh failed: {ex.Message}");
        }
        finally
        {
            lock (DeviceCacheLock) _deviceRefreshRunning = false;
        }
    }

    private static IReadOnlyList<VoiceDevice> Enumerate(DataFlow flow, Role role)
    {
        var results = new List<VoiceDevice>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            string defaultId = "";
            try
            {
                using var defaultDevice = enumerator.GetDefaultAudioEndpoint(flow, role);
                defaultId = defaultDevice.ID;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[VoiceChangerService] No default {flow} endpoint: {ex.Message}");
            }

            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                try
                {
                    results.Add(new VoiceDevice(device.ID, device.FriendlyName, device.ID == defaultId));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VoiceChangerService] Skipped an unreadable {flow} device: {ex.Message}");
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceChangerService] Device enumeration failed: {ex.Message}");
        }

        return results;
    }

    private static string Describe(Exception ex)
    {
        string message = ex.Message;

        if (message.Contains("Access", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("denied", StringComparison.OrdinalIgnoreCase))
            return "Device access denied";

        if (message.Contains("0x88890008", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unsupported", StringComparison.OrdinalIgnoreCase))
            return "Unsupported audio format";

        if (message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("0x80070490", StringComparison.OrdinalIgnoreCase))
            return "No audio device";

        return "Could not start audio";
    }

    private void SetStatus(string status)
    {
        void ApplyStatus() => Status = status;

        if (_syncContext is not null && SynchronizationContext.Current != _syncContext)
            _syncContext.Post(_ => ApplyStatus(), null);
        else
            ApplyStatus();
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_lifecycle)
        {
            TearDown();
            IsRunning = false;
        }
    }
}
