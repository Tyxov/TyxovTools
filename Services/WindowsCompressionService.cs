using System.Diagnostics;
using System.IO;
using System.Text;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// Executes Windows native executable compression (WOF) by driving
/// <c>compact.exe /EXE</c>.
///
/// Design notes:
///   - The process is started with UseShellExecute = false and arguments are passed
///     through ArgumentList only. Paths are never concatenated into a shell string.
///   - Standard output, standard error and the exit code are all captured.
///   - The exit code is NOT treated as per-file truth: authoritative sizes are
///     measured separately by <see cref="CompressionAnalysisService"/> before/after.
///   - compact.exe output is localized; streamed output is used only for a
///     best-effort per-file progress count and the operation history, never for
///     numeric totals.
///   - Independent batches of directories are driven concurrently (bounded) because
///     compact.exe is single-threaded and the work is dominated by disk I/O.
///
/// Safety rules:
///   - Refuses drive roots and a missing/unreadable target.
///   - Only ever emits /EXE (WOF) operations. Never /CompactOs, never system-wide
///     compression settings.
///   - Never deletes, moves, renames or replaces source files.
///   - NEVER passes <c>/s</c> to compact.exe. compact.exe's own recursion follows
///     junctions/symlinks and would compress files outside the selected tree, so
///     this service walks the tree itself, skips reparse-point directories, and
///     drives compact once per real directory using an explicit "&lt;dir&gt;\*"
///     target. This keeps every operation strictly inside the chosen folder.
///   - Supports cancellation by killing the whole process tree and by stopping
///     between directories.
/// </summary>
public class WindowsCompressionService
{
    public record CompressionOpProgress(int ProcessedFiles, int TotalFiles, string CurrentLine);

    /// <summary>
    /// One file compact.exe reported on its per-file output line: the file name,
    /// the size it reported before, and the size it reported after. These are the
    /// raw per-file figures used to build the operation history — never the
    /// authoritative totals, which are measured by re-analyzing the folder.
    /// </summary>
    public sealed record CompressedFileEntry(string Name, long Before, long After);

    public record NativeCompressionResult(
        bool   Succeeded,
        bool   Canceled,
        int    ExitCode,
        int    ProcessedFiles,
        int    ErrorLineCount,
        string ErrorMessage,
        IReadOnlyList<CompressedFileEntry> Files);

    private static readonly string CompactExePath =
        Path.Combine(Environment.SystemDirectory, "compact.exe");

    // Windows caps a CreateProcess command line at 32,767 characters. Stay well below
    // that so a wide tree is split into several compact.exe invocations.
    private const int MaxCommandLineChars = 30_000;

    // Bound the recorded per-file history so a very large tree cannot exhaust memory.
    private const int MaxRecordedFiles = 50_000;

    // compact.exe is single-threaded; running a few independent batches at once
    // overlaps their disk I/O and CPU cost. Kept modest so a slower drive is not
    // thrashed by too many concurrent writers.
    private static readonly int BatchParallelism =
        Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    // ── Public operations ─────────────────────────────────────────────────────

    /// <summary>
    /// Compresses a folder tree in place using the given WOF algorithm.
    /// When <paramref name="recompress"/> is true, already-compressed files are
    /// recompressed (/f); otherwise compact.exe skips them.
    /// </summary>
    public async Task<NativeCompressionResult> CompressAsync(
        string                            folderPath,
        CompressionAlgorithm              algorithm,
        bool                              recompress,
        int                               totalFiles,
        IProgress<CompressionOpProgress>? progress,
        CancellationToken                 ct,
        int                               maxThreads = 0)
    {
        // Enumerated explicitly so an invalid enum value cannot reach the command line.
        var args = new List<string>
        {
            "/c", "/a", "/i",
            "/exe:" + algorithm.CompactArg(),
        };
        if (recompress) args.Add("/f");

        return await RunCompactAsync(folderPath, args, totalFiles, "compress", progress, ct, maxThreads);
    }

