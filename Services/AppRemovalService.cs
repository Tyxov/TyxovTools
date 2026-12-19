using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using TyxovTools.Models;
using Windows.Management.Deployment;

namespace TyxovTools.Services;

/// <summary>
/// Validates and executes application removal.
///
/// Security model:
///   1. Never executes without confirmed=true from an explicit user dialog.
///   2. Never passes raw registry strings to cmd, PowerShell, or any shell.
///   3. Parses exe and args separately; validates each independently.
///   4. Maintains an explicit allowlist of known-safe executable names.
///   5. For MsiExec: validates product code format and argument set.
///   6. For other uninstallers: validates exe exists, is in an allowed root,
///      and arguments contain no shell-escape or injection characters.
///   7. If any check fails → refuses and directs user to Windows Settings.
///   8. Store removal: single package, current-user only, never framework/resource.
///   9. Logs Attempted, Succeeded, Failed, Cancelled, Refused for every operation.
/// </summary>
public class AppRemovalService
{
    private readonly RemovalLogService _log;

    public AppRemovalService(RemovalLogService log) => _log = log;

    // ── Result types ─────────────────────────────────────────────────────────

    public record ValidationResult(
        bool   IsValid,
        string ResolvedExePath,
        string ResolvedArguments,
        string DisplayCommand,
        string RefusalReason,
        IReadOnlyList<string>? ArgumentTokens = null);

    public record RemovalResult(
        bool   Succeeded,
        string Message,
        int?   ExitCode = null);

