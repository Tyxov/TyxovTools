namespace TyxovTools.Models;

/// <summary>
/// One already-WOF-compressed file found by the analysis pass: its bare name and the
/// algorithm Windows reports for it. Used to show which files in a folder are already
/// compressed — including folders compressed before this feature existed.
/// </summary>
public sealed record WofFileInfo(string Name, string Algorithm);

/// <summary>Per-file compression classification produced by the analysis pass.</summary>
public enum FileCompressionState
{
    /// <summary>No compression applied.</summary>
    Uncompressed,

    /// <summary>NTFS (LZNT1) compressed — the FILE_ATTRIBUTE_COMPRESSED flag.</summary>
    NtfsCompressed,

    /// <summary>WOF / executable compressed (XPRESS4K, XPRESS8K, XPRESS16K, LZX).</summary>
    WofCompressed,

    /// <summary>A reparse point that is not WOF (e.g. OneDrive placeholder, dedup) — never touched.</summary>
    OtherReparse,

    /// <summary>Attributes or size could not be read.</summary>
    Inaccessible,
}

/// <summary>
/// Read-only summary of a folder produced by <c>CompressionAnalysisService</c>.
/// All byte figures are actual measurements (logical file size and allocated
/// on-disk size), not estimates.
/// </summary>
public record FolderAnalysis(
    string RootPath,
    long TotalLogicalBytes,
    long TotalAllocatedBytes,
    int TotalFiles,
    int TotalFolders,
    int WofCompressedFiles,
    int NtfsCompressedFiles,
    int UncompressedFiles,
    int OtherReparseFiles,
    int InaccessibleFiles,
    int DirectoryLinkCount,
    IReadOnlyList<string> DirectoryLinks,
    IReadOnlyDictionary<CompressionAlgorithm, int> WofAlgorithmBreakdown)
{
    /// <summary>An empty analysis (used for a missing/unreadable root).</summary>
    public static FolderAnalysis Empty(string rootPath) => new(
        RootPath:                rootPath,
        TotalLogicalBytes:       0,
        TotalAllocatedBytes:     0,
        TotalFiles:              0,
        TotalFolders:            0,
        WofCompressedFiles:      0,
        NtfsCompressedFiles:     0,
        UncompressedFiles:       0,
        OtherReparseFiles:       0,
        InaccessibleFiles:       0,
        DirectoryLinkCount:      0,
        DirectoryLinks:          Array.Empty<string>(),
        WofAlgorithmBreakdown:   new Dictionary<CompressionAlgorithm, int>());

    /// <summary>Files that already carry any form of compression.</summary>
    public int CompressedFiles => WofCompressedFiles + NtfsCompressedFiles;

    /// <summary>
    /// Names of the WOF-compressed files found during the scan, capped for display.
    /// <see cref="WofCompressedFiles"/> is the authoritative total; this list may hold
    /// fewer when the folder contains more than the cap. Empty unless populated.
    /// </summary>
    public IReadOnlyList<WofFileInfo> WofFiles { get; init; } = Array.Empty<WofFileInfo>();

    /// <summary>True when more WOF-compressed files exist than the recorded list holds.</summary>
    public bool WofFilesTruncated => WofCompressedFiles > WofFiles.Count;

    /// <summary>True when the folder contains at least one directory junction or symbolic link.</summary>
    public bool HasDirectoryLinks => DirectoryLinkCount > 0;
}
