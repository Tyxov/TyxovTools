using System.IO;
using System.Windows.Controls;

namespace TyxovTools.Services;

/// <summary>
/// Plays the media files sitting in one user-chosen folder through a hidden
/// <see cref="MediaElement"/>. This is the "local" source for the desktop music
/// island: when a folder is loaded and a file is playing, the island mirrors
/// this instead of the Windows media session.
///
/// The folder is scanned once on load and kept as a flat, alphabetically sorted
/// list, so next/previous simply walk it and wrap around at the ends.
/// </summary>
public sealed class LocalMediaPlayer
{
    /// <summary>Extensions the island will list. MP4 first — that is the ask.</summary>
    private static readonly string[] SupportedExtensions =
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".wmv",
        ".mp3", ".m4a", ".wav", ".flac", ".aac", ".wma",
    };

    private readonly MediaElement _element;
    private readonly List<string> _files = new();
    private int _index = -1;
    private bool _isPlaying;

    public LocalMediaPlayer(MediaElement element)
    {
        _element = element;
        _element.MediaEnded += OnMediaEnded;
    }

    /// <summary>The folder currently loaded, or an empty string.</summary>
    public string Folder { get; private set; } = "";

    public bool HasFiles => _files.Count > 0;

    /// <summary>True while a file from the folder is queued (playing or paused).</summary>
    public bool IsActive => _index >= 0 && _index < _files.Count;

    public bool IsPlaying => _isPlaying;

    public int Count => _files.Count;

    /// <summary>Scans the folder for supported media. Nothing plays until Play is called.</summary>
    public void LoadFolder(string folder)
    {
        Folder = folder ?? "";
        _files.Clear();
        _index = -1;
        _isPlaying = false;

        try
        {
            if (!Directory.Exists(Folder)) return;

            _files.AddRange(
                Directory.EnumerateFiles(Folder, "*.*", SearchOption.TopDirectoryOnly)
                         .Where(IsSupported)
                         .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase));
        }
        catch
        {
            // An unreadable folder just yields an empty list.
        }
    }

    /// <summary>Starts the first file in the folder. No-op when the folder is empty.</summary>
    public void PlayFirst() => PlayAt(0);

    public void TogglePlayPause()
    {
        if (!IsActive)
        {
            PlayFirst();
            return;
        }

        if (_isPlaying)
        {
            _element.Pause();
            _isPlaying = false;
        }
        else
        {
            _element.Play();
            _isPlaying = true;
        }
    }

    public void Next()
    {
        if (_files.Count == 0) return;
        PlayAt((_index + 1) % _files.Count);
    }

    public void Previous()
    {
        if (_files.Count == 0) return;

        // Mirrors the usual player rule: restart the track unless we are already
        // a few seconds in, in which case step back to the previous file.
        if (IsActive && _element.Position > TimeSpan.FromSeconds(3))
        {
            PlayAt(_index);
            return;
        }

        PlayAt((_index - 1 + _files.Count) % _files.Count);
    }

    public void Stop()
    {
        try { _element.Stop(); } catch { /* nothing queued */ }
        _isPlaying = false;
        _index = -1;
    }

    /// <summary>Moves the playhead of the loaded file. Playback state is kept.</summary>
    public void Seek(TimeSpan position)
    {
        try { _element.Position = position; } catch { /* nothing queued */ }
    }

    /// <summary>File name without extension, or an empty string when idle.</summary>
    public string Title => IsActive ? Path.GetFileNameWithoutExtension(_files[_index]) : "";

    /// <summary>Folder name, shown as the island's second line, or an empty string.</summary>
    public string Subtitle =>
        IsActive ? Path.GetFileName(Folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                 : "";

    public TimeSpan Position => _element.Position;

    /// <summary>Track length, or zero until the media has opened.</summary>
    public TimeSpan Duration =>
        _element.NaturalDuration.HasTimeSpan ? _element.NaturalDuration.TimeSpan : TimeSpan.Zero;

    private void PlayAt(int index)
    {
        if (index < 0 || index >= _files.Count) return;

        _index = index;
        try
        {
            _element.Source = new Uri(_files[index]);
            _element.Play();
            _isPlaying = true;
        }
        catch
        {
            // Unsupported container — leave it paused rather than crashing the HUD.
            _isPlaying = false;
        }
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        // Wrap to the next file; a single-file folder just stops.
        if (_files.Count > 1) Next();
        else _isPlaying = false;
    }

    private static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