    // ── Explicit allowlist: base exe names that may be used as uninstallers ──
    // Presence here is necessary but NOT sufficient — path and args are also validated.
    private static readonly HashSet<string> AllowedExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msiexec.exe",
        "uninstall.exe",
        "uninst.exe",
        "uninstaller.exe",
        "uninstall000.exe",
        "uninstall001.exe",
        "unins000.exe",
        "unins001.exe",
        "setup.exe",
    };

    // ── Allowed directory roots for non-MSI uninstallers ─────────────────────
    private static readonly string[] AllowedRoots;

    static AppRemovalService()
    {
        AllowedRoots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer"),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        ];
    }

    // ── MSI product code: exactly {xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx} ─────
    private static readonly Regex MsiProductCodeRegex =
        new(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$",
            RegexOptions.Compiled);

    // ── Shell-unsafe characters that must never appear in arguments ───────────
    // These indicate shell injection or unexpected command chaining.
    private static readonly char[] ShellUnsafeChars = ['|', '&', ';', '`', '<', '>'];

    // ── Shell launcher names — never allowed as the uninstaller exe ──────────
    private static readonly HashSet<string> ShellLaunchers = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "cmd",
        "powershell.exe", "powershell",
        "pwsh.exe", "pwsh",
        "wscript.exe", "wscript",
        "cscript.exe", "cscript",
        "mshta.exe", "mshta",
        "regsvr32.exe", "regsvr32",
        "rundll32.exe", "rundll32",
        "wmic.exe", "wmic",
        "conhost.exe",
    };

    // ─────────────────────────────────────────────────────────────────────────
    // PUBLIC: Validate (read-only, no execution)
    // ─────────────────────────────────────────────────────────────────────────

    public ValidationResult ValidateWin32Removal(AppEntry app)
    {
        if (app.RemovalStatus == RemovalStatus.ProtectedSystemComponent)
            return Refuse($"Protected system component — cannot be removed.\n{app.StatusReason}");

        // Prefer QuietUninstallString (silent flag already baked in)
        string raw = string.IsNullOrWhiteSpace(app.QuietUninstallString)
            ? app.UninstallString
            : app.QuietUninstallString;

        if (string.IsNullOrWhiteSpace(raw))
            return Refuse("No uninstall command registered for this application.\n" +
                          "Use Windows Settings → Apps to remove it manually.");

        if (!TryParseCommand(raw, out string exePath, out string args))
            return Refuse("Could not parse the uninstall command.\n" +
                          "Use Windows Settings → Apps to remove it manually.");

        // Expand %ProgramFiles% etc. — only simple env vars, no nested expansion
        exePath = Environment.ExpandEnvironmentVariables(exePath);

        // Reject unexpanded vars or traversal
        if (exePath.Contains('%'))
            return Refuse("Uninstall command contains unexpanded environment variables — refused for safety.");
        if (exePath.Contains(".."))
            return Refuse("Uninstall command contains path traversal sequences — refused for safety.");

        string exeBaseName = Path.GetFileName(exePath);

        // Reject shell launchers outright
        if (ShellLaunchers.Contains(exeBaseName))
            return Refuse($"Uninstall command uses a shell launcher ({exeBaseName}) — refused.\n" +
                          "Use Windows Settings → Apps to remove it manually.");

        // Resolve relative paths
        string resolvedExe = ResolveExePath(exePath);

        // Must exist on disk
        if (!File.Exists(resolvedExe))
            return Refuse($"Uninstaller executable not found: '{resolvedExe}'.\n" +
                          "Use Windows Settings → Apps to remove it manually.");

        bool isMsi = string.Equals(exeBaseName, "msiexec.exe", StringComparison.OrdinalIgnoreCase);

        if (isMsi)
        {
            // ── MSI path: validate product code + allowed args only ──────────
            return ValidateMsiArguments(resolvedExe, args);
        }
        else
        {
            // ── Generic uninstaller path ─────────────────────────────────────

            // Name must be in the allowed set
            if (!AllowedExeNames.Contains(exeBaseName))
                return Refuse($"Executable '{exeBaseName}' is not in the uninstaller allowlist.\n" +
                              "Use Windows Settings → Apps to remove it manually.");

            // Must be located inside an allowed root
            bool inAllowedRoot = AllowedRoots.Any(root =>
                resolvedExe.StartsWith(root, StringComparison.OrdinalIgnoreCase));
            if (!inAllowedRoot)
                return Refuse($"Uninstaller is outside allowed directories: '{resolvedExe}'.\n" +
                              "Use Windows Settings → Apps to remove it manually.");

            // Validate arguments — no shell-unsafe chars
            if (!ValidateGenericArgs(args, out string argError))
                return Refuse($"Uninstall arguments failed safety check: {argError}\n" +
                              "Use Windows Settings → Apps to remove it manually.");

            // Tokenize arguments for use with ArgumentList (avoids string-based shell parsing)
            if (!TryTokenizeArgs(args, out IReadOnlyList<string> tokens, out string tokenError))
                return Refuse($"Uninstall arguments could not be safely tokenized: {tokenError}\n" +
                              "Use Windows Settings → Apps to remove it manually.");

            // Authenticode signature check via WinVerifyTrust
            var (sigOutcome, sigReason) = CheckAuthenticodeDetailed(resolvedExe);

            switch (sigOutcome)
            {
                case AuthenticodeResult.ValidSigned:
                    // Trusted — proceed.
                    break;

                case AuthenticodeResult.Unsigned:
                    // Explicit unsigned policy: refuse and direct user to Windows Settings.
                    // Unsigned executables are not trusted — their integrity cannot be verified.
                    return Refuse($"Uninstaller '{exeBaseName}' has no Authenticode signature.\n" +
                                  "Tyxov Tools will not execute unsigned uninstallers.\n" +
                                  "Use Windows Settings → Apps to remove it manually.");

                case AuthenticodeResult.InvalidOrTampered:
                    return Refuse($"Uninstaller signature is invalid or the file has been tampered with: {sigReason}\n" +
                                  "Use Windows Settings → Apps to remove it manually.");

                case AuthenticodeResult.VerificationError:
                    // Verification unavailable — refuse rather than proceed blindly.
                    return Refuse($"Authenticode verification could not be completed: {sigReason}\n" +
                                  "Use Windows Settings → Apps to remove it manually.");

                default:
                    // Unknown future enum value — fail closed unconditionally.
                    return Refuse("Authenticode verification returned an unrecognised result — refused for safety.\n" +
                                  "Use Windows Settings → Apps to remove it manually.");
            }

            string display = string.IsNullOrWhiteSpace(args)
                ? $"\"{resolvedExe}\""
                : $"\"{resolvedExe}\" {args}";

            return new ValidationResult(true, resolvedExe, args, display, string.Empty, tokens);
        }
    }

    public ValidationResult ValidateStoreRemoval(AppEntry app)
    {
        if (app.RemovalStatus == RemovalStatus.ProtectedSystemComponent)
            return Refuse($"Protected system component — cannot be removed.\n{app.StatusReason}");

        if (string.IsNullOrWhiteSpace(app.PackageFullName))
            return Refuse("Package full name unavailable — cannot identify removal target.");

        // Extra guard: refuse framework/resource packages by naming convention
        // (discovery already filters these, but defence-in-depth)
        if (app.PackageFamilyName.Contains("Framework", StringComparison.OrdinalIgnoreCase) ||
            app.PackageFamilyName.Contains("VCLibs",    StringComparison.OrdinalIgnoreCase))
            return Refuse("This appears to be a framework package — removing it may break other applications.");

        string display = $"PackageManager.RemovePackageAsync(\"{app.PackageFullName}\")\n" +
                         $"Scope: current user only";

        return new ValidationResult(
            true,
            "Windows.Management.Deployment.PackageManager",
            app.PackageFullName,
            display,
            string.Empty);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // PUBLIC: Execute (requires confirmed=true)
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<RemovalResult> RemoveWin32Async(
        AppEntry app, ValidationResult validation, bool confirmed,
        CancellationToken ct = default)
    {
        if (!confirmed)
        {
            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Cancelled, "User did not confirm.");
            return new RemovalResult(false, "Removal cancelled.");
        }
        if (!validation.IsValid)
        {
            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Refused,
                     "Validation failed.", validation.RefusalReason);
            return new RemovalResult(false, $"Refused: {validation.RefusalReason}");
        }

        _log.Log(app.DisplayName, app.Version, app.Publisher,
                 RemovalLogService.OperationResult.Attempted,
                 $"Exe: {validation.ResolvedExePath} | Args: {validation.ResolvedArguments}");

        try
        {
            bool isMsi = string.Equals(
                Path.GetFileName(validation.ResolvedExePath), "msiexec.exe",
                StringComparison.OrdinalIgnoreCase);

            ProcessStartInfo psi;

            if (isMsi)
            {
                // MSI: pass argument string directly; UseShellExecute=true shows installer UI.
                psi = new ProcessStartInfo
                {
                    FileName        = validation.ResolvedExePath,
                    Arguments       = validation.ResolvedArguments,
                    UseShellExecute = true,
                    CreateNoWindow  = false,
                };
            }
            else
            {
                // Generic EXE: use ArgumentList (pre-tokenized) — no shell string parsing.
                psi = new ProcessStartInfo
                {
                    FileName        = validation.ResolvedExePath,
                    UseShellExecute = false,
                    CreateNoWindow  = false,
                };

                if (validation.ArgumentTokens != null && validation.ArgumentTokens.Count > 0)
                {
                    foreach (var token in validation.ArgumentTokens)
                        psi.ArgumentList.Add(token);
                }
            }

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null.");

            await proc.WaitForExitAsync(ct);
            int exitCode = proc.ExitCode;

            bool success = exitCode == 0 || exitCode == 3010;
            string msg = exitCode == 3010
                ? "Completed — restart required."
                : success ? "Uninstaller completed successfully."
                          : $"Uninstaller exited with code {exitCode}.";

            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     success ? RemovalLogService.OperationResult.Succeeded
                             : RemovalLogService.OperationResult.Failed,
                     $"Exit code: {exitCode}");

            return new RemovalResult(success, msg, exitCode);
        }
        catch (OperationCanceledException)
        {
            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Cancelled, "Cancelled by user.");
            return new RemovalResult(false, "Removal was cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Failed,
                     $"Exe: {validation.ResolvedExePath}", ex.Message);
            return new RemovalResult(false, $"Removal failed: {ex.Message}");
        }
    }

    public async Task<RemovalResult> RemoveStoreAppAsync(
        AppEntry app, ValidationResult validation, bool confirmed,
        CancellationToken ct = default)
    {
        if (!confirmed)
        {
            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Cancelled, "User did not confirm.");
            return new RemovalResult(false, "Removal cancelled.");
        }
        if (!validation.IsValid)
        {
            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Refused,
                     "Validation failed.", validation.RefusalReason);
            return new RemovalResult(false, $"Refused: {validation.RefusalReason}");
        }

        // Log exact package identity before touching anything
        _log.Log(app.DisplayName, app.Version, app.Publisher,
                 RemovalLogService.OperationResult.Attempted,
                 $"PackageFullName: {app.PackageFullName} | Scope: current user");

        try
        {
            var pm = new PackageManager();

            // Confirm the target package is still the one selected — not a wildcard
            if (string.IsNullOrWhiteSpace(app.PackageFullName))
                throw new InvalidOperationException("PackageFullName is empty — refusing removal.");

            // Live check: re-verify this is not a framework or resource package
            // before touching anything (defence-in-depth — discovery already filters these)
            var pkg = pm.FindPackageForUser(string.Empty, app.PackageFullName);
            if (pkg == null)
            {
                _log.Log(app.DisplayName, app.Version, app.Publisher,
                         RemovalLogService.OperationResult.Refused,
                         $"Package '{app.PackageFullName}' not found for current user — aborting.");
                return new RemovalResult(false,
                    $"Package '{app.DisplayName}' was not found for the current user. It may have already been removed.");
            }
            if (pkg.IsFramework || pkg.IsResourcePackage || pkg.IsBundle)
            {
                _log.Log(app.DisplayName, app.Version, app.Publisher,
                         RemovalLogService.OperationResult.Refused,
                         $"Live check: package is a framework/resource/bundle — refusing removal.");
                return new RemovalResult(false,
                    "Removal refused: this package is a framework or resource package and must not be removed.");
            }

            // RemovePackageAsync: current user only (no RemovalOptions.RemoveForAllUsers)
            var opResult = await pm.RemovePackageAsync(app.PackageFullName).AsTask(ct);

            bool success = opResult.ExtendedErrorCode == null;
            string msg = success
                ? $"Package '{app.PackageFullName}' removed successfully."
                : $"Removal failed: {opResult.ErrorText}";

            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     success ? RemovalLogService.OperationResult.Succeeded
                             : RemovalLogService.OperationResult.Failed,
                     $"PackageFullName: {app.PackageFullName}",
                     opResult.ExtendedErrorCode?.Message);

            return new RemovalResult(success, msg);
        }
        catch (OperationCanceledException)
        {
            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Cancelled, "Cancelled by user.");
            return new RemovalResult(false, "Removal was cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Failed,
                     $"PackageFullName: {app.PackageFullName}", ex.Message);
            return new RemovalResult(false, $"Removal failed: {ex.Message}");
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Private helpers
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Validates MSI arguments. Only /x or /uninstall with a valid product code
    /// and a small set of safe flags are accepted.
    /// </summary>
    private static ValidationResult ValidateMsiArguments(string msiExePath, string args)
    {
        if (string.IsNullOrWhiteSpace(args))
            return Refuse("MsiExec called without arguments — cannot determine product to remove.");

        string argsLower = args.ToLowerInvariant();

        // Must contain /x or /uninstall (removal verbs)
        bool isUninstall = argsLower.Contains("/x ") || argsLower.Contains("/x{") ||
                           argsLower.StartsWith("/x") ||
                           argsLower.Contains("/uninstall");
        if (!isUninstall)
            return Refuse("MsiExec command does not contain a removal verb (/X or /uninstall).");

        // Extract and validate product code
        var codeMatch = Regex.Match(args,
            @"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}");
        if (!codeMatch.Success)
            return Refuse("MsiExec command does not contain a valid product code ({xxxxxxxx-...}).\n" +
                          "Use Windows Settings → Apps to remove it manually.");

        string productCode = codeMatch.Value;

        // Validate remaining args — only safe MSI flags allowed
        string argsWithoutCode = args.Replace(productCode, "").Trim();
        if (!AreMsiArgsSafe(argsWithoutCode))
            return Refuse($"MsiExec arguments contain unexpected flags: '{argsWithoutCode}'.\n" +
                          "Use Windows Settings → Apps to remove it manually.");

        // Build interactive (non-silent) MSI uninstall command.
        // /X  = uninstall verb. No /qn — installer UI shown for user visibility.
        // REBOOT=ReallySuppress — prevents any automatic restart (interactive or silent).
        string cleanArgs = $"/X{productCode} REBOOT=ReallySuppress";
        string display   = $"\"{msiExePath}\" {cleanArgs}";

        return new ValidationResult(true, msiExePath, cleanArgs, display, string.Empty);
    }

    /// <summary>Allows only known-safe MSI flags. Rejects anything unexpected.</summary>
    private static bool AreMsiArgsSafe(string remaining)
    {
        if (string.IsNullOrWhiteSpace(remaining)) return true;

        // Safe tokens that may appear
        var safeTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "/x", "/uninstall", "/qn", "/qb", "/quiet", "/passive", "/norestart",
            "/forcerestart", "reboot=reallysupress", "reboot=reallysuppress",
        };

        foreach (var part in remaining.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Allow = pairs like REBOOT=ReallySuppress
            if (part.Contains('=') && !part.Contains('"') && !part.Contains('\\'))
                continue;
            if (!safeTokens.Contains(part))
                return false;
        }
        return true;
    }

    /// <summary>Validates arguments for non-MSI uninstallers.</summary>
    private static bool ValidateGenericArgs(string args, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(args)) return true;

        foreach (char c in ShellUnsafeChars)
        {
            if (args.Contains(c))
            {
                error = $"contains shell-unsafe character '{c}'";
                return false;
            }
        }

        // Reject any attempt to invoke another executable from args
        string argsLower = args.ToLowerInvariant();
        foreach (var launcher in ShellLaunchers)
        {
            if (argsLower.Contains(launcher.ToLowerInvariant()))
            {
                error = $"contains shell launcher reference '{launcher}'";
                return false;
            }
        }

        return true;
    }

    private static ValidationResult Refuse(string reason)
        => new(false, string.Empty, string.Empty, string.Empty, reason);

    // ── Argument tokenizer ────────────────────────────────────────────────────
    /// <summary>
    /// Splits a Windows argument string into discrete tokens respecting double-quote
    /// grouping. Returns false if the string contains shell metacharacters or
    /// cannot be safely tokenized.
    /// </summary>
    internal static bool TryTokenizeArgs(string args, out IReadOnlyList<string> tokens, out string error)
    {
        error  = string.Empty;
        tokens = Array.Empty<string>();

        if (string.IsNullOrWhiteSpace(args))
        {
            tokens = Array.Empty<string>();
            return true;
        }

        // Reject shell metacharacters before tokenizing
        foreach (char c in ShellUnsafeChars)
        {
            if (args.Contains(c))
            {
                error = $"argument string contains shell-unsafe character '{c}'";
                return false;
            }
        }

        var result = new List<string>();
        int i = 0;

        while (i < args.Length)
        {
            // Skip whitespace between tokens
            while (i < args.Length && args[i] == ' ') i++;
            if (i >= args.Length) break;

            if (args[i] == '"')
            {
                // Quoted token
                i++; // skip opening quote
                int start = i;
                while (i < args.Length && args[i] != '"') i++;
                if (i >= args.Length)
                {
                    error = "argument string contains an unclosed quote";
                    return false;
                }
                result.Add(args[start..i]);
                i++; // skip closing quote
            }
            else
            {
                // Unquoted token — ends at next space
                int start = i;
                while (i < args.Length && args[i] != ' ') i++;
                result.Add(args[start..i]);
            }
        }

        // Post-tokenization: reject any token that looks like a shell launcher
        foreach (var token in result)
        {
            string tokenLower = token.ToLowerInvariant();
            if (ShellLaunchers.Contains(token) ||
                ShellLaunchers.Any(sl => tokenLower.Contains(sl.ToLowerInvariant())))
            {
                error = $"token '{token}' references a shell launcher";
                return false;
            }
        }

        tokens = result;
        return true;
    }

    // ── WinVerifyTrust P/Invoke ───────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint   cbStruct;
        public IntPtr pcwszFilePath;   // LPCWSTR — managed as IntPtr; use Marshal.StringToHGlobalUni
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint   cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint   dwUIChoice;        // WTD_UI_NONE = 2
        public uint   fdwRevocationChecks; // WTD_REVOKE_NONE = 0
        public uint   dwUnionChoice;     // WTD_CHOICE_FILE = 1
        public IntPtr pFile;
        public uint   dwStateAction;     // WTD_STATEACTION_VERIFY = 1
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint   dwProvFlags;       // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT = 0x00000080
        public uint   dwUIContext;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WinTrustData pWinTrustData);

    private static readonly Guid WintrustActionGenericVerifyV2 =
        new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    // WinVerifyTrust return values (from wintrust.h / winerror.h)
    private const uint TRUST_E_NOSIGNATURE          = 0x800B0100;
    private const uint TRUST_E_SUBJECT_NOT_TRUSTED  = 0x800B0004;
    private const uint TRUST_E_EXPLICIT_DISTRUST    = 0x800B0111;
    private const uint TRUST_E_BAD_DIGEST           = 0x80096010;
    private const uint CRYPT_E_SECURITY_SETTINGS    = 0x80092026;
    // Additional GetLastError codes returned alongside TRUST_E_NOSIGNATURE
    // per SDK example "Verifying the Signature of a PE File":
    private const uint TRUST_E_SUBJECT_FORM_UNKNOWN = 0x800B0003;
    private const uint TRUST_E_PROVIDER_UNKNOWN     = 0x800B0001;

    /// <summary>
    /// Authenticode outcome discriminated union.
    /// </summary>
    internal enum AuthenticodeResult
    {
        /// <summary>Valid Authenticode chain — trusted publisher.</summary>
        ValidSigned,
        /// <summary>File exists but carries no Authenticode signature.</summary>
        Unsigned,
        /// <summary>Signature present but invalid, tampered, or explicitly distrusted.</summary>
        InvalidOrTampered,
        /// <summary>WinVerifyTrust call itself failed or is unavailable.</summary>
        VerificationError,
    }

    /// <summary>
    /// Checks Authenticode via WinVerifyTrust.
    ///
    /// Returns:
    ///   ValidSigned       — file has a valid, trusted Authenticode chain.
    ///   Unsigned          — file exists but has no Authenticode signature.
    ///   InvalidOrTampered — signature present but chain invalid / digest mismatch / explicitly distrusted.
    ///   VerificationError — WinVerifyTrust unavailable or threw unexpectedly.
    ///
    /// Legacy tuple overload kept for callsites that have not yet been updated.
    /// </summary>
    internal static (bool valid, bool unsigned, string reason) CheckAuthenticode(string exePath)
    {
        var (outcome, reason) = CheckAuthenticodeDetailed(exePath);
        return outcome switch
        {
            AuthenticodeResult.ValidSigned       => (true,  false, string.Empty),
            AuthenticodeResult.Unsigned          => (false, true,  string.Empty),
            AuthenticodeResult.InvalidOrTampered => (false, false, reason),
            AuthenticodeResult.VerificationError => (false, false, reason),
            _                                    => (false, false, reason),
        };
    }

    internal static (AuthenticodeResult outcome, string reason) CheckAuthenticodeDetailed(string exePath)
    {
        if (!File.Exists(exePath))
            return (AuthenticodeResult.VerificationError, $"File not found: '{exePath}'");

        // Marshal the file path to unmanaged memory explicitly so the pointer
        // remains valid and pinned for the entire duration of the WinVerifyTrust
        // call. Using a managed string field inside a struct written via
        // StructureToPtr is unsafe because the GC may move the string between
        // StructureToPtr and the native call.
        IntPtr pszFilePath = IntPtr.Zero;
        IntPtr pFileInfo   = IntPtr.Zero;
        try
        {
            pszFilePath = Marshal.StringToHGlobalUni(exePath);

            // Build WINTRUST_FILE_INFO with the path as an explicit IntPtr.
            // StructureToPtr is safe here because the struct contains only
            // blittable types (uint and IntPtr) — no managed strings.
            var fileInfo = new WinTrustFileInfo
            {
                cbStruct       = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath  = pszFilePath,
                hFile          = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero,
            };

            pFileInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, pFileInfo, false);

            var trustData = new WinTrustData
            {
                cbStruct            = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice          = 2,            // WTD_UI_NONE
                fdwRevocationChecks = 0,            // WTD_REVOKE_NONE — offline environments
                dwUnionChoice       = 1,            // WTD_CHOICE_FILE
                pFile               = pFileInfo,
                dwStateAction       = 1,            // WTD_STATEACTION_VERIFY
                dwProvFlags         = 0x00000080,   // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };

            var actionGuid = WintrustActionGenericVerifyV2;
            uint hr = WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref trustData);

            // Always release the state handle — required after WTD_STATEACTION_VERIFY.
            trustData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref trustData);

            if (hr == 0)
                return (AuthenticodeResult.ValidSigned, string.Empty);

            if (hr == TRUST_E_NOSIGNATURE)
            {
                // Per the SDK example (Verifying the Signature of a PE File),
                // when WinVerifyTrust returns TRUST_E_NOSIGNATURE, check
                // GetLastError to understand why:
                //   TRUST_E_NOSIGNATURE / TRUST_E_SUBJECT_FORM_UNKNOWN /
                //   TRUST_E_PROVIDER_UNKNOWN / 0  → file has no embedded signature.
                //   Any other value               → access error or malformed file.
                //
                // Note: WinVerifyTrust with WTD_CHOICE_FILE checks only embedded
                // Authenticode signatures. Files that are catalog-signed (common for
                // Windows system DLLs on Server SKUs) will also return
                // TRUST_E_NOSIGNATURE here — they are correctly classified as
                // "no embedded signature" (Unsigned) for the purpose of this check.
                uint lastError = (uint)Marshal.GetLastWin32Error();
                if (lastError == TRUST_E_NOSIGNATURE        ||
                    lastError == TRUST_E_SUBJECT_FORM_UNKNOWN ||
                    lastError == TRUST_E_PROVIDER_UNKNOWN    ||
                    lastError == 0)
                    return (AuthenticodeResult.Unsigned, string.Empty);

                return (AuthenticodeResult.VerificationError,
                    $"Signature verification failed (TRUST_E_NOSIGNATURE, GetLastError=0x{lastError:X8}).");
            }

            // TRUST_E_SUBJECT_FORM_UNKNOWN (0x800B0003): the file format is not
            // recognised by any SIP (Subject Interface Package). This occurs for
            // non-PE files and for zero-byte or structurally invalid PE files.
            // No signature can be present in an unrecognisable file — treat as Unsigned.
            if (hr == TRUST_E_SUBJECT_FORM_UNKNOWN ||
                hr == TRUST_E_PROVIDER_UNKNOWN)
                return (AuthenticodeResult.Unsigned, string.Empty);

            if (hr == TRUST_E_SUBJECT_NOT_TRUSTED ||
                hr == TRUST_E_EXPLICIT_DISTRUST    ||
                hr == TRUST_E_BAD_DIGEST)
                return (AuthenticodeResult.InvalidOrTampered,
                    $"Authenticode verification failed (HRESULT 0x{hr:X8}).");

            if (hr == CRYPT_E_SECURITY_SETTINGS)
                return (AuthenticodeResult.VerificationError,
                    "Authenticode verification unavailable due to system security policy " +
                    "(CRYPT_E_SECURITY_SETTINGS).");

            // Any other non-zero value — the SDK documents these as trust-provider-
            // specific chain errors (certificate errors, timestamp errors, etc.).
            // Treat as verification error (fail-closed) rather than inventing a
            // tamper classification for unrecognised codes.
            return (AuthenticodeResult.VerificationError,
                $"WinVerifyTrust returned 0x{hr:X8}.");
        }
        catch (DllNotFoundException ex)
        {
            return (AuthenticodeResult.VerificationError,
                $"wintrust.dll not available: {ex.Message}");
        }
        catch (Exception ex)
        {
            return (AuthenticodeResult.VerificationError,
                $"WinVerifyTrust call failed: {ex.Message}");
        }
        finally
        {
            if (pFileInfo   != IntPtr.Zero) Marshal.FreeHGlobal(pFileInfo);
            if (pszFilePath != IntPtr.Zero) Marshal.FreeHGlobal(pszFilePath);
        }
    }

    private static bool TryParseCommand(string raw, out string exe, out string args)
    {
        raw = raw.Trim();
        if (raw.Length == 0) { exe = args = string.Empty; return false; }

        // ── Quoted executable: "C:\Program Files\App\uninstall.exe" /S ────────
        if (raw.StartsWith('"'))
        {
            int close = raw.IndexOf('"', 1);
            if (close < 0) { exe = args = string.Empty; return false; }
            exe  = raw[1..close];
            args = raw[(close + 1)..].Trim();
            return !string.IsNullOrWhiteSpace(exe);
        }

        // ── Unquoted executable ──────────────────────────────────────────────
        // Many registry entries store an unquoted path that contains spaces, e.g.
        //   C:\Program Files (x86)\360\Total Security\Uninstall.exe
        // Splitting at the first space would yield "C:\Program". Instead split
        // just past the executable extension, which is unambiguous.
        int end = FindExecutableEnd(raw);
        if (end > 0)
        {
            exe  = raw[..end];
            args = raw[end..].Trim();
            return !string.IsNullOrWhiteSpace(exe);
        }

        // ── No recognisable extension — fall back to the first space ─────────
        int sp = raw.IndexOf(' ');
        if (sp < 0) { exe = raw; args = string.Empty; return !string.IsNullOrWhiteSpace(exe); }
        exe  = raw[..sp];
        args = raw[(sp + 1)..].Trim();
        return !string.IsNullOrWhiteSpace(exe);
    }

    // Executable extensions that may terminate an unquoted uninstall path.
    private static readonly string[] ExecutableExtensions = [".exe", ".com", ".bat", ".cmd"];

    /// <summary>
    /// Index just past the executable extension in an unquoted command line, or -1
    /// when none is found. The extension must be followed by whitespace or the end
    /// of the string, so a directory such as "…\Files.exes\…" cannot match.
    /// </summary>
    private static int FindExecutableEnd(string raw)
    {
        int best = -1;

        foreach (string ext in ExecutableExtensions)
        {
            int i = raw.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;

            int end = i + ext.Length;
            bool atBoundary = end >= raw.Length || char.IsWhiteSpace(raw[end]);
            if (!atBoundary) continue;

            if (best < 0 || end < best) best = end;
        }

        return best;
    }

    private static string ResolveExePath(string exe)
    {
        if (Path.IsPathRooted(exe)) return exe;
        string sys32 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", exe);
        if (File.Exists(sys32)) return sys32;
        string wow = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", exe);
        if (File.Exists(wow)) return wow;
        return exe;
    }
}
