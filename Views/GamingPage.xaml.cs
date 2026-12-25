using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using TyxovTools.Services;
using TyxovTools.ViewModels;

namespace TyxovTools.Views;

public partial class GamingPage : Page
{
    private readonly YouTubeDownloaderService _downloader = new();
    private readonly ObservableCollection<DownloadItemViewModel> _queue = new();

    private CancellationTokenSource? _downloadCts;
    private bool _pumpRunning;
    private bool _deckOpen;
    private DownloadKind _deckKind = DownloadKind.Audio;

    public GamingPage()
    {
        InitializeComponent();

        DownloadQueue.ItemsSource = _queue;
        DownloadFolderText.Text = DownloadFolderFor(_deckKind);
        Unloaded += (_, _) => _downloadCts?.Cancel();

        // The loader is a self-starting flipbook, but it is hidden until a game
        // is launching, so park it on load and drive it from the launch state:
        // letting it tick behind a hidden curtain would burn a render-priority
        // timer for nothing.
        if (DataContext is GamingViewModel games)
        {
            games.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(GamingViewModel.IsLaunching)) return;

                if (games.IsLaunching) LaunchLoader.Play();
                else LaunchLoader.Stop();
            };

            Loaded += (_, _) => Dispatcher.BeginInvoke(
                new Action(() => { if (!games.IsLaunching) LaunchLoader.Stop(); }),
                DispatcherPriority.Background);
        }
    }

    // The hero "Optimize now" / "Free up space" buttons live inside this Page,
    // which is hosted in a Frame. A RelativeSource-AncestorType=Window binding
    // can fail to resolve across the Frame boundary, so navigation is handled
    // in code-behind instead: grab the MainViewModel from the host window and
    // set CurrentPage, which MainWindow observes to swap the visible page.
    private void NavigateTo(string page)
    {
        if (Window.GetWindow(this) is { DataContext: MainViewModel vm })
            vm.CurrentPage = page;
    }

    private void OnOptimizeNowClick(object sender, RoutedEventArgs e) => NavigateTo("Optimizer");
    private void OnFreeUpSpaceClick(object sender, RoutedEventArgs e) => NavigateTo("Cleaner");

    // The music island is its own top-level window, so it is toggled straight
    // from the header rather than routed through navigation.
    private void OnMusicHudClick(object sender, RoutedEventArgs e) => MusicHudWindow.Toggle();

    // ── Downloader deck ─────────────────────────────────────────────────────

    /// <summary>
    /// Where a link lands: the remembered folder for that kind, else its own
    /// sub-folder under the Windows media library — music under
    /// Music\TyxovMusicDownloads, video under Videos\TyxovVideoDownloads.
    /// </summary>
    private string DownloadFolderFor(DownloadKind kind)
    {
        var settings = SettingsService.Current;
        string saved = kind == DownloadKind.Video
            ? settings.VideoDownloadFolder
            : settings.DownloadFolder;

        if (!string.IsNullOrWhiteSpace(saved))
            return saved;

        return kind == DownloadKind.Video
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                           "TyxovVideoDownloads")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                           "TyxovMusicDownloads");
    }

    private void OnDownloaderToggleClick(object sender, RoutedEventArgs e) => ToggleDeck(DownloadKind.Audio);

    private void OnVideoDownloaderToggleClick(object sender, RoutedEventArgs e) => ToggleDeck(DownloadKind.Video);

    /// <summary>
    /// One deck serves both tools. Pressing the same tile again folds it shut;
    /// pressing the other tile switches the deck between MP3 and MP4 and keeps
    /// it open, so the header pair behaves like one control with two modes.
    /// </summary>
    private void ToggleDeck(DownloadKind kind)
    {
        if (_deckOpen && _deckKind == kind)
        {
            SetDeck(false);
            return;
        }

        _deckKind = kind;
        SetDeck(true);
    }

    /// <summary>Retitles the deck for the MP3 or MP4 tool.</summary>
    private void ApplyDeckKind()
    {
        bool video = _deckKind == DownloadKind.Video;

        DownloaderTitle.Text    = video ? "Video downloader" : "Music downloader";
        DownloaderSubtitle.Text = video
            ? "Paste a YouTube link to save as MP4"
            : "Paste a YouTube or YouTube Music link";
        DownloadActionLabel.Text = video ? "Download MP4" : "Download MP3";

        string glyph = video ? "\uE714" : "\uE896";
        DownloaderGlyph.Text     = glyph;
        DownloadActionGlyph.Text = glyph;

        if (TryFindResource(video ? "IconTileBlue" : "IconTileRed") is Brush brush)
            DownloaderGlyph.Foreground = brush;

        DownloadFolderText.Text = DownloadFolderFor(_deckKind);
    }

    /// <summary>
    /// Drops the deck out of the header, or tucks it back. Two motions at once
    /// — it slides down and fades in — so it reads as emerging from behind the
    /// button rather than blinking on.
    /// </summary>
    private void SetDeck(bool open)
    {
        _deckOpen = open;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        double seconds = open ? 0.28 : 0.2;

        if (open)
        {
            ApplyDeckKind();
            DownloaderPanel.Visibility = Visibility.Visible;
        }

        var fade = new DoubleAnimation(open ? 1 : 0, TimeSpan.FromSeconds(seconds))
        {
            EasingFunction = ease,
        };

        if (!open)
        {
            // Collapse only after the exit finishes, so the deck is never left
            // floating invisible over the hero card.
            fade.Completed += (_, _) => DownloaderPanel.Visibility = Visibility.Collapsed;
        }

        DownloaderPanel.BeginAnimation(OpacityProperty, fade);
        DownloaderSlide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(open ? 0 : -28, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = ease,
            });
    }

    /// <summary>
    /// Queues the pasted link instead of downloading it straight away, so the
    /// box is free for the next one immediately. The queue is drained one link
    /// at a time by <see cref="PumpQueueAsync"/>.
    /// </summary>
    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        string url = DownloadLinkBox.Text.Trim();

        if (!YouTubeDownloaderService.IsSupportedLink(url))
        {
            ShowStatus("Paste a full YouTube or YouTube Music link first.");
            return;
        }

        _queue.Add(new DownloadItemViewModel(url, _deckKind));
        DownloadQueueGroup.Visibility = Visibility.Visible;

        DownloadLinkBox.Clear();
        DownloadLinkBox.Focus();

        ShowStatus(_deckKind == DownloadKind.Video
            ? "Queued for MP4 — paste another link any time."
            : "Queued — paste another link any time.");

        _ = PumpQueueAsync();
    }

    /// <summary>
    /// Runs queued links in order, one at a time. A second call while the pump
    /// is alive is a no-op: the running loop picks up anything added later.
    /// </summary>
    private async Task PumpQueueAsync()
    {
        if (_pumpRunning) return;

        _pumpRunning = true;
        DownloadButton.IsEnabled = false;

        try
        {
            while (NextPending() is { } item)
            {
                item.State = DownloadState.Running;
                item.Message = "Starting";

                _downloadCts = new CancellationTokenSource();

                CancelDownloadButton.Visibility = Visibility.Visible;
                OpenFolderButton.Visibility = Visibility.Collapsed;

                var progress = new Progress<DownloadProgress>(report =>
                {
                    item.Percent = Math.Clamp(report.Percent, 0, 100);

                    // Two different things report progress: the one-time tool
                    // fetch and the track itself. The tool fetch owns the top
                    // bar, the track owns its own row.
                    if (_downloader.IsBusy && report.Status.Contains("one time"))
                    {
                        DownloadProgressGroup.Visibility = Visibility.Visible;
                        DownloadProgressBar.Value = item.Percent;
                        DownloadStatusText.Text = report.Status;
                    }
                    else
                    {
                        item.Message = report.Status;
                    }
                });

                var result = await _downloader.DownloadAsync(
                    item.Url, DownloadFolderFor(item.Kind), item.Kind, progress, _downloadCts.Token);

                if (result.Ok)
                {
                    item.State = DownloadState.Done;
                    item.Percent = 100;
                    item.Message = result.Message;
                    OpenFolderButton.Visibility = Visibility.Visible;
                }
                else
                {
                    item.State = DownloadState.Failed;
                    item.Percent = 0;
                    item.Message = result.Message;
                }

                _downloadCts?.Dispose();
                _downloadCts = null;
            }
        }
        finally
        {
            _pumpRunning = false;
            DownloadButton.IsEnabled = true;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            DownloadProgressGroup.Visibility = Visibility.Collapsed;
        }
    }

    private DownloadItemViewModel? NextPending()
    {
        foreach (var item in _queue)
            if (item.State == DownloadState.Pending) return item;

        return null;
    }

    private void OnCancelDownloadClick(object sender, RoutedEventArgs e)
    {
        // Stops the link in flight and drops everything still waiting, so the
        // queue is genuinely idle after a cancel.
        _downloadCts?.Cancel();

        foreach (var item in _queue.Where(i => i.State == DownloadState.Pending).ToList())
            _queue.Remove(item);

        ShowStatus("Cancelled.");
    }

    private void OnRemoveQueueItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DownloadItemViewModel item })
            _queue.Remove(item);
    }

    private void OnChangeDownloadFolderClick(object sender, RoutedEventArgs e)
    {
        string current = DownloadFolderFor(_deckKind);

        var dialog = new OpenFolderDialog
        {
            Title = _deckKind == DownloadKind.Video
                ? "Choose where downloaded videos are saved"
                : "Choose where downloaded tracks are saved",
        };

        if (Directory.Exists(current))
            dialog.InitialDirectory = current;

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        string folder = dialog.FolderName;
        if (string.IsNullOrWhiteSpace(folder)) return;

        var settings = SettingsService.Current;
        if (_deckKind == DownloadKind.Video)
            settings.VideoDownloadFolder = folder;
        else
            settings.DownloadFolder = folder;

        SettingsService.Instance.Save(settings, out _);

        DownloadFolderText.Text = folder;
    }

    private void OnOpenDownloadFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string folder = DownloadFolderFor(_deckKind);
            if (Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
        }
        catch
        {
            // Explorer refused to open — nothing useful to report here.
        }
    }

    private void ShowStatus(string message)
    {
        DownloadProgressGroup.Visibility = Visibility.Visible;
        DownloadProgressBar.Value = 0;
        DownloadStatusText.Text = message;
    }
}
