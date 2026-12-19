using System.Diagnostics;
using System.Management;

namespace TyxovTools.Services;

/// <summary>
/// Live hardware readings for the Game Space: GPU utilisation, system-drive
/// activity and the temperatures Windows is willing to expose.
///
/// Three rules shape this service:
///   - Nothing is invented. A reading that this machine cannot provide is
///     <c>null</c> and the UI says so, rather than showing a plausible number.
///   - Counters are opened once and kept, because rate counters need two samples.
///     A counter created fresh each poll reports zero for ever.
///   - Failures are remembered. If a category does not exist on this machine it
///     is not asked again, so monitoring costs nothing on hardware that lacks it.
/// </summary>
public class HardwareMonitorService : IDisposable
{
    /// <summary>GPU and disk readings at one moment. Null means "not available on this machine".</summary>
    public sealed record HardwareSample(
        bool    GpuSupported,
        double? GpuPercent,
        string  GpuNote,
        bool    DiskSupported,
        double? DiskPercent,
        double? DiskReadMbPerSec,
        double? DiskWriteMbPerSec,
        bool    CpuTempSupported,
        double? CpuTempC,
        bool    GpuTempSupported,
        double? GpuTempC,
        string  ThermalNote);

    public event Action<HardwareSample>? SampleUpdated;

    private const int PollIntervalMs = 2000;

    private readonly SynchronizationContext? _syncContext;
    private readonly object _gate = new();

    private readonly Dictionary<string, PerformanceCounter> _gpuCounters = new(StringComparer.OrdinalIgnoreCase);

    private PerformanceCounter? _diskActivity;
    private PerformanceCounter? _diskRead;
    private PerformanceCounter? _diskWrite;

    private System.Threading.Timer? _timer;
    private bool _gpuUnavailable;
    private bool _diskUnavailable;
    private bool _thermalUnavailable;
    private bool _disposed;

    /// <summary>What the last sample said about temperatures, so each poll does not rebuild the string.</summary>
    private string _thermalNote = "Reading thermals…";

    public HardwareMonitorService()
    {
        _syncContext = SynchronizationContext.Current;
    }

    public async Task StartAsync()
    {
        await Task.Run(() =>
        {
            InitDiskCounters();
            RefreshGpuCounters();

            // Every rate counter needs a second sample; the first is always zero.
            // Taking it here means the first published reading is real.
            PrimeDisk();
        });

        await Task.Delay(1100);

        _timer = new System.Threading.Timer(OnTick, null, 0, PollIntervalMs);
    }

