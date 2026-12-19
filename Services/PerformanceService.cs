using System.Diagnostics;
using System.Globalization;

namespace TyxovTools.Services;

/// <summary>
/// Polls CPU usage and RAM usage every 2 seconds using PerformanceCounter.
/// Raises SampleUpdated on the calling thread's SynchronizationContext.
/// Dispose to stop polling and release counters.
/// </summary>
public class PerformanceService : IDisposable
{
    public record PerformanceSample(
        double CpuPercent,       // 0–100, live
        double RamUsedPercent,   // 0–100, live
        double RamUsedGb,        // live
        double RamTotalGb,       // static after first sample
        bool   IsValid);

    public event Action<PerformanceSample>? SampleUpdated;

    private readonly SynchronizationContext? _syncContext;
    private PerformanceCounter? _cpuCounter;
    private PerformanceCounter? _ramCounter;   // Available MBytes
    private System.Threading.Timer? _timer;
    private double _ramTotalGb;
    private bool _disposed;


    private const int DefaultPollIntervalMs = 1000;
    private int _intervalMs = DefaultPollIntervalMs;

    public PerformanceService()
    {
        _syncContext = SynchronizationContext.Current;
    }

    /// <summary>
    /// Initialises counters (blocking, call via Task.Run) then starts the 2-second timer.
    /// </summary>
    public async Task StartAsync()
    {
        await Task.Run(() =>
        {
            try
            {
                _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true);
                _ramCounter = new PerformanceCounter("Memory", "Available MBytes", readOnly: true);

                // First NextValue() always returns 0 for CPU — discard it.
                _cpuCounter.NextValue();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PerformanceService] Counter init failed: {ex.Message}");
                _cpuCounter?.Dispose();
                _ramCounter?.Dispose();
                _cpuCounter = null;
                _ramCounter = null;
            }
        });

        // Read RAM total once via WMI (already available from SystemInfoService,
        // but we grab it here independently so this service is self-contained).
        _ramTotalGb = await GetRamTotalGbAsync();

        // Wait 1 s after first NextValue() before starting real polling
        await Task.Delay(1100);

        _timer = new System.Threading.Timer(OnTick, null, 0, _intervalMs);
    }

    /// <summary>
    /// How often the sample is refreshed, in seconds (the deck offers 0.5, 1 and 2).
    /// Changing it re-arms the running timer so the new cadence takes effect at once.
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

    private void OnTick(object? _)
    {
        if (_disposed) return;

        double cpu    = 0;
        double ramAvailMb = 0;
        bool   valid  = false;

        try
        {
            if (_cpuCounter != null)
            {
                cpu   = Math.Round(_cpuCounter.NextValue(), 1);
                valid = true;
            }
            if (_ramCounter != null)
                ramAvailMb = _ramCounter.NextValue();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PerformanceService] Poll failed: {ex.Message}");
            valid = false;
        }

        double ramTotalMb  = _ramTotalGb * 1024.0;
        double ramUsedMb   = ramTotalMb > 0 ? Math.Max(0, ramTotalMb - ramAvailMb) : 0;
        double ramUsedGb   = Math.Round(ramUsedMb  / 1024.0, 1);
        double ramUsedPct  = ramTotalMb > 0 ? Math.Round(ramUsedMb / ramTotalMb * 100.0, 1) : 0;

        var sample = new PerformanceSample(cpu, ramUsedPct, ramUsedGb, _ramTotalGb, valid);

        if (_syncContext != null)
            _syncContext.Post(_ => SampleUpdated?.Invoke(sample), null);
        else
            SampleUpdated?.Invoke(sample);
    }

    private static async Task<double> GetRamTotalGbAsync()
    {
        return await Task.Run(() =>
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT TotalVisibleMemorySize FROM Win32_OperatingSystem");
                foreach (System.Management.ManagementObject obj in searcher.Get())
                {
                    if (obj["TotalVisibleMemorySize"] is { } val &&
                        double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double kb))
                        return Math.Round(kb / 1024.0 / 1024.0, 1);
                }
            }
            catch { }
            return 0;
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
        _cpuCounter?.Dispose();
        _ramCounter?.Dispose();
        _timer      = null;
        _cpuCounter = null;
        _ramCounter = null;
    }
}
