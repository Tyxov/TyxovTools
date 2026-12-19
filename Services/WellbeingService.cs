using System.Diagnostics;
using System.IO;
using System.Text.Json;
using TyxovTools.Services.Interop;

namespace TyxovTools.Services;

/// <summary>
/// Digital wellbeing tracker. While the app is running it samples the foreground
/// window every few seconds and accumulates the time spent per application per day,
/// then persists the totals to %LocalAppData%\TyxovTools\wellbeing.json.
///
/// This is an honest, self-contained tracker: it can only measure time while
/// Tyxov Tools itself is running, so the numbers start empty and grow from there.
/// Idle periods (no keyboard / mouse input for a few minutes) are not counted.
/// It never reads or writes anything outside its own data file.
/// </summary>
public class WellbeingService : IDisposable
{
    /// <summary>How often the foreground window is sampled.</summary>
    private const int PollIntervalMs = 5000;

    /// <summary>Away from the keyboard for this long ⇒ not counted as screen time.</summary>
    private const uint IdleThresholdMs = 5 * 60 * 1000;

    /// <summary>Persist roughly once a minute rather than on every tick.</summary>
    private const int SaveEveryTicks = 12;

    /// <summary>Days of history kept on disk; older days are pruned on save.</summary>
    private const int RetainDays = 60;

    /// <summary>One row of the application leaderboard.</summary>
    public sealed record AppRow(string Name, string? Path, long Seconds, bool IsGame);

    /// <summary>One weekday of the weekly chart, with its per-app breakdown.</summary>
    public sealed record DayBreakdown(
        string Label, DateTime Date, long Seconds, bool IsToday, IReadOnlyList<AppRow> Apps);

    /// <summary>Raised (on the captured UI context) whenever new time is recorded.</summary>
    public event Action? Updated;

    private readonly string _file;
    private readonly object _lock = new();
    private readonly int  _ownPid = Environment.ProcessId;
    private readonly SynchronizationContext? _syncContext;

    private WellbeingStore _store = new();
    private System.Threading.Timer? _timer;
    private int  _tick;
    private bool _disposed;

    public WellbeingService(string? dataDirectory = null)
    {
        string dir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TyxovTools");
        _file = Path.Combine(dir, "wellbeing.json");

        // Captured on the constructing (UI) thread so Updated marshals back safely.
        _syncContext = SynchronizationContext.Current;

        Load();
    }

    public string DataFilePath => _file;

    // ── Lifecycle ───────────────────────────────────────────────────────────

    /// <summary>Starts sampling. Safe to call more than once.</summary>
    public void Start()
    {
        if (_disposed) return;
        Load();
        _timer ??= new System.Threading.Timer(OnTick, null, PollIntervalMs, PollIntervalMs);
    }