    private void OnTick(object? _)
    {
        if (_disposed) return;

        var sample = new HardwareSample(
            GpuSupported:      !_gpuUnavailable,
            GpuPercent:        _gpuUnavailable ? null : ReadGpuPercent(),
            GpuNote:           _gpuUnavailable ? "GPU counters are not available on this system." : string.Empty,
            DiskSupported:     !_diskUnavailable,
            DiskPercent:       _diskUnavailable ? null : ReadCounter(_diskActivity),
            DiskReadMbPerSec:  _diskUnavailable ? null : ReadCounter(_diskRead)  is { } r ? r / 1048576.0 : null,
            DiskWriteMbPerSec: _diskUnavailable ? null : ReadCounter(_diskWrite) is { } w ? w / 1048576.0 : null,
            CpuTempSupported:  !_thermalUnavailable,
            CpuTempC:          _thermalUnavailable ? null : ReadThermalZone(),
            GpuTempSupported:  false,
            GpuTempC:          null,
            ThermalNote:       _thermalUnavailable
                                   ? "Windows does not expose temperature sensors on this system."
                                   : _thermalNote);

        if (_syncContext is not null)
            _syncContext.Post(_ => SampleUpdated?.Invoke(sample), null);
        else
            SampleUpdated?.Invoke(sample);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // GPU
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// GPU load from the "GPU Engine" counters (Windows 10 1709 and later). Each
    /// process on each adapter has its own instance, so the 3D-engine instances are
    /// summed per adapter and the busiest adapter is reported — the number a
    /// gamer recognises as "GPU usage".
    /// </summary>
    private double? ReadGpuPercent()
    {
        try
        {
            RefreshGpuCounters();

            Dictionary<string, double> perAdapter = new(StringComparer.OrdinalIgnoreCase);

            lock (_gate)
            {
                foreach (var (instance, counter) in _gpuCounters)
                {
                    double value = counter.NextValue();
                    if (value <= 0) continue;

                    string adapter = AdapterKey(instance);
                    perAdapter[adapter] = perAdapter.TryGetValue(adapter, out double sum) ? sum + value : value;
                }
            }

            if (perAdapter.Count == 0) return 0;

            return Math.Clamp(perAdapter.Values.Max(), 0, 100);
        }
        catch
        {
            _gpuUnavailable = true;
            return null;
        }
    }

    /// <summary>Keeps the counter set in step with the engine instances Windows currently reports.</summary>
    private void RefreshGpuCounters()
    {
        if (_gpuUnavailable) return;

        try
        {
            var category = new PerformanceCounterCategory("GPU Engine");
            string[] instances = category.GetInstanceNames();

            lock (_gate)
            {
                foreach (string instance in instances)
                {
                    // Only the 3D engine: the video engines sit at low load while
                    // playing and would drag the average down to nothing.
                    if (!instance.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)) continue;
                    if (_gpuCounters.ContainsKey(instance)) continue;

                    try
                    {
                        var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", instance, readOnly: true);
                        counter.NextValue();   // discard the zero sample
                        _gpuCounters[instance] = counter;
                    }
                    catch { /* instance vanished between listing and opening */ }
                }

                foreach (string known in _gpuCounters.Keys.ToList())
                {
                    if (instances.Contains(known, StringComparer.OrdinalIgnoreCase)) continue;

                    _gpuCounters[known].Dispose();
                    _gpuCounters.Remove(known);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HardwareMonitorService] GPU counters unavailable: {ex.Message}");
            _gpuUnavailable = true;

            lock (_gate)
            {
                foreach (var counter in _gpuCounters.Values) counter.Dispose();
                _gpuCounters.Clear();
            }
        }
    }

    /// <summary>
    /// The adapter part of a GPU Engine instance name, e.g.
    /// "pid_1234_luid_0x00000000_0x0000BBBB_phys_0_eng_0_engtype_3D" → the luid.
    /// Processes on the same adapter therefore add up, and adapters do not.
    /// </summary>
    private static string AdapterKey(string instanceName)
    {
        int luid = instanceName.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (luid < 0) return instanceName;

        int phys = instanceName.IndexOf("_phys_", luid, StringComparison.OrdinalIgnoreCase);
        return phys > luid ? instanceName[luid..phys] : instanceName[luid..];
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Disk
    // ═════════════════════════════════════════════════════════════════════════

    private void InitDiskCounters()
    {
        try
        {
            _diskActivity = new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total", readOnly: true);
            _diskRead     = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", readOnly: true);
            _diskWrite    = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total", readOnly: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HardwareMonitorService] Disk counters unavailable: {ex.Message}");
            _diskUnavailable = true;
            DisposeDiskCounters();
        }
    }

    private void PrimeDisk()
    {
        if (_diskUnavailable) return;
        try
        {
            _diskActivity?.NextValue();
            _diskRead?.NextValue();
            _diskWrite?.NextValue();
        }
        catch { }
    }

    private double? ReadCounter(PerformanceCounter? counter)
    {
        if (counter is null) return null;

        try { return Math.Max(0, counter.NextValue()); }
        catch
        {
            _diskUnavailable = true;
            return null;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Thermals
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Processor temperature from the ACPI thermal zone. Many desktops and most
    /// virtual machines do not expose a zone and Windows does not report GPU
    /// temperature at all, so "not available" is the common, honest answer —
    /// deliberately not a fabricated number.
    /// </summary>
    private double? ReadThermalZone()
    {
        try
        {
            double? hottest = null;

            using var searcher = new ManagementObjectSearcher(
                @"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");

            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["CurrentTemperature"] is not { } raw) continue;

                double decikelvin = Convert.ToDouble(raw);
                double celsius    = decikelvin / 10.0 - 273.15;

                // A zone outside this range is a sensor reporting in different
                // units or nothing at all; showing it would be misleading.
                if (celsius is < -20 or > 130) continue;

                hottest = hottest is null ? celsius : Math.Max(hottest.Value, celsius);
            }

            _thermalNote = hottest is null
                ? "No ACPI thermal zone reported; temperature is unavailable here."
                : "Processor zone temperature, reported by the ACPI firmware.";

            return hottest;
        }
        catch (Exception ex)
        {
            // Permission or unsupported provider: stop asking, and say why once.
            Debug.WriteLine($"[HardwareMonitorService] Thermal zone unavailable: {ex.Message}");
            _thermalUnavailable = true;
            _thermalNote        = "Temperature needs administrator rights or is not exposed by this system's firmware.";
            return null;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Teardown
    // ═════════════════════════════════════════════════════════════════════════

    private void DisposeDiskCounters()
    {
        _diskActivity?.Dispose();
        _diskRead?.Dispose();
        _diskWrite?.Dispose();
        _diskActivity = null;
        _diskRead     = null;
        _diskWrite    = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _timer?.Dispose();
        _timer = null;

        DisposeDiskCounters();

        lock (_gate)
        {
            foreach (var counter in _gpuCounters.Values) counter.Dispose();
            _gpuCounters.Clear();
        }
    }
}
