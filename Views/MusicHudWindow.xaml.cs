using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using TyxovTools.Services;

namespace TyxovTools.Views;

/// <summary>
/// The desktop music island: a chrome-less, always-on-top pill that hangs flush
/// from the top centre of the work area and mirrors whatever Windows is playing.
///
/// It has two sources. By default it reads the Windows media session (GSMTC), so
/// Spotify, a browser or Groove drive it. Once the user picks a folder, the local
/// player takes over and next/previous walk the files in that folder instead.
///
/// It is deliberately ownerless so it survives minimizing the main window, and
/// it is created on demand by <see cref="Toggle"/> — the Game Space header
/// button calls that, so there is only ever one island on screen.
/// </summary>
public partial class MusicHudWindow : Window
{
    private static MusicHudWindow? _current;

    private readonly MediaSessionService _media = new();
    private readonly LocalMediaPlayer _local;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _progressTimer;

    /// <summary>Fires after five unhovered seconds, then tucks the bar away.</summary>
    private readonly DispatcherTimer _idleTimer;

    /// <summary>True while the bar is tucked into the top edge, dimmed.</summary>
    private bool _dormant;

    /// <summary>The equaliser storyboard, paused whenever nothing is playing.</summary>
    private Storyboard? _equalizer;
    private bool _equalizerRunning;

    /// <summary>True while we paint the scrubber from the source, not the user.</summary>
    private bool _updatingScrubber;

    /// <summary>True from the moment the user grabs the scrubber until the mouse is up.</summary>
    private bool _scrubbing;

    // Session playhead, sampled once a second. Between polls the position is
    // extrapolated from the clock so the scrubber glides instead of ticking.
    private TimeSpan _duration = TimeSpan.Zero;
    private TimeSpan _basePosition = TimeSpan.Zero;
    private DateTime _baseTimestamp = DateTime.UtcNow;
    private bool _playing;

    /// <summary>Title+artist of the last paint, so a track change can be animated once.</summary>
    private string _trackKey = "";

