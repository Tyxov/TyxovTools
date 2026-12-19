namespace TyxovTools.ViewModels;

/// <summary>Where one queued link is in its life.</summary>
public enum DownloadState
{
    Pending,
    Running,
    Done,
    Failed,
}

/// <summary>
/// One row of the music downloader's queue. The deck keeps a list of these so
/// another link can be pasted while the current one is still downloading; the
/// page drains the list one at a time.
/// </summary>
public sealed class DownloadItemViewModel : BaseViewModel
{
    private DownloadState _state = DownloadState.Pending;
    private double _percent;
    private string _message = "Waiting";

    public DownloadItemViewModel(string url) => Url = url;

    /// <summary>The full link, used when the download starts.</summary>
    public string Url { get; }

    /// <summary>Shortened link, so a long YouTube URL never stretches the row.</summary>
    public string Display
    {
        get
        {
            string text = Url;

            int scheme = text.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) text = text[(scheme + 3)..];

            if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                text = text[4..];

            return text.Length <= 52 ? text : text[..51] + "…";
        }
    }

    public DownloadState State
    {
        get => _state;
        set
        {
            if (!SetField(ref _state, value)) return;

            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(Glyph));
            OnPropertyChanged(nameof(PercentText));
        }
    }

    /// <summary>True while the row is still queued — the only state the row can be removed in.</summary>
    public bool IsPending => _state == DownloadState.Pending;

    public double Percent
    {
        get => _percent;
        set
        {
            if (SetField(ref _percent, value)) OnPropertyChanged(nameof(PercentText));
        }
    }

    /// <summary>Read-out pinned to the right of the row; blank unless running.</summary>
    public string PercentText => _state == DownloadState.Running ? $"{_percent:0}%" : "";

    /// <summary>Second line: what the row is doing right now.</summary>
    public string Message
    {
        get => _message;
        set => SetField(ref _message, value);
    }

    /// <summary>Segoe MDL2 mark for the row's state.</summary>
    public string Glyph => _state switch
    {
        DownloadState.Pending => "\uE823",   // clock
        DownloadState.Running => "\uE895",   // download
        DownloadState.Done    => "\uE73E",   // check
        _                     => "\uEA39",   // error
    };
}
