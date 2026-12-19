namespace TyxovTools.Models;

/// <summary>
/// Windows native executable-compression algorithms used by compact.exe /EXE
/// (the Windows Overlay Filter / WOF feature).
///
/// The numeric values intentionally match FILE_PROVIDER_COMPRESSION_* from wofapi.h,
/// which is also what WofIsExternalFile reports back for a compressed file:
///   XPRESS4K = 0, LZX = 1, XPRESS8K = 2, XPRESS16K = 3.
/// </summary>
public enum CompressionAlgorithm
{
    Xpress4K  = 0,
    Lzx       = 1,
    Xpress8K  = 2,
    Xpress16K = 3,
}

/// <summary>Metadata and mapping helpers for <see cref="CompressionAlgorithm"/>.</summary>
public static class CompressionAlgorithms
{
    /// <summary>
    /// Suggested default shown to the user. This is only a recommendation — the UI
    /// must never auto-select it or start an operation on the user's behalf.
    /// </summary>
    public static readonly CompressionAlgorithm Recommended = CompressionAlgorithm.Xpress8K;

    /// <summary>All supported algorithms in display order (fastest → strongest).</summary>
    public static readonly IReadOnlyList<CompressionAlgorithm> All =
    [
        CompressionAlgorithm.Xpress4K,
        CompressionAlgorithm.Xpress8K,
        CompressionAlgorithm.Xpress16K,
        CompressionAlgorithm.Lzx,
    ];

    /// <summary>
    /// Maps a raw FILE_PROVIDER_COMPRESSION_* value (as reported by WofIsExternalFile)
    /// to an algorithm. Returns false for values outside the known range.
    /// </summary>
    public static bool TryFromProviderValue(uint providerValue, out CompressionAlgorithm algorithm)
    {
        if (providerValue <= (uint)CompressionAlgorithm.Xpress16K)
        {
            algorithm = (CompressionAlgorithm)providerValue;
            return true;
        }
        algorithm = default;
        return false;
    }

    /// <summary>The token passed to compact.exe as /EXE:&lt;arg&gt;.</summary>
    public static string CompactArg(this CompressionAlgorithm algorithm) => algorithm switch
    {
        CompressionAlgorithm.Xpress4K  => "XPRESS4K",
        CompressionAlgorithm.Xpress8K  => "XPRESS8K",
        CompressionAlgorithm.Xpress16K => "XPRESS16K",
        CompressionAlgorithm.Lzx       => "LZX",
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, null),
    };

    /// <summary>Human-readable algorithm name.</summary>
    public static string DisplayName(this CompressionAlgorithm algorithm) => algorithm switch
    {
        CompressionAlgorithm.Xpress4K  => "XPRESS 4K",
        CompressionAlgorithm.Xpress8K  => "XPRESS 8K",
        CompressionAlgorithm.Xpress16K => "XPRESS 16K",
        CompressionAlgorithm.Lzx       => "LZX",
        _ => algorithm.ToString(),
    };

    /// <summary>Short, user-facing description of the trade-off.</summary>
    public static string Description(this CompressionAlgorithm algorithm) => algorithm switch
    {
        CompressionAlgorithm.Xpress4K  => "Fastest. 4 KB chunks. Lowest savings, minimal read cost.",
        CompressionAlgorithm.Xpress8K  => "Balanced. 8 KB chunks. Good savings, low overhead.",
        CompressionAlgorithm.Xpress16K => "Stronger. 16 KB chunks. More savings, moderate cost.",
        CompressionAlgorithm.Lzx       => "Maximum. 32 KB chunks. Most savings, slowest to compress.",
        _ => string.Empty,
    };

    /// <summary>
    /// Typical uncompressed:compressed ratio for executable data, used ONLY to
    /// project a before/after size before an operation runs. It is a heuristic,
    /// not a promise — the real result is always measured by re-analyzing the
    /// folder once the operation has finished.
    /// </summary>
    public static double NominalRatio(this CompressionAlgorithm algorithm) => algorithm switch
    {
        CompressionAlgorithm.Xpress4K  => 1.55,
        CompressionAlgorithm.Xpress8K  => 1.75,
        CompressionAlgorithm.Xpress16K => 2.00,
        CompressionAlgorithm.Lzx       => 2.30,
        _ => 1.50,
    };
}