    /// <summary>Stops sampling and flushes the totals to disk.</summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        Save();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Dispose();
        _timer = null;
        Save();
        GC.SuppressFinalize(this);
    }

    // ── Sampling ────────────────────────────────────────────────────────────

    private void OnTick(object? _)
    {
        if (_disposed) return;

        try
        {
            // Away from the machine: not screen time.
            if (ForegroundInterop.GetIdleMilliseconds() >= IdleThresholdMs)
            {
                RaiseUpdated();
                return;
            }

            uint pid = ForegroundInterop.GetForegroundProcessId();
            if (pid == 0 || pid == (uint)_ownPid)   // ignore our own window
            {
                RaiseUpdated();
                return;
            }

            string name;
            string? path = null;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                name = proc.ProcessName;

                // Record where the executable lives the first time we ever see
                // this app so the dashboard can show its real icon. Access is
                // denied for elevated/system processes, so this is best-effort;
                // an empty string marks "already tried, no path available".
                if (!_store.Paths.ContainsKey(name))
                    path = TryGetMainModulePath(proc);
            }
            catch { RaiseUpdated(); return; }

            if (string.IsNullOrWhiteSpace(name))
            {
                RaiseUpdated();
                return;
            }

            string day = DateTime.Now.ToString("yyyy-MM-dd");
            lock (_lock)
            {
                if (!_store.Days.TryGetValue(day, out var apps))
                    _store.Days[day] = apps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

                apps.TryGetValue(name, out long seconds);
                apps[name] = seconds + PollIntervalMs / 1000;

                if (!_store.Paths.ContainsKey(name))
                    _store.Paths[name] = path ?? string.Empty;
            }

            if (++_tick % SaveEveryTicks == 0)
                Save();

            RaiseUpdated();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WellbeingService] Sample failed: {ex.Message}");
        }
    }

    private void RaiseUpdated()
    {
        if (_syncContext != null)
            _syncContext.Post(_ => Updated?.Invoke(), null);
        else
            Updated?.Invoke();
    }

    // ── Queries ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Monday→Saturday screen time for the current week, each day carrying its
    /// per-app breakdown (apps sorted by time, descending) for the stacked chart.
    /// </summary>
    public IReadOnlyList<DayBreakdown> GetWeekBreakdown()
    {
        var today  = DateTime.Today;
        var monday = StartOfWeek(today);
        string[] labels = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

        var result = new List<DayBreakdown>(6);
        for (int i = 0; i < labels.Length; i++)
        {
            var date = monday.AddDays(i);
            string key = date.ToString("yyyy-MM-dd");

            var apps = new List<AppRow>();
            long total = 0;
            lock (_lock)
            {
                if (_store.Days.TryGetValue(key, out var dayApps))
                {
                    foreach (var (name, seconds) in dayApps)
                    {
                        if (seconds <= 0) continue;
                        _store.Paths.TryGetValue(name, out string? path);
                        apps.Add(new AppRow(name, string.IsNullOrEmpty(path) ? null : path, seconds, IsLikelyGame(name)));
                        total += seconds;
                    }
                }
            }

            apps.Sort((a, b) => b.Seconds.CompareTo(a.Seconds));
            result.Add(new DayBreakdown(labels[i], date, total, date == today, apps));
        }
        return result;
    }

    /// <summary>Applications used this week, ranked by tracked time.</summary>
    public IReadOnlyList<AppRow> GetTopApps(int max = 5)
    {
        var monday = StartOfWeek(DateTime.Today);
        var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            for (int i = 0; i < 6; i++)
            {
                string key = monday.AddDays(i).ToString("yyyy-MM-dd");
                if (!_store.Days.TryGetValue(key, out var apps)) continue;

                foreach (var (name, seconds) in apps)
                {
                    totals.TryGetValue(name, out long cur);
                    totals[name] = cur + seconds;
                }
            }
        }

        return totals
            .OrderByDescending(kv => kv.Value)
            .Take(max)
            .Select(kv =>
            {
                string? path;
                lock (_lock)
                    _store.Paths.TryGetValue(kv.Key, out path);
                return new AppRow(kv.Key, string.IsNullOrEmpty(path) ? null : path, kv.Value, IsLikelyGame(kv.Key));
            })
            .ToList();
    }

    /// <summary>Best-effort read of a process's executable path (may be denied).</summary>
    private static string? TryGetMainModulePath(Process proc)
    {
        try { return proc.MainModule?.FileName; }
        catch { return null; }
    }

    private static DateTime StartOfWeek(DateTime today)
    {
        int delta = ((int)today.DayOfWeek + 6) % 7;   // Monday = 0 … Sunday = 6
        return today.AddDays(-delta);
    }

    // ── Game detection (name heuristic) ─────────────────────────────────────

    // Only used to tag an entry with a "GAME" badge on the leaderboard — the
    // leaderboard itself lists every application. Only the process name is
    // available at sample time (reading the executable path needs elevated
    // access for many games), so games are recognised by a substring match on
    // the process name. Extend this list to catch more.
    private static readonly string[] GameHints =
    [
        "steam", "game", "riot", "valorant", "league", "cs2", "csgo", "dota",
        "fortnite", "apex", "pubg", "roblox", "minecraft", "genshin", "honkai",
        "starrail", "eldenring", "cyberpunk", "overwatch", "witcher", "gta",
        "rdr", "fifa", "efootball", "nba2k", "wow", "ffxiv", "destiny",
        "rocketleague", "rainbowsix", "diablo", "starcraft", "hearthstone",
        "battle.net", "epicgames", "gog", "ubisoft", "origin", "eaapp", "xbox",
    ];

    private static readonly string[] GameExclusions = ["steamwebhelper", "gamebar", "gameinput"];

    private static bool IsLikelyGame(string processName)
    {
        string lower = processName.ToLowerInvariant();

        foreach (string exclude in GameExclusions)
            if (lower.Contains(exclude)) return false;

        foreach (string hint in GameHints)
            if (lower.Contains(hint)) return true;

        return false;
    }

    // ── Persistence ─────────────────────────────────────────────────────────

    private void Load()
    {
        try
        {
            if (!File.Exists(_file)) return;

            string json = File.ReadAllText(_file);
            var loaded = JsonSerializer.Deserialize<WellbeingStore>(json);
            if (loaded?.Days is { Count: > 0 })
                lock (_lock) _store = loaded;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WellbeingService] Load failed: {ex.Message}");
        }
    }

    private void Save()
    {
        try
        {
            lock (_lock) PruneOldDays();

            string json;
            lock (_lock) json = JsonSerializer.Serialize(_store);

            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WellbeingService] Save failed: {ex.Message}");
        }
    }

    private void PruneOldDays()
    {
        var cutoff = DateTime.Today.AddDays(-RetainDays).ToString("yyyy-MM-dd");
        var stale  = _store.Days.Keys
            .Where(k => string.CompareOrdinal(k, cutoff) < 0)
            .ToList();

        foreach (string key in stale)
            _store.Days.Remove(key);
    }
}

/// <summary>On-disk shape of the tracker: day ("yyyy-MM-dd") → process name → seconds.</summary>
public sealed class WellbeingStore
{
    public Dictionary<string, Dictionary<string, long>> Days { get; set; } = new();

    /// <summary>Process name → executable path (empty when unknown). Used for icons.</summary>
    public Dictionary<string, string> Paths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
