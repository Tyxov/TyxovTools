namespace TyxovTools.Models;

/// <summary>
/// One category of files the System Cleaner can scan and remove. Categories are
/// fixed and predefined: the cleaner never deletes anything outside them.
/// </summary>
public sealed record CleanCategory(
    string Id,
    string Name,
    string Description,
    bool RequiresAdmin);

/// <summary>The result of a read-only scan of one category.</summary>
public sealed record CleanScanResult(
    CleanCategory Category,
    long Bytes,
    int FileCount,
    int Skipped,
    bool Available);

/// <summary>The result of cleaning one category.</summary>
/// <param name="LockedReleased">
/// Files that would have been skipped, but were removed after the process holding
/// them was closed.
/// </param>
/// <param name="ScheduledForReboot">
/// Files that stayed locked, so Windows will delete them during the next restart.
/// They are still on disk until then, which is why they are not counted as freed.
/// </param>
public sealed record CleanOutcome(
    CleanCategory Category,
    long BytesFreed,
    int FilesDeleted,
    int Skipped,
    bool Succeeded,
    string? Error,
    int LockedReleased = 0,
    int ScheduledForReboot = 0);