    private MusicHudWindow()
    {
        InitializeComponent();

        _local = new LocalMediaPlayer(Media);

        // Session state (track, artwork, play/pause) only needs a lazy poll.
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await RefreshAsync();

        // The scrubber needs to tick faster or it visibly steps once a second.
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _progressTimer.Tick += (_, _) => TickProgress();

        // Rest state: five seconds without the pointer over the bar and it
        // tucks up into the screen edge, dimmed, until it is clicked again.
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _idleTimer.Tick += (_, _) => GoDormant();

        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _timer.Stop();
            _progressTimer.Stop();
            _idleTimer.Stop();
            _local.Stop();
            _current = null;
        };
    }

    /// <summary>Opens the island, or closes it when it is already up.</summary>
    public static void Toggle()
    {
        if (_current is { IsVisible: true })
        {
            _current.Dismiss();
            return;
        }

        _current = new MusicHudWindow();
        _current.Show();
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // Pin flush to the top centre of the work area (no gap) so the island
        // reads as attached to the desktop edge rather than floating under it.
        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - Width) / 2;
        Top = work.Top;

        _equalizer = TryFindResource("Equalizer") as Storyboard;

        // Hovering keeps the bar awake; leaving it starts the idle countdown.
        Island.MouseEnter += OnIslandEnter;
        Island.MouseLeave += OnIslandLeave;
        Island.PreviewMouseLeftButtonDown += OnIslandClick;

        OpenSavedFolder();

        // Entrance: the bar is already parked above the screen edge, so it
        // simply slides down into place while fading in.
        Island.Opacity = 0;
        SlideTo(0, 0.42);
        FadeTo(1, 0.34);

        await RefreshAsync();
        _timer.Start();
        _progressTimer.Start();
        _idleTimer.Start();
    }

    /// <summary>True from the moment the bar starts sliding away until it closes.</summary>
    private bool _dismissing;

    /// <summary>
    /// Slides the bar back up above the screen edge, then closes. Used by both
    /// the header button (a second press) and the bar's own dismiss button.
    /// </summary>
    private void Dismiss()
    {
        if (_dismissing) return;

        _dismissing = true;
        _timer.Stop();
        _progressTimer.Stop();
        _idleTimer.Stop();

        SlideTo(-72, 0.3);

        var fade = new DoubleAnimation(0, TimeSpan.FromSeconds(0.28))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) => Close();
        Island.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    // ── Rest / wake ─────────────────────────────────────────────────────────

    private void OnIslandEnter(object sender, MouseEventArgs e)
    {
        _idleTimer.Stop();

        // A tucked bar does not spring open on hover — a click is the only way
        // back, so the pointer drifting past the desktop edge cannot wake it.
        if (!_dormant)
            SetDeck(true);
    }

    private void OnIslandLeave(object sender, MouseEventArgs e)
    {
        SetDeck(false);

        if (!_dormant)
            _idleTimer.Start();
    }

    /// <summary>Tucks the bar up into the screen edge, leaving a thin lit lip.</summary>
    private void GoDormant()
    {
        // Never vanish under the pointer, and never twice.
        if (_dormant || Island.IsMouseOver || Island.IsMouseDirectlyOver)
            return;

        _dormant = true;
        SetDeck(false);
        SlideTo(-58, 0.55);
        FadeTo(0.35, 0.55);
    }

    /// <summary>Brings the bar back from its tucked state.</summary>
    private void Wake()
    {
        if (!_dormant) return;

        _dormant = false;
        SlideTo(0, 0.45);
        FadeTo(1, 0.4);

        // The pointer is on the bar (that is how it was clicked), so open it.
        SetDeck(true);
    }

    /// <summary>
    /// A click on a bar that is only peeking out is a "show me" gesture, not a
    /// transport press — so it wakes the bar and swallows the click.
    /// </summary>
    private void OnIslandClick(object sender, MouseButtonEventArgs e)
    {
        if (!_dormant) return;

        _idleTimer.Stop();
        Wake();
        e.Handled = true;
    }

    /// <summary>
    /// Drops the deck out of the bar's own body. Longer, eased both ways so the
    /// motion settles like a sheet rather than snapping; the width never
    /// changes, so the bar stays centred.
    /// </summary>
    private void SetDeck(bool open)
    {
        double seconds = open ? 0.34 : 0.32;

        Island.BeginAnimation(HeightProperty, Rise(open ? 174 : 66, seconds));
        Extras.BeginAnimation(HeightProperty, Rise(open ? 108 : 0, seconds));
        Extras.BeginAnimation(OpacityProperty, Rise(open ? 1 : 0, open ? 0.26 : 0.2));
    }

    private static DoubleAnimation Rise(double to, double seconds) =>
        new(to, TimeSpan.FromSeconds(seconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

    private void SlideTo(double y, double seconds) =>
        Slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(y, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

    private void FadeTo(double opacity, double seconds) =>
        Island.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(opacity, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

    /// <summary>
    /// Opening the island is the request to play, so this loads the folder the
    /// user chose and starts the first file straight away. With nothing chosen
    /// yet it falls back to the Windows Music library.
    /// </summary>
    private void OpenSavedFolder()
    {
        var folder = SettingsService.Current.MusicFolder;

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            folder = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return;

        _local.LoadFolder(folder);

        if (_local.HasFiles)
            StartLocal();
    }

    // ── State → island ──────────────────────────────────────────────────────

    private async Task RefreshAsync()
    {
        // A loaded local folder owns the island until the window closes.
        if (_local.IsActive)
        {
            ApplyLocal();
            return;
        }

        var snapshot = await _media.ReadAsync();
        if (snapshot is null)
        {
            ShowIdle("Music unavailable", "Windows media services did not respond");
            return;
        }

        if (!snapshot.HasSession)
        {
            ShowIdle("Nothing playing", "Start a track in any player");
            return;
        }

        var key = snapshot.Title + "|" + snapshot.Artist;
        bool changed = key != _trackKey;
        _trackKey = key;

        TitleText.Text = snapshot.Title;
        ArtistText.Text = string.IsNullOrWhiteSpace(snapshot.Artist) ? "Unknown artist" : snapshot.Artist;

        if (changed)
            AnimateTrackChange();

        SetArtwork(snapshot.Artwork, changed);
        SetPlayState(snapshot.IsPlaying);

        // Re-anchor the extrapolation window on every poll.
        _duration = snapshot.Duration;
        _basePosition = snapshot.Position;
        _baseTimestamp = DateTime.UtcNow;
        _playing = snapshot.IsPlaying;

        SetProgress(snapshot.Position, snapshot.Duration);
    }

    /// <summary>Paints the island from the local folder player.</summary>
    private void ApplyLocal()
    {
        var title = _local.Title;
        bool changed = title != _trackKey;
        _trackKey = title;

        TitleText.Text = title;
        ArtistText.Text = string.IsNullOrWhiteSpace(_local.Subtitle) ? "Local folder" : _local.Subtitle;

        if (changed)
        {
            AnimateTrackChange();
            // Local files carry no cover art, so reset to the gradient note.
            SetArtwork(null, true);
        }

        _duration = _local.Duration;
        _playing = _local.IsPlaying;

        SetPlayState(_local.IsPlaying);
        SetProgress(_local.Position, _local.Duration);
    }

    /// <summary>Fast tick that keeps the scrubber moving between the 1s polls.</summary>
    private void TickProgress()
    {
        // Never move the puck under the user's finger.
        if (_scrubbing) return;

        if (_local.IsActive)
        {
            SetProgress(_local.Position, _local.Duration);
            SetPlayState(_local.IsPlaying);
            return;
        }

        if (!_playing || _duration <= TimeSpan.Zero) return;

        var elapsed = DateTime.UtcNow - _baseTimestamp;
        var position = _basePosition + elapsed;
        if (position > _duration) position = _duration;

        SetProgress(position, _duration);
    }

    private void SetProgress(TimeSpan position, TimeSpan duration)
    {
        PositionText.Text = Format(position);
        DurationText.Text = Format(duration);

        if (_scrubbing) return;

        // The scrubber runs in seconds, so a seek is just the value itself.
        var length = Math.Max(duration.TotalSeconds, 0.001);
        _updatingScrubber = true;
        Scrubber.Maximum = length;
        Scrubber.Value = Math.Clamp(position.TotalSeconds, 0, length);
        _updatingScrubber = false;
    }

    private void ShowIdle(string title, string subtitle)
    {
        bool changed = _trackKey != "idle";
        _trackKey = "idle";

        TitleText.Text = title;
        ArtistText.Text = subtitle;
        SetArtwork(null, changed);
        SetPlayState(false);

        _duration = TimeSpan.Zero;
        _playing = false;
        SetProgress(TimeSpan.Zero, TimeSpan.Zero);
    }

    private void SetArtwork(System.Windows.Media.Imaging.BitmapImage? art, bool changed)
    {
        if (art is null)
        {
            ArtFallback.Opacity = 1;
            ArtImage.Opacity = 0;
            ArtImage.Source = null;
            return;
        }

        if (!ReferenceEquals(ArtImage.Source, art))
        {
            ArtImage.Source = art;
            ArtImage.Opacity = 0;
            changed = true;
        }

        ArtFallback.Opacity = 0;
        if (changed)
            Animate(ArtImage, UIElement.OpacityProperty, 0, 1, 0.35);
    }

    private void SetPlayState(bool isPlaying)
    {
        // Segoe MDL2: E769 is the pause glyph, E768 the play one.
        var glyph = isPlaying ? "\uE769" : "\uE768";
        PlayButton.Content = glyph;

        SetEqualizer(isPlaying);
    }

    /// <summary>Breathes the little equaliser only while something is playing.</summary>
    private void SetEqualizer(bool playing)
    {
        if (_equalizer is null || playing == _equalizerRunning)
            return;

        _equalizerRunning = playing;
        try
        {
            if (playing) _equalizer.Begin(this, isControllable: true);
            else _equalizer.Stop(this);
        }
        catch
        {
            // Name resolution inside the storyboard failed — the bar still works.
        }
    }

    /// <summary>Fades the info block and cover in whenever the track changes.</summary>
    private void AnimateTrackChange()
    {
        TrackInfo.Opacity = 0;
        Animate(TrackInfo, UIElement.OpacityProperty, 0, 1, 0.3);
    }

    private static void Animate(UIElement target, DependencyProperty property,
                                double from, double to, double seconds)
    {
        var animation = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        target.BeginAnimation(property, animation);
    }

    private static string Format(TimeSpan value) =>
        value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";

    // ── Transport ───────────────────────────────────────────────────────────

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        // A folder is loaded but nothing has started yet: play the library, and
        // silence whatever Windows was playing so the two never overlap.
        if (_local.HasFiles && !_local.IsActive)
        {
            StartLocal();
            ApplyLocal();
            return;
        }

        if (_local.IsActive)
        {
            _local.TogglePlayPause();
            ApplyLocal();
            return;
        }

        _media.TogglePlayPause();
        // Give the source a beat to publish the new status before re-reading it.
        await Task.Delay(300);
        await RefreshAsync();
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_local.IsActive)
        {
            _local.Next();
            ApplyLocal();
            return;
        }

        _media.SkipNext();
        await Task.Delay(400);
        await RefreshAsync();
    }

    private async void OnPreviousClick(object sender, RoutedEventArgs e)
    {
        if (_local.IsActive)
        {
            _local.Previous();
            ApplyLocal();
            return;
        }

        _media.SkipPrevious();
        await Task.Delay(400);
        await RefreshAsync();
    }

    // ── Local folder ────────────────────────────────────────────────────────

    /// <summary>
    /// Picks the folder the island plays from. The choice is remembered, and the
    /// first file starts straight away so a tap is all it takes.
    /// </summary>
    private void OnPickFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose a folder of MP4 / media files",
        };

        if (Directory.Exists(_local.Folder))
            dialog.InitialDirectory = _local.Folder;

        if (dialog.ShowDialog(this) != true)
            return;

        string folder = dialog.FolderName;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return;

        var settings = SettingsService.Current;
        settings.MusicFolder = folder;
        SettingsService.Instance.Save(settings, out _);

        _local.LoadFolder(folder);

        if (_local.HasFiles)
        {
            StartLocal();
            _trackKey = "";   // force the change animation on the first file
            ApplyLocal();
        }
        else
        {
            // Nothing playable found — say so instead of silently doing nothing.
            _trackKey = "idle";
            TitleText.Text = "No media found";
            ArtistText.Text = "No MP4 or audio files in that folder";
        }
    }

    /// <summary>
    /// Hands playback to the local library. The system session is paused first,
    /// so YouTube Music / Spotify never keep playing underneath the folder.
    /// </summary>
    private void StartLocal()
    {
        _media.Pause();
        _local.PlayFirst();
    }

    // ── Scrubber ────────────────────────────────────────────────────────────

    private void OnScrubberDown(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        _scrubbing = true;

    private void OnScrubberValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // Ignore the value we pushed in ourselves while painting the position.
        if (_updatingScrubber || PositionText is null) return;

        // Live preview of where the puck is, even before the mouse is released.
        PositionText.Text = Format(TimeSpan.FromSeconds(Math.Max(0, e.NewValue)));
    }

    private void OnScrubberUp(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        FinishScrub();

    /// <summary>Belt and braces: a release outside the bar still ends the scrub.</summary>
    private void OnScrubberLostCapture(object sender, System.Windows.Input.MouseEventArgs e) =>
        FinishScrub();

    private void FinishScrub()
    {
        if (!_scrubbing) return;

        _scrubbing = false;
        SeekTo(Scrubber.Value);
    }

    /// <summary>Moves the playhead of whichever source owns the bar.</summary>
    private void SeekTo(double seconds)
    {
        var position = TimeSpan.FromSeconds(Math.Max(0, seconds));

        if (_local.IsActive)
        {
            _local.Seek(position);
        }
        else
        {
            _media.Seek(position);
            // Restart the extrapolation window from the new spot.
            _basePosition = position;
            _baseTimestamp = DateTime.UtcNow;
        }

        PositionText.Text = Format(position);
    }

    /// <summary>Dismisses the bar; the Game Space header button brings it back.</summary>
    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();
}
