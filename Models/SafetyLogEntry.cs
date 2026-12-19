namespace TyxovTools.Models;

/// <summary>Which module produced an operation log entry.</summary>
public enum LogModule
{
    Cleaner,
    Optimizer,
    Compressor,
    Software,
}

/// <summary>How an operation ended — drives the colour shown in the Safety Center.</summary>
public enum LogSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>
/// One normalised operation record, read from one of the module log files and
/// shown in the Safety Center. The raw text is parsed into these fields so many
/// different log formats can be shown in a single list.
/// </summary>
public sealed record SafetyLogEntry(
    DateTimeOffset Timestamp,
    LogModule Module,
    string Action,
    string Summary,
    string Detail,
    LogSeverity Severity)
{
    /// <summary>Local time, fixed format — safe to sort and display.</summary>
    public string TimeDisplay => Timestamp == DateTimeOffset.MinValue
        ? "—"
        : Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    public string ModuleLabel => Module.ToString();
    public bool   HasDetail   => !string.IsNullOrWhiteSpace(Detail);
}

/// <summary>
/// Metadata about one log or backup file, for the "locations" card. Size is
/// pre-formatted by the service so the model stays free of service references.
/// </summary>
public sealed record LogSourceInfo(string Label, string Path, bool Exists, string SizeDisplay);
