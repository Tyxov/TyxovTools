using System.IO;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace TyxovTools.Services;

/// <summary>
/// One read of whatever the machine is currently playing, flattened into plain
/// .NET types so the window never has to hold a live WinRT session.
/// </summary>
public sealed class MediaSnapshot
{
    /// <summary>False when Windows reports no media session at all.</summary>
    public bool HasSession { get; init; }

    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public bool IsPlaying { get; init; }
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }

    /// <summary>Frozen artwork, or null when the source has none.</summary>
    public BitmapImage? Artwork { get; init; }
}

/// <summary>
/// Thin wrapper over the Windows media transport (GSMTC) so the desktop music
/// HUD can read the now-playing track and drive it without caring which app
/// owns playback — Spotify, a browser, Groove, anything that reports a session.
///
/// The manager is requested once and then reused; every call is marshalled onto
/// the UI thread by the caller, since the WinRT session objects are not agile.
/// </summary>
public sealed class MediaSessionService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;

    /// <summary>Track key of the last artwork read, so we only decode art on a change.</summary>
    private string _artKey = "";
    private BitmapImage? _artwork;

    /// <summary>
    /// Acquires the system session manager. Returns false when the OS denies it
    /// (or the API is unavailable), so the HUD can sit in its idle state.
    /// </summary>
    public async Task<bool> ConnectAsync()
    {
        if (_manager is not null)
            return true;

        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            return _manager is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Reads the current session, or null when the manager is unavailable.</summary>
    public async Task<MediaSnapshot?> ReadAsync()
    {
        if (_manager is null && !await ConnectAsync())
            return null;

        var session = _manager!.GetCurrentSession();
        if (session is null)
            return new MediaSnapshot { HasSession = false };

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            string title = string.IsNullOrWhiteSpace(props.Title) ? "Unknown track" : props.Title;
            string artist = props.Artist ?? "";

            // The artwork is an image decode, so only redo it when the track
            // actually changes — polling every second would churn the GC.
            string artKey = title + "|" + artist;
            if (artKey != _artKey)
            {
                _artKey = artKey;
                _artwork = await ReadArtworkAsync(props.Thumbnail);
            }

            return new MediaSnapshot
            {
                HasSession = true,
                Title = title,
                Artist = artist,
                IsPlaying = playback?.PlaybackStatus ==
                            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                Position = timeline.Position,
                // EndTime is the track length; a live stream reports zero.
                Duration = timeline.EndTime > timeline.StartTime
                    ? timeline.EndTime - timeline.StartTime
                    : TimeSpan.Zero,
                Artwork = _artwork
            };
        }
        catch
        {
            return new MediaSnapshot { HasSession = false };
        }
    }

    /// <summary>
    /// Pauses whatever Windows is playing. Used when the local folder takes
    /// over, so YouTube Music and co. never play underneath the local track.
    /// </summary>
    public void Pause()
    {
        try { _ = _manager?.GetCurrentSession()?.TryPauseAsync(); }
        catch { /* source went away mid-press */ }
    }

    /// <summary>Moves the system session playhead. WinRT wants 100-ns ticks.</summary>
    public void Seek(TimeSpan position)
    {
        try { _ = _manager?.GetCurrentSession()?.TryChangePlaybackPositionAsync(position.Ticks); }
        catch { /* source went away or does not support seeking */ }
    }

    public void TogglePlayPause()
    {
        try { _ = _manager?.GetCurrentSession()?.TryTogglePlayPauseAsync(); }
        catch { /* source went away mid-press */ }
    }

    public void SkipNext()
    {
        try { _ = _manager?.GetCurrentSession()?.TrySkipNextAsync(); }
        catch { /* source went away mid-press */ }
    }

    public void SkipPrevious()
    {
        try { _ = _manager?.GetCurrentSession()?.TrySkipPreviousAsync(); }
        catch { /* source went away mid-press */ }
    }

    /// <summary>
    /// Copies the album art out of the WinRT stream by hand. The
    /// WindowsRuntimeStream interop helpers are not part of the modern
    /// projection, so a DataReader into a MemoryStream is the portable route.
    /// </summary>
    private static async Task<BitmapImage?> ReadArtworkAsync(IRandomAccessStreamReference? reference)
    {
        if (reference is null)
            return null;

        try
        {
            using var source = await reference.OpenReadAsync();
            var size = (uint)source.Size;
            if (size == 0)
                return null;

            var bytes = new byte[size];
            using (var reader = new DataReader(source))
            {
                await reader.LoadAsync(size);
                reader.ReadBytes(bytes);
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = new MemoryStream(bytes, writable: false);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
