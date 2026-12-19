using System.IO;
using System.Text;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// Finds games that are already installed by walking the library folders the
/// mainstream launchers use, plus standalone install locations and desktop shortcuts
/// for games that ship without a launcher (Roblox, Minecraft, …).
///
/// Strictly read-only: nothing here writes, moves, renames or launches
/// anything. The walk only lists what is on disk, and a folder it is not
/// allowed to read simply ends that branch instead of failing the scan.
/// </summary>
public static class GameLibraryService
{
    /// <summary>Each launcher's library roots — every direct child is one game.</summary>
    private static readonly string[] LibraryRoots =
    {
        @"C:\Program Files (x86)\Steam\steamapps\common",
        @"C:\Program Files\Steam\steamapps\common",
        @"C:\Program Files\Epic Games",
        @"C:\Program Files (x86)\Epic Games",
        @"C:\Riot Games",
        @"C:\Program Files (x86)\GOG Galaxy\Games",
        @"C:\Program Files\GOG Galaxy\Games",
    };

    /// <summary>
    /// Executables that live in a game folder but are never the game itself:
    /// installers, redistributables, crash handlers, updaters.
    /// </summary>
    private static readonly string[] NoiseNames =
    {
        "unins", "setup", "install", "vcredist", "vc_redist", "dxsetup", "dxwebsetup",
        "redist", "dotnet", "directx", "crash", "report", "updater", "update",
        "helper", "activation", "cleanup", "config", "settings", "diagnostic",
    };

    /// <summary>Folders that only ever hold engine or support binaries.</summary>
    private static readonly string[] NoiseFolders =
    {
        "redist", "_commonredist", "directx", "dotnet", "support", "thirdparty",
        "engine", "crashreport", "logs", "docs",
    };

    private const int    MaxDepth        = 3;
    private const int    MaxExesPerGame  = 600;
    private const long   MinExeBytes     = 16 * 1024;

    /// <summary>
    /// One entry per game found, ordered by name. Safe to call from a background
    /// thread. Scans only mainstream launcher library folders.
    /// </summary>
    public static IReadOnlyList<GameEntry> ScanInstalled()
    {
        var found = new List<GameEntry>();
        var seen  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, string exe)
        {
            if (string.IsNullOrEmpty(exe)) return;
            if (!seen.Add(exe)) return;
            found.Add(new GameEntry(name, exe));
        }

        // Launcher libraries only — Steam, Epic, Riot, GOG.
        foreach (string root in LibraryRoots)
        {
            foreach (string folder in SafeDirectories(root))
            {
                string? exe = FindGameExecutable(folder);
                if (exe is null) continue;
                Add(Path.GetFileName(folder), exe);
            }
        }

        return found
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    // ── Picking the game's executable ────────────────────────────────────────

    /// <summary>
    /// Walks the folder a few levels deep and returns the executable that best
    /// looks like the game: a name that matches the folder wins, otherwise the
    /// largest plausible binary does.
    /// </summary>
    private static string? FindGameExecutable(string folder)
    {
        string target    = Normalize(Path.GetFileName(folder));
        string? best     = null;
        long    bestSize = -1;
        int     bestRank = -1;
        int     scanned  = 0;

        var pending = new Stack<(string Dir, int Depth)>();
        pending.Push((folder, 0));

        while (pending.Count > 0 && scanned < MaxExesPerGame)
        {
            var (dir, depth) = pending.Pop();

            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.exe"))
                {
                    scanned++;

                    var info = new FileInfo(file);
                    if (info.Length < MinExeBytes || IsNoiseName(info.Name)) continue;

                    int rank = Rank(Normalize(Path.GetFileNameWithoutExtension(file)), target);
                    if (rank > bestRank || (rank == bestRank && info.Length > bestSize))
                    {
                        bestRank = rank;
                        bestSize = info.Length;
                        best     = file;
                    }
                }
            }
            catch
            {
                // Unreadable folder: skip this branch.
            }

            if (depth >= MaxDepth) continue;

            foreach (string sub in SafeDirectories(dir))
            {
                if (!IsNoiseFolder(Path.GetFileName(sub)))
                    pending.Push((sub, depth + 1));
            }
        }

        return best;
    }

    /// <summary>2 when the executable is named after the folder, 1 when it merely echoes it.</summary>
    private static int Rank(string exe, string target)
    {
        if (exe.Length < 3 || target.Length < 3) return 0;
        if (exe == target) return 2;
        return exe.Contains(target) || target.Contains(exe) ? 1 : 0;
    }

    private static bool IsNoiseName(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        foreach (string noise in NoiseNames)
            if (lower.Contains(noise)) return true;
        return false;
    }

    private static bool IsNoiseFolder(string folderName)
    {
        string lower = folderName.ToLowerInvariant();
        foreach (string noise in NoiseFolders)
            if (lower.Contains(noise)) return true;
        return false;
    }

    private static IEnumerable<string> SafeDirectories(string root)
    {
        try
        {
            return Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Comparison form: letters and digits only, lower-cased.</summary>
    private static string Normalize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
            if (char.IsLetterOrDigit(c)) builder.Append(char.ToLowerInvariant(c));
        return builder.ToString();
    }
}
