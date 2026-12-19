using System.IO;
using TyxovTools.Models;
using TyxovTools.Services.Interop;

namespace TyxovTools.Services;

/// <summary>
/// Read-only analysis of a folder tree for the Storage Compressor.
///
/// For every file it records the logical size, the allocated (on-disk) size, and the
/// current compression state — uncompressed, NTFS (LZNT1), or WOF
/// (XPRESS4K/8K/16K, LZX) — plus the exact WOF algorithm where available.
///
/// Performance:
///   - The tree is enumerated once to collect file paths (directory entries only),
///     then every file is classified in a bounded parallel loop.
///   - Each plain file needs one stat (attributes + size, in a single system call)
///     plus one native WOF probe; the allocated-size probe is skipped for it because
///     a plain file's allocated size equals its logical size. Only compressed, sparse
///     and reparse-pointed files pay for the extra allocated-size probe.
///
/// Safety rules:
///   - Never modifies the filesystem (read-only: attributes and sizes only).
///   - Never descends into directory junctions or symbolic links (ReparsePoint check).
///   - Detects WOF state through the WOF API rather than file attributes, because
///     Windows hides the reparse point on WOF-compressed files — they otherwise
///     look like ordinary uncompressed files.
///   - Handles UnauthorizedAccessException / IOException per entry without crashing.
///   - Respects the CancellationToken at every directory boundary and file batch.
/// </summary>
public class CompressionAnalysisService
{
    public record AnalysisProgress(
        int    ScannedFiles,
        int    ScannedDirs,
        long   TotalLogicalBytes,
        string CurrentPath);

    // We drive the stack ourselves so each subdirectory's attributes can be checked
    // before descending. AttributesToSkip = 0 so hidden/system files and reparse-point
    // files are still enumerated (we classify reparse points ourselves).
    private static readonly EnumerationOptions EnumOpts = new()
    {
        IgnoreInaccessible    = true,
        RecurseSubdirectories = false,
        AttributesToSkip      = 0,
    };

    private const int ProgressInterval = 500;
    private const int MaxRecordedLinks = 50;

    // Cap the list of already-compressed file names kept for display. The count
    // itself (WofCompressedFiles) is always exact; only this name list is capped.
    private const int MaxRecordedWofFiles = 500;

    // The per-file work is I/O-bound: each file needs a native WOF probe that opens
    // the file. Running more workers than cores keeps the CPU busy while other workers
    // wait on the disk, so the degree is set above the processor count (but bounded).
    private static readonly int FileParallelism =
        Math.Clamp(Environment.ProcessorCount * 2, 4, 16);

    public async Task<FolderAnalysis> AnalyzeAsync(
        string                       rootPath,
        IProgress<AnalysisProgress>? progress,
        CancellationToken            ct)
    {
        return await Task.Run(() => AnalyzeCore(rootPath, progress, ct), ct);
    }