    /// <summary>
    /// Removes WOF (executable) compression from a folder tree in place.
    /// Always passes /EXE so ordinary NTFS compression is never touched.
    /// </summary>
    public async Task<NativeCompressionResult> DecompressAsync(
        string                            folderPath,
        int                               totalFiles,
        IProgress<CompressionOpProgress>? progress,
        CancellationToken                 ct,
        int                               maxThreads = 0)
    {
        var args = new List<string> { "/u", "/a", "/i", "/exe" };
        return await RunCompactAsync(folderPath, args, totalFiles, "decompress", progress, ct, maxThreads);
    }

    // ── Execution ─────────────────────────────────────────────────────────────

    /// <summary>Mutable state shared between the concurrent compact.exe batches.</summary>
    private sealed class RunState
    {
        public readonly object                     Gate   = new();
        public readonly StringBuilder              Errors = new();
        public readonly List<CompressedFileEntry>  Files  = new();

        public int  Processed;
        public int  ErrorLines;
        public int  LastExit;
        public bool Failed;
    }

    private static async Task<NativeCompressionResult> RunCompactAsync(
        string                            folderPath,
        List<string>                      baseArgs,
        int                               totalFiles,
        string                            verb,
        IProgress<CompressionOpProgress>? progress,
        CancellationToken                 ct,
        int                               maxThreads = 0)
    {
        string full;
        try { full = Path.GetFullPath(folderPath); }
        catch { return Fail(-1, $"Invalid folder path: '{folderPath}'."); }

        if (!Directory.Exists(full))
            return Fail(-1, $"Folder not found: '{full}'.");

        if (IsDriveRoot(full))
            return Fail(-1, $"Refusing to {verb} an entire drive ('{full}'). Select a specific folder.");

        if (IsProtectedPath(full, out string protectedReason))
            return Fail(-1, $"Refusing to {verb} '{full}'. {protectedReason}");

        if (!File.Exists(CompactExePath))
            return Fail(-1, "compact.exe was not found on this system.");

        // Walk the tree ourselves. Reparse-point directories (junctions/symlinks) are
        // skipped, so a junction can never lead compact.exe to files outside the tree.
        List<string> directories;
        try { directories = EnumerateRealDirectories(full, ct); }
        catch (OperationCanceledException) { return Canceled(); }

        var state   = new RunState();
        var batches = BatchTargets(directories).ToList();

        // The user can cap the concurrent batches from Settings; 0 keeps the
        // automatic value chosen from the processor count.
        int parallelism = maxThreads > 0
            ? Math.Clamp(maxThreads, 1, 16)
            : BatchParallelism;

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelism,
            CancellationToken      = ct,
        };

        try
        {
            await Parallel.ForEachAsync(batches, options,
                async (batch, token) => await RunBatchAsync(batch, baseArgs, totalFiles, progress, state, token));
        }
        catch (OperationCanceledException)
        {
            return new NativeCompressionResult(
                false, true, -1, state.Processed, state.ErrorLines, "Operation cancelled.", Snapshot(state));
        }

