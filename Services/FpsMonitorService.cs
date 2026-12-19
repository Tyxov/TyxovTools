using System.Diagnostics;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace TyxovTools.Services;

/// <summary>
/// Live frame rate for the Game Space overlay, measured the same way every
/// present-based tool measures it: by listening to the DirectX kernel's
/// "Present" events over ETW and counting them.
///
/// Three rules keep this honest:
///   - Nothing is invented. If the trace session cannot be opened (it needs
///     administrator rights), or no Present event is ever seen, the reading is
///     reported as unavailable with the reason — never a made-up number.
///   - The count is real events over a real interval, so it is a genuine
///     frames-per-second figure for whichever process is presenting.
///   - Only the primary full-frame "Present" is counted, not the overlay,
///     history or redirected variants, so the number matches what a frame
///     counter shows rather than something inflated.
/// </summary>
public sealed class FpsMonitorService : IDisposable
{
    /// <summary>One reading. Null <see cref="Fps"/> means "not available here".</summary>
    public sealed record FpsSample(bool Supported, double? Fps, string Note);

    public event Action<FpsSample>? SampleUpdated;

    private const string DxgKrnlProvider = "Microsoft-Windows-DxgKrnl";

    private readonly SynchronizationContext? _syncContext;
    private readonly object _gate = new();

    // Present events per process id, since the last window was closed.
    private readonly Dictionary<int, int> _counts = new();

    private TraceEventSession? _session;
    private Thread? _pump;
    private System.Threading.Timer? _timer;
    private int _intervalMs = 1000;
    private readonly Stopwatch _window = Stopwatch.StartNew();

    private bool _disposed;
    private bool _unavailable;
    private bool _sawAnyPresent;
    private string _note = "Reading frame rate…";

    public FpsMonitorService()
    {
        _syncContext = SynchronizationContext.Current;
    }

    /// <summary>The game process to report on. 0 means "whichever process is presenting".</summary>
    public int TargetPid { get; set; }

    public async Task StartAsync()
    {
        await Task.Run(StartSession);

        // A short warm-up so the session is fully attached before the first
        // window is measured; an early empty window would read as 0 fps.
        await Task.Delay(1200);

        _timer = new System.Threading.Timer(Tick, null, _intervalMs, _intervalMs);
    }

    /// <summary>
    /// How often a frame sample is published, in seconds (0.5, 1 or 2). A running
    /// timer is re-armed so the deck's choice takes effect immediately.
    /// </summary>
    public double IntervalSeconds
    {
        get => _intervalMs / 1000.0;
        set
        {
            int ms = (int)Math.Round(Math.Clamp(value, 0.5, 2.0) * 1000);
            if (ms == _intervalMs) return;
            _intervalMs = ms;
            _timer?.Change(_intervalMs, _intervalMs);
        }
    }

    private void StartSession()
    {
        try
        {
            var session = new TraceEventSession("TyxovToolsFpsMonitor")
            {
                StopOnDispose = true,
            };

            // Keywords 0 = every keyword this provider publishes; the Present
            // events are what we filter for in the handler.
            session.EnableProvider(DxgKrnlProvider, TraceEventLevel.Informational, 0);
            session.Source.Dynamic.All += OnEvent;

            _session = session;

            _pump = new Thread(() =>
            {
                try { session.Source.Process(); }
                catch { /* session torn down — stop polling */ }
            })
            {
                IsBackground = true,
                Name = "TyxovFpsPump",
            };
            _pump.Start();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FpsMonitorService] Trace session unavailable: {ex.Message}");
            _unavailable = true;
            _note = "Frame rate needs administrator rights. Run Tyxov Tools as administrator to measure FPS.";
        }
    }

    private void OnEvent(TraceEvent data)
    {
        if (_disposed || _unavailable) return;

        // Only the DirectX kernel provider is enabled, but be explicit.
        if (!string.IsNullOrEmpty(data.ProviderName) &&
            !string.Equals(data.ProviderName, DxgKrnlProvider, StringComparison.OrdinalIgnoreCase))
            return;

        if (!IsPrimaryPresent(data)) return;

        int pid = data.ProcessID;
        if (pid <= 4) return;      // System / Idle

        _sawAnyPresent = true;

        lock (_gate)
        {
            _counts.TryGetValue(pid, out int count);
            _counts[pid] = count + 1;
        }
    }

    /// <summary>
    /// True for a primary full-frame Present, and only its Start half. The
    /// DxgKrnl "Present" event is a Start/Stop pair and there are several
    /// overlay/history variants; counting them all would over-report by a
    /// multiple, so this narrows to the one event per presented frame.
    /// </summary>
    private static bool IsPrimaryPresent(TraceEvent data)
    {
        // A Stop half must never be counted (it would double every frame).
        if (string.Equals(data.OpcodeName, "Stop", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(data.EventName))
            return string.Equals(data.EventName, "Present", StringComparison.Ordinal);

        // Fallback when the manifest was not resolved: the Present Start id on
        // Windows 10/11.
        return (int)data.ID == 178;
    }

    private void Tick(object? _)
    {
        if (_disposed) return;

        if (_unavailable)
        {
            Publish(new FpsSample(false, null, _note));
            return;
        }

        double seconds = _window.Elapsed.TotalSeconds;
        _window.Restart();

        Dictionary<int, int> counts;
        lock (_gate)
        {
            counts = new Dictionary<int, int>(_counts);
            _counts.Clear();
        }

        if (seconds <= 0.001)
            seconds = 1;

        if (!_sawAnyPresent)
        {
            Publish(new FpsSample(false, null,
                "No frame events seen yet — the game may not be rendering, or this Windows build does not expose Present."));
            return;
        }

        int pid = ResolvePid(counts);
        if (pid == 0)
        {
            Publish(new FpsSample(true, 0, "No frames presented in the last second."));
            return;
        }

        double fps = counts[pid] / seconds;
        Publish(new FpsSample(true, Math.Round(fps, 1), string.Empty));
    }

    /// <summary>The tracked game if it is presenting, else whichever process presented most.</summary>
    private int ResolvePid(Dictionary<int, int> counts)
    {
        int target = TargetPid;
        if (target != 0 && counts.ContainsKey(target))
            return target;

        int best = 0;
        int bestCount = 0;
        foreach (var (pid, count) in counts)
        {
            if (count > bestCount)
            {
                bestCount = count;
                best = pid;
            }
        }

        return best;
    }

    private void Publish(FpsSample sample)
    {
        if (_syncContext is not null)
            _syncContext.Post(_ => SampleUpdated?.Invoke(sample), null);
        else
            SampleUpdated?.Invoke(sample);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _timer?.Dispose();
        _timer = null;

        try { _session?.Dispose(); } catch { }
        _session = null;
    }
}
