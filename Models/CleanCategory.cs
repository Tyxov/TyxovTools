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
public sealed record CleanOutcome(
    CleanCategory Category,
    long BytesFreed,
    int FilesDeleted,
    int Skipped,
    bool Succeeded,
    string? Error);