        return new NativeCompressionResult(
            Succeeded:      !state.Failed,
            Canceled:       false,
            ExitCode:       state.Failed ? state.LastExit : 0,
            ProcessedFiles: state.Processed,
            ErrorLineCount: state.ErrorLines,
            ErrorMessage:   state.Errors.ToString().Trim(),
            Files:          Snapshot(state));
    }

    /// <summary>
    /// Runs one compact.exe invocation over a batch of "&lt;dir&gt;\*" targets.
    /// Batches are independent, so several run concurrently.
    /// </summary>
    private static async Task RunBatchAsync(
        List<string>                      targets,
        List<string>                      baseArgs,
        int                               totalFiles,
        IProgress<CompressionOpProgress>? progress,
        RunState                          state,
        CancellationToken                 ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = CompactExePath,
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
        };
        foreach (string arg in baseArgs)   psi.ArgumentList.Add(arg);
        foreach (string target in targets) psi.ArgumentList.Add(target);

        var stderr = new StringBuilder();

        using var proc = new Process { StartInfo = psi };

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            // compact.exe prints one "Compressing files in <dir>\" header per directory
            // (ends with a separator), one "<name> <in> : <out> = <ratio> [OK]" line per
            // file, then colon-free summary lines. Only the per-file lines are kept —
            // for the UI counter and the operation history.
            string line = e.Data.Trim();
            if (line.Length == 0 || line.EndsWith('\\') || !line.Contains(':')) return;

            int n;
            lock (state.Gate) n = ++state.Processed;
            progress?.Report(new CompressionOpProgress(n, totalFiles, line));

            if (TryParseFileLine(line, out CompressedFileEntry entry))
            {
                lock (state.Gate)
                {
                    if (state.Files.Count < MaxRecordedFiles) state.Files.Add(entry);
                }
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (state.Gate) stderr.AppendLine(e.Data);
        };

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync(ct);
            proc.WaitForExit();   // ensure the async output readers have flushed
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            throw;
        }
        catch (Exception ex)
        {
            TryKill(proc);
            lock (state.Gate)
            {
                state.Failed   = true;
                state.LastExit = -1;
                state.Errors.AppendLine($"Failed to run compact.exe: {ex.Message}");
            }
            return;
        }

        string errText = stderr.ToString().Trim();
        if (errText.Length > 0)
        {
            int lines = errText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            lock (state.Gate) state.ErrorLines += lines;
        }

        if (proc.ExitCode != 0)
        {
            lock (state.Gate)
            {
                state.Failed   = true;
                state.LastExit = proc.ExitCode;
                if (errText.Length > 0) state.Errors.AppendLine(errText);
                else state.Errors.AppendLine(
                    $"compact.exe exited with code {proc.ExitCode}. This usually means access was " +
                    "denied — the folder may require administrator rights.");
            }
        }
    }

    /// <summary>
    /// Parses one compact.exe per-file line of the form
    /// <c>&lt;name&gt; &lt;spaces&gt; &lt;inSize&gt; : &lt;outSize&gt; = &lt;ratio&gt; ...</c>.
    /// A ':' is illegal in a Windows file name, so the first colon reliably separates
    /// the name + input size from the output size. Returns false for anything that
    /// does not match, so a localized or unexpected line is simply skipped.
    /// </summary>
    private static bool TryParseFileLine(string line, out CompressedFileEntry entry)
    {
        entry = null!;

        int colon = line.IndexOf(':');
        if (colon <= 0) return false;

        string left  = line[..colon];
        string right = line[(colon + 1)..];

        // "name      17600" → separate the trailing run of digits from the name.
        int end = left.Length - 1;
        while (end >= 0 && !char.IsDigit(left[end])) end--;
        if (end < 0) return false;

        int start = end;
        while (start >= 0 && char.IsDigit(left[start])) start--;

        string name     = left[..(start + 1)].TrimEnd();
        string inDigits = left[(start + 1)..(end + 1)];
        if (name.Length == 0) return false;

        int eq = right.IndexOf('=');
        string outPart = eq >= 0 ? right[..eq] : right;

        if (!TryParseSize(inDigits, out long before)) return false;
        if (!TryParseSize(outPart,  out long after))  return false;

        entry = new CompressedFileEntry(name, before, after);
        return true;
    }

    /// <summary>Parses an integer size, discarding any grouping separators.</summary>
    private static bool TryParseSize(string text, out long value)
    {
        value = 0;
        Span<char> digits = text.Length <= 64 ? stackalloc char[text.Length] : new char[text.Length];

        int n = 0;
        foreach (char c in text)
            if (char.IsDigit(c)) digits[n++] = c;

        return n > 0 && long.TryParse(digits[..n], out value);
    }

    /// <summary>
    /// Depth-first walk of the real directories under <paramref name="root"/>.
    /// Directory reparse points (junctions, directory symlinks) are NOT descended
    /// into, so recursion can never escape the selected tree.
    /// </summary>
    private static List<string> EnumerateRealDirectories(string root, CancellationToken ct)
    {
        var result = new List<string>();
        var stack  = new Stack<string>();
        stack.Push(root);

        var options = new EnumerationOptions
        {
            IgnoreInaccessible    = true,
            RecurseSubdirectories = false,
            AttributesToSkip      = 0,
        };

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            string dir = stack.Pop();
            result.Add(dir);

            try
            {
                foreach (string child in Directory.EnumerateDirectories(dir, "*", options))
                {
                    try
                    {
                        // A reparse-point directory is a junction/symlink: skip it so the
                        // operation stays inside the tree the user selected.
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }
                    stack.Push(child);
                }
            }
            catch { /* unreadable directory: keep what has been collected */ }
        }

        return result;
    }

    /// <summary>
    /// Turns each directory into a "&lt;dir&gt;\*" target and splits the list into
    /// batches small enough to fit a Windows command line.
    /// </summary>
    private static IEnumerable<List<string>> BatchTargets(IEnumerable<string> directories)
    {
        var batch = new List<string>();
        int length = 0;

        foreach (string dir in directories)
        {
            string target = Path.Combine(dir, "*");
            int cost = target.Length + 3;   // surrounding quotes + separating space

            if (batch.Count > 0 && length + cost > MaxCommandLineChars)
            {
                yield return batch;
                batch  = new List<string>();
                length = 0;
            }

            batch.Add(target);
            length += cost;
        }

        if (batch.Count > 0) yield return batch;
    }

    private static NativeCompressionResult Canceled()
        => new(false, true, -1, 0, 0, "Operation cancelled.", Array.Empty<CompressedFileEntry>());

    private static IReadOnlyList<CompressedFileEntry> Snapshot(RunState state)
    {
        lock (state.Gate) return state.Files.ToArray();
    }

    private static NativeCompressionResult Fail(int exitCode, string message)
        => new(false, false, exitCode, 0, 0, message, Array.Empty<CompressedFileEntry>());

    private static void TryKill(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
        catch { /* best effort */ }
    }

    /// <summary>True when the path is a volume root such as "C:\".</summary>
    internal static bool IsDriveRoot(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return false;

        return string.Equals(
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    // System locations where in-place compression must never run. Populated once,
    // normalized, so a subtree check is a simple prefix comparison.
    private static readonly (string Root, string Label)[] ProtectedRoots = BuildProtectedRoots();

    /// <summary>
    /// True when the path IS, or lives inside, a protected system location (Windows,
    /// Program Files, Program Files (x86)). Such trees are managed by Windows and by
    /// installers; compressing them in place can break updates or servicing. The reason
    /// is returned for display. Comparison is case-insensitive and separator-safe, so
    /// "C:\WindowsApps" is NOT treated as living under "C:\Windows".
    /// </summary>
    internal static bool IsProtectedPath(string fullPath, out string reason)
    {
        reason = string.Empty;

        string target;
        try
        {
            target = Path.GetFullPath(fullPath)
                         .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch { return false; }

        foreach (var (root, label) in ProtectedRoots)
        {
            if (string.Equals(target, root, StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"'{label}' is a protected system location and is not modified by Tyxov Tools.";
                return true;
            }
        }

        return false;
    }

    private static (string Root, string Label)[] BuildProtectedRoots()
    {
        var roots = new List<(string, string)>();

        void Add(string? path, string label)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string norm = Path.GetFullPath(path)
                                  .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (norm.Length > 0) roots.Add((norm, label));
            }
            catch { /* unresolvable root: skip */ }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows),      "Windows");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Program Files");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Program Files (x86)");

        return roots.ToArray();
    }
}
