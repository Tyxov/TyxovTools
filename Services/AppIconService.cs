using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TyxovTools.Services;

/// <summary>
/// Resolves a display icon for an installed application from the path recorded
/// on its <see cref="Models.AppEntry"/>. Read-only — icons are only ever read
/// from files the app already references, never written or modified.
///
/// Extraction is cached per source path, and the returned bitmaps are frozen so
/// they can be built on a background thread and handed to the UI thread safely.
/// </summary>
public static class AppIconService
{
    private static readonly Dictionary<string, ImageSource?> Cache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>
    /// Loads the icon described by <paramref name="rawIconPath"/>: a .ico/.png
    /// file, or a .exe/.dll the icon is read out of. Returns null when nothing
    /// usable is found (the UI then shows a letter tile instead).
    /// </summary>
    public static ImageSource? Load(string? rawIconPath)
    {
        if (string.IsNullOrWhiteSpace(rawIconPath)) return null;

        var (path, index) = Parse(rawIconPath);
        if (path.Length == 0) return null;

        string key = path + "|" + index;
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
        }

        var icon = Resolve(path, index);

        lock (Gate) { Cache[key] = icon; }
        return icon;
    }

    // ── Path parsing ─────────────────────────────────────────────────────────

    /// <summary>
    /// Splits a registry-style icon reference into a file path and icon index,
    /// e.g. <c>"C:\App\app.exe",-101</c> → (<c>C:\App\app.exe</c>, -101).
    /// Also strips the leading '@' of an indirect resource string.
    /// </summary>
    private static (string path, int index) Parse(string raw)
    {
        string s = raw.Trim();

        if (s.StartsWith('@')) s = s[1..];

        int comma = s.LastIndexOf(',');
        int index = 0;
        if (comma > 1)
        {
            string tail = s[(comma + 1)..].Trim();
            if (int.TryParse(tail, out int parsed))
            {
                index = parsed;
                s = s[..comma];
            }
        }

        return (s.Trim().Trim('"'), index);
    }

    // ── Resolution ───────────────────────────────────────────────────────────

    private static ImageSource? Resolve(string path, int index)
    {
        try
        {
            // .lnk shortcuts: resolve to the target before extracting, since
            // ExtractIconEx cannot read an icon directly from a link file.
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string? target = ResolveShortcut(path);
                if (!string.IsNullOrEmpty(target))
                    path = target;
            }

            if (File.Exists(path))
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".ico" or ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff")
                    return FromImageFile(path);

                return FromIconResource(path, index);
            }

            // Store packages ship the manifest logo as scaled variants beside the
            // declared name (e.g. Square44x44Logo.scale-200.png); when the exact
            // file is absent, fall back to the largest sibling that matches.
            string? sibling = FindSibling(path);
            if (sibling is not null)
                return FromImageFile(sibling);

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindSibling(string path)
    {
        try
        {
            string dir = Path.GetDirectoryName(path) ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            if (dir.Length == 0 || name.Length == 0 || !Directory.Exists(dir)) return null;

            string best = string.Empty;
            long bestSize = -1;
            foreach (string file in Directory.EnumerateFiles(dir, name + "*" + ext))
            {
                long size = new FileInfo(file).Length;
                if (size > bestSize) { bestSize = size; best = file; }
            }
            return best.Length > 0 ? best : null;
        }
        catch
        {
            return null;
        }
    }

    // ── Decoders ─────────────────────────────────────────────────────────────

    private static ImageSource? FromImageFile(string path)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri(path, UriKind.Absolute);
        bmp.CacheOption = BitmapCacheOption.OnLoad;   // release the file handle
        bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bmp.EndInit();
        bmp.Freeze();                                  // safe to share across threads
        return bmp;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconEx(
        string fileName, int iconIndex, IntPtr[]? largeIcons, IntPtr[]? smallIcons, uint iconCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>Resolve a .lnk shortcut to its target path. Null if unreadable.</summary>
    private static string? ResolveShortcut(string shortcutPath)
    {
        dynamic? shell = null;
        dynamic? link = null;
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            link = shell.CreateShortcut(shortcutPath);
            string? target = link.TargetPath;
            return string.IsNullOrEmpty(target) ? null : target;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (link is not null) Marshal.ReleaseComObject(link);
            if (shell is not null) Marshal.ReleaseComObject(shell);
        }
    }

    private static ImageSource? FromIconResource(string path, int index)
    {
        // ExtractIconEx takes a zero-based ordinal, not a negative resource id.
        if (index < 0) index = 0;

        var large = new IntPtr[1];
        var small = new IntPtr[1];
        uint extracted = ExtractIconEx(path, index, large, small, 1);

        IntPtr handle = large[0] != IntPtr.Zero ? large[0] : small[0];
        if (extracted == 0 || handle == IntPtr.Zero) return null;

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
            if (small[0] != IntPtr.Zero && small[0] != large[0]) DestroyIcon(small[0]);
        }
    }
}
