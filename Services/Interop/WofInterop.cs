using System.Runtime.InteropServices;

namespace TyxovTools.Services.Interop;

/// <summary>
/// Native helpers for reading Windows file compression state.
///
///   - WofIsExternalFile (Wofutil.dll): detects Windows Overlay Filter (WOF)
///     compression — the kind produced by <c>compact.exe /EXE</c> — and reports its
///     algorithm (XPRESS4K / XPRESS8K / XPRESS16K / LZX). NTFS (LZNT1) compression
///     is NOT reported here; it is signalled by FILE_ATTRIBUTE_COMPRESSED.
///   - GetCompressedFileSizeW (kernel32): the actual allocated (on-disk) size.
///
/// Every call fails safe: a missing DLL, an unsupported entry point, or any other
/// failure reports "not WOF" / unknown size rather than throwing, so callers can
/// classify files without risk of crashing the analysis pass.
/// </summary>
internal static class WofInterop
{
    /// <summary>WOF_PROVIDER_FILE — the provider value for executable compression.</summary>
    private const uint WofProviderFile = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct WofExternalFileInfo
    {
        public uint Algorithm;
        public uint Flags;
    }

    [DllImport("Wofutil.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = false)]
    private static extern int WofIsExternalFile(
        string filePath,
        out int isExternalFile,
        out uint provider,
        out WofExternalFileInfo info,
        ref uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    /// <summary>
    /// Returns true when <paramref name="filePath"/> is WOF (externally) compressed,
    /// and reports the raw FILE_PROVIDER_COMPRESSION algorithm id (0..3).
    /// Returns false for uncompressed files, NTFS-compressed files, other reparse
    /// points, non-existent files, or any API failure.
    /// </summary>
    internal static bool TryGetWofAlgorithm(string filePath, out uint algorithm)
    {
        algorithm = 0;
        try
        {
            uint bufferLength = (uint)Marshal.SizeOf<WofExternalFileInfo>();
            int hr = WofIsExternalFile(filePath, out int isExternal, out uint provider,
                                       out WofExternalFileInfo info, ref bufferLength);
            if (hr != 0 || isExternal == 0 || provider != WofProviderFile)
                return false;

            algorithm = info.Algorithm;
            return true;
        }
        catch (DllNotFoundException)      { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch                                 { return false; }
    }

    /// <summary>
    /// Returns the allocated (on-disk) size of a file in bytes, or -1 when it cannot
    /// be determined. For an uncompressed file this equals the logical size rounded
    /// up to the cluster size; for a compressed file it is the physical size.
    /// </summary>
    internal static long GetCompressedFileSize(string filePath)
    {
        try
        {
            uint low = GetCompressedFileSizeW(filePath, out uint high);

            // A 0xFFFFFFFF low DWORD is only an error when GetLastError is non-zero.
            if (low == 0xFFFFFFFF)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 0) return -1;
            }

            return ((long)high << 32) | low;
        }
        catch { return -1; }
    }
}
