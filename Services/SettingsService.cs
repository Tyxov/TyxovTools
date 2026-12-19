using System.IO;
using System.Text.Json;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON in the same data directory
/// the other modules use (%LocalAppData%\TyxovTools). Loading is tolerant: a
/// missing or unreadable file simply yields the defaults, and every value is
/// clamped to a supported range. This service never touches Windows settings.
///
/// Saves can be immediate (<see cref="Save"/>) or coalesced
/// (<see cref="SaveDebounced"/>) — the deck edits sliders and chips
/// continuously, so it hands every change here and only the last one in a
/// 300 ms window reaches the disk.
/// </summary>
public class SettingsService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>How long edits are gathered before the file is written.</summary>
    private const int DebounceMilliseconds = 300;

    private readonly string _dataDir;
    private readonly object _gate = new();

    private Timer?       _debounce;
    private AppSettings? _pending;

    public SettingsService(string? dataDirectory = null)
    {
        _dataDir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TyxovTools");
    }

    /// <summary>Raised after a debounced write lands, so listeners can re-read.</summary>
    public event Action? Saved;

    /// <summary>Shared instance backed by the real data directory.</summary>
    public static SettingsService Instance { get; } = new();

    /// <summary>Settings loaded fresh from disk. Cheap — the file is tiny.</summary>
    public static AppSettings Current => Instance.Load();

    public string DataDirectory => _dataDir;
    public string SettingsPath  => Path.Combine(_dataDir, "settings.json");

    /// <summary>
    /// Edits the stored settings in place and schedules a coalesced save, so a
    /// caller can change one leaf without re-serialising the whole object.
    /// </summary>
    public void Update(Action<AppSettings> edit)
    {
        var settings = Load();
        edit(settings);
        SaveDebounced(settings);
    }

    /// <summary>Queues a write; only the last call in a quiet 300 ms window lands.</summary>
    public void SaveDebounced(AppSettings settings)
    {
        lock (_gate)
        {
            _pending = settings;

            if (_debounce is null)
            {
                _debounce = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            }

            _debounce.Change(DebounceMilliseconds, Timeout.Infinite);
        }
    }

    /// <summary>Writes any queued change now. Safe to call when nothing is queued.</summary>
    public void Flush()
    {
        AppSettings? pending;
        lock (_gate)
        {
            pending  = _pending;
            _pending = null;
        }

        if (pending is null) return;

        if (Save(pending, out _))
            Saved?.Invoke();
    }

    public void Dispose()
    {
        Flush();

        lock (_gate)
        {
            _debounce?.Dispose();
            _debounce = null;
        }
    }

    /// <summary>Reads the settings file, falling back to defaults on any problem.</summary>
    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return AppSettings.CreateDefault();

            string json = File.ReadAllText(SettingsPath);
            var loaded  = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return (loaded ?? AppSettings.CreateDefault()).Normalized();
        }
        catch
        {
            return AppSettings.CreateDefault();
        }
    }

    /// <summary>Writes the settings file. Returns false and a reason on failure.</summary>
    public bool Save(AppSettings settings, out string? error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(_dataDir);
            string json = JsonSerializer.Serialize(settings.Normalized(), JsonOptions);
            File.WriteAllText(SettingsPath, json);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Overwrites the settings file with the built-in defaults.</summary>
    public bool Reset(out string? error) => Save(AppSettings.CreateDefault(), out error);

    /// <summary>
    /// Returns the HUD and voice changer to their shipped defaults, leaving
    /// every other module's preferences alone.
    /// </summary>
    public void ResetDeck() => Update(settings =>
    {
        settings.Hud   = new HudSettings();
        settings.Voice = new VoiceSettings();
    });
}