    private static FolderAnalysis AnalyzeCore(
        string                       rootPath,
        IProgress<AnalysisProgress>? progress,
        CancellationToken            ct)
    {
        string root;
        try { root = Path.GetFullPath(rootPath); }
        catch { return FolderAnalysis.Empty(rootPath); }

        // A missing/unreadable root is reported as an empty analysis rather than an error.
        if (!Directory.Exists(root))
            return FolderAnalysis.Empty(root);

        // ── Phase 1: enumerate the tree once, collecting file paths ───────────
        // Directory enumeration only reads directory entries; the per-file stat and
        // native probes are deferred to phase 2, where they run in parallel.
        var files        = new List<string>();
        int totalFolders = 0;
        int directoryLinks = 0;
        int inaccessible = 0;
        var links        = new List<string>();

        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            string current = stack.Pop();
            totalFolders++;

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(current, "*", EnumOpts))
                    files.Add(filePath);
            }
            catch (UnauthorizedAccessException) { inaccessible++; }
            catch (IOException)                 { inaccessible++; }

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(current, "*", EnumOpts))
                {
                    ct.ThrowIfCancellationRequested();

                    FileAttributes dirAttrs;
                    try { dirAttrs = File.GetAttributes(subDir); }
                    catch { inaccessible++; continue; }

                    if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                    {
                        // Junction or symbolic link — never descend.
                        directoryLinks++;
                        if (links.Count < MaxRecordedLinks) links.Add(subDir);
                        continue;
                    }

                    stack.Push(subDir);
                }
            }
            catch (UnauthorizedAccessException) { inaccessible++; }
            catch (IOException)                 { inaccessible++; }
        }

        // ── Phase 2: classify every file, in parallel ─────────────────────────
        var merged = new Accumulator();
        var shared = new SharedCounter();

        var options = new ParallelOptions
        {
            CancellationToken      = ct,
            MaxDegreeOfParallelism = FileParallelism,
        };

        Parallel.ForEach(
            files,
            options,
            () => new Accumulator(),
            (filePath, _, local) =>
            {
                long added = local.Classify(filePath);
                Interlocked.Add(ref shared.Logical, added);

                int n = Interlocked.Increment(ref shared.Scanned);
                if (n % ProgressInterval == 0)
                    progress?.Report(new AnalysisProgress(
                        n, totalFolders, Interlocked.Read(ref shared.Logical), filePath));

                return local;
            },
            local => { lock (merged) merged.Merge(local); });

        progress?.Report(new AnalysisProgress(merged.Files, totalFolders, merged.Logical, root));

        return new FolderAnalysis(
            RootPath:              root,
            TotalLogicalBytes:     merged.Logical,
            TotalAllocatedBytes:   merged.Allocated,
            TotalFiles:            merged.Files,
            TotalFolders:          totalFolders,
            WofCompressedFiles:    merged.Wof,
            NtfsCompressedFiles:   merged.Ntfs,
            UncompressedFiles:     merged.Uncompressed,
            OtherReparseFiles:     merged.OtherReparse,
            InaccessibleFiles:     inaccessible + merged.Inaccessible,
            DirectoryLinkCount:    directoryLinks,
            DirectoryLinks:        links,
            WofAlgorithmBreakdown: merged.ByAlgo)
        {
            WofFiles = merged.WofFiles,
        };
    }

    /// <summary>Cross-thread totals used only for progress reporting.</summary>
    private sealed class SharedCounter
    {
        public int  Scanned;
        public long Logical;
    }

    /// <summary>Per-thread classification totals, merged when the loop finishes.</summary>
    private sealed class Accumulator
    {
        public long Logical;
        public long Allocated;
        public int  Files;
        public int  Wof;
        public int  Ntfs;
        public int  Uncompressed;
        public int  OtherReparse;
        public int  Inaccessible;
        public readonly Dictionary<CompressionAlgorithm, int> ByAlgo = new();
        public readonly List<WofFileInfo> WofFiles = new();

        /// <summary>
        /// Classifies one file. Returns the logical bytes it added (0 when the file
        /// could not be read, in which case it is counted as inaccessible and not
        /// included in the totals).
        ///
        /// Only one native probe is issued for an ordinary uncompressed file: the
        /// allocated (on-disk) size of a plain file equals its logical size exactly,
        /// so the expensive GetCompressedFileSize call is skipped for it. Files that
        /// are WOF-compressed, NTFS-compressed or sparse have an allocated size that
        /// differs from their logical size, so those are still measured via the probe.
        /// </summary>
        public long Classify(string filePath)
        {
            FileAttributes attrs;
            long logical;
            try
            {
                // A single FileInfo serves both: its first use fills attributes and
                // size from one GetFileAttributesEx call, halving the stat syscalls.
                var info = new FileInfo(filePath);
                attrs   = info.Attributes;
                logical = info.Length;
            }
            catch { Inaccessible++; return 0; }

            // WOF-compressed files are NOT visible through file attributes: Windows
            // hides their reparse point, so they look like ordinary "Archive" files.
            // WOF detection must therefore always run — it is the only reliable signal.
            bool isWof = WofInterop.TryGetWofAlgorithm(filePath, out uint rawAlgo);

            // The probe is only needed when the allocated size can legitimately differ
            // from the logical size: compressed, sparse, or otherwise reparse-pointed
            // files. For a plain file the two are identical, so the probe is skipped.
            long allocated;
            if (isWof ||
                (attrs & (FileAttributes.ReparsePoint | FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
            {
                allocated = WofInterop.GetCompressedFileSize(filePath);
                if (allocated < 0) allocated = logical;   // fall back to logical size
            }
            else
            {
                allocated = logical;
            }

            if (isWof)
            {
                Wof++;

                bool known = CompressionAlgorithms.TryFromProviderValue(rawAlgo, out var algo);
                if (known)
                    ByAlgo[algo] = (ByAlgo.TryGetValue(algo, out int n) ? n : 0) + 1;

                if (WofFiles.Count < MaxRecordedWofFiles)
                    WofFiles.Add(new WofFileInfo(
                        Path.GetFileName(filePath),
                        known ? algo.DisplayName() : "Unknown"));
            }
            else if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                // Some other reparse point (placeholder, dedup). Never counted
                // as compressible; never touched.
                OtherReparse++;
            }
            else if ((attrs & FileAttributes.Compressed) != 0)
            {
                Ntfs++;
            }
            else
            {
                Uncompressed++;
            }

            Logical   += logical;
            Allocated += allocated;
            Files++;
            return logical;
        }

        public void Merge(Accumulator other)
        {
            Logical      += other.Logical;
            Allocated    += other.Allocated;
            Files        += other.Files;
            Wof          += other.Wof;
            Ntfs         += other.Ntfs;
            Uncompressed += other.Uncompressed;
            OtherReparse += other.OtherReparse;
            Inaccessible += other.Inaccessible;

            foreach (var kv in other.ByAlgo)
                ByAlgo[kv.Key] = (ByAlgo.TryGetValue(kv.Key, out int n) ? n : 0) + kv.Value;

            foreach (var w in other.WofFiles)
            {
                if (WofFiles.Count >= MaxRecordedWofFiles) break;
                WofFiles.Add(w);
            }
        }
    }
}
