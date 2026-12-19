using System.IO;
using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// AppRemovalService is the highest-risk class — a bug here could execute
/// something unintended. These tests exercise only the read-only validation
/// surface (ValidateWin32Removal / ValidateStoreRemoval and the internal
/// tokenizer / Authenticode helpers). No process is ever started and no real
/// removal is performed.
///
/// Files used as "existing uninstallers" are zero-byte placeholders created
/// under %LocalAppData% (an allowed root) or the temp directory, and are always
/// removed in Dispose.
/// </summary>
public class AppRemovalServiceTests : IDisposable
{
    private static readonly string LocalAppData =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private readonly string _allowedDir =
        Path.Combine(LocalAppData, "tyxov-removal-test-" + Guid.NewGuid().ToString("N"));

    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "tyxov-removal-tmp-" + Guid.NewGuid().ToString("N"));

    // A well-formed MSI product code (upper-case hex).
    private const string ProductCode = "{90160000-008C-0000-1000-0000000FF1CE}";

    private readonly AppRemovalService _svc = new(new RemovalLogService());

    public AppRemovalServiceTests()
    {
        Directory.CreateDirectory(_allowedDir);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_allowedDir, recursive: true); } catch { }
        try { Directory.Delete(_tempRoot,   recursive: true); } catch { }
    }

    private string MakeFile(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, Array.Empty<byte>());
        return path;
    }

    private static AppEntry Win32(string uninstallString, RemovalStatus status = RemovalStatus.Optional)
        => new()
        {
            Id = "test",
            DisplayName = "Test App",
            UninstallString = uninstallString,
            RemovalStatus = status,
        };

    // ── Pre-flight refusals (pure, no file access) ──────────────────────────

    [Fact]
    public void ValidateWin32_ProtectedSystemComponent_IsRefused()
    {
        var result = _svc.ValidateWin32Removal(
            Win32("C:\\x\\uninstall.exe", RemovalStatus.ProtectedSystemComponent));

        Assert.False(result.IsValid);
        Assert.Contains("Protected system component", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_NoUninstallCommand_IsRefused()
    {
        var result = _svc.ValidateWin32Removal(Win32(string.Empty));

        Assert.False(result.IsValid);
        Assert.Contains("No uninstall command", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_PathTraversal_IsRefused()
    {
        var result = _svc.ValidateWin32Removal(Win32("\"C:\\apps\\..\\evil.exe\""));

        Assert.False(result.IsValid);
        Assert.Contains("path traversal", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_UnresolvedEnvironmentVariable_IsRefused()
    {
        var result = _svc.ValidateWin32Removal(Win32("\"%TYXOV_NOPE%\\uninstall.exe\""));

        Assert.False(result.IsValid);
        Assert.Contains("unexpanded environment variables", result.RefusalReason);
    }

    [Theory]
    [InlineData("cmd.exe /c del something")]
    [InlineData("powershell.exe -Command x")]
    [InlineData("wscript.exe script.vbs")]
    [InlineData("rundll32.exe foo.dll,Entry")]
    public void ValidateWin32_ShellLauncher_IsRefused(string uninstallString)
    {
        var result = _svc.ValidateWin32Removal(Win32(uninstallString));

        Assert.False(result.IsValid);
        Assert.Contains("shell launcher", result.RefusalReason);
    }

    // ── Allowlist ───────────────────────────────────────────────────────────

    [Fact]
    public void ValidateWin32_ExeNotInAllowlist_IsRefused()
    {
        string path = MakeFile(_allowedDir, "evil.exe");

        var result = _svc.ValidateWin32Removal(Win32($"\"{path}\""));

        Assert.False(result.IsValid);
        Assert.Contains("not in the uninstaller allowlist", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_MissingExe_IsRefused()
    {
        string missing = Path.Combine(_allowedDir, "uninstall.exe");

        var result = _svc.ValidateWin32Removal(Win32($"\"{missing}\""));

        Assert.False(result.IsValid);
        Assert.Contains("not found", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_UnquotedPathContainingSpaces_IsNotCutAtFirstSpace()
    {
        // Registry entries commonly store an UNQUOTED path that contains spaces,
        // e.g. "C:\Program Files (x86)\360\Total Security\Uninstall.exe".
        // Splitting at the first space yields "C:\Program" and refuses a valid
        // uninstaller, so the split must use the executable extension boundary.
        string spacedDir = Path.Combine(_allowedDir, "My App");
        Directory.CreateDirectory(spacedDir);
        string path = MakeFile(spacedDir, "uninstall.exe");

        var result = _svc.ValidateWin32Removal(Win32($"{path} /S"));

        // The placeholder is unsigned, so it is still refused — but only by the
        // signature gate, never because the path was mis-parsed or not found.
        Assert.False(result.IsValid);
        Assert.DoesNotContain("not found", result.RefusalReason);
        Assert.DoesNotContain("Could not parse", result.RefusalReason);
    }

    // ── Injection / argument safety ─────────────────────────────────────────

    [Theory]
    [InlineData("/S & del")]
    [InlineData("/S | more")]
    [InlineData("/S ; shutdown")]
    [InlineData("/S > out.txt")]
    [InlineData("/S < in.txt")]
    [InlineData("/S `whoami`")]
    public void ValidateWin32_ShellUnsafeArguments_AreRefused(string args)
    {
        string path = MakeFile(_allowedDir, "uninstall.exe");

        var result = _svc.ValidateWin32Removal(Win32($"\"{path}\" {args}"));

        Assert.False(result.IsValid);
        Assert.Contains("safety check", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_UnsignedUninstaller_IsRefused()
    {
        // Passes allowlist, root, and argument checks, then fails the final
        // Authenticode gate — an unsigned placeholder must never be executed.
        string path = MakeFile(_allowedDir, "uninstall.exe");

        var result = _svc.ValidateWin32Removal(Win32($"\"{path}\" /S"));

        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.RefusalReason));
    }

    // ── MSI validation ──────────────────────────────────────────────────────

    [Fact]
    public void ValidateWin32_MsiValidProductCode_IsAccepted()
    {
        var result = _svc.ValidateWin32Removal(Win32($"MsiExec.exe /X{ProductCode}"));

        Assert.True(result.IsValid);
        Assert.Equal($"/X{ProductCode} REBOOT=ReallySuppress", result.ResolvedArguments);
        Assert.Equal(string.Empty, result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_MsiLowercaseCodeAndUninstallVerb_IsAccepted()
    {
        string lower = ProductCode.ToLowerInvariant();
        var result = _svc.ValidateWin32Removal(Win32($"MsiExec.exe /uninstall {lower}"));

        Assert.True(result.IsValid);
        Assert.Equal($"/X{lower} REBOOT=ReallySuppress", result.ResolvedArguments);
    }

    [Fact]
    public void ValidateWin32_MsiNoArguments_IsRefused()
    {
        var result = _svc.ValidateWin32Removal(Win32("MsiExec.exe"));

        Assert.False(result.IsValid);
        Assert.Contains("without arguments", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_MsiWithoutRemovalVerb_IsRefused()
    {
        // /i is an install verb — must be refused.
        var result = _svc.ValidateWin32Removal(Win32($"MsiExec.exe /i{ProductCode}"));

        Assert.False(result.IsValid);
        Assert.Contains("removal verb", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_MsiWithoutProductCode_IsRefused()
    {
        var result = _svc.ValidateWin32Removal(Win32("MsiExec.exe /X"));

        Assert.False(result.IsValid);
        Assert.Contains("valid product code", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_MsiMalformedProductCode_IsRefused()
    {
        var result = _svc.ValidateWin32Removal(Win32("MsiExec.exe /X{NOT-A-GUID}"));

        Assert.False(result.IsValid);
        Assert.Contains("valid product code", result.RefusalReason);
    }

    [Fact]
    public void ValidateWin32_MsiUnexpectedFlag_IsRefused()
    {
        var result = _svc.ValidateWin32Removal(Win32($"MsiExec.exe /X{ProductCode} /evilflag"));

        Assert.False(result.IsValid);
        Assert.Contains("unexpected flags", result.RefusalReason);
    }

    // ── Tokenizer ───────────────────────────────────────────────────────────

    [Fact]
    public void Tokenize_EmptyOrWhitespace_ReturnsTrueWithNoTokens()
    {
        Assert.True(AppRemovalService.TryTokenizeArgs(string.Empty, out var a, out _));
        Assert.Empty(a);
        Assert.True(AppRemovalService.TryTokenizeArgs("   ", out var b, out _));
        Assert.Empty(b);
    }

    [Fact]
    public void Tokenize_SplitsOnWhitespace()
    {
        Assert.True(AppRemovalService.TryTokenizeArgs("/S /norestart all", out var tokens, out _));
        Assert.Equal(new[] { "/S", "/norestart", "all" }, tokens);
    }

    [Fact]
    public void Tokenize_RespectsDoubleQuoteGrouping()
    {
        Assert.True(AppRemovalService.TryTokenizeArgs(
            "/S \"C:\\Program Files\\My App\"", out var tokens, out _));
        Assert.Equal(new[] { "/S", "C:\\Program Files\\My App" }, tokens);
    }

    [Fact]
    public void Tokenize_UnclosedQuote_Fails()
    {
        Assert.False(AppRemovalService.TryTokenizeArgs("\"/S unclosed", out _, out string error));
        Assert.Contains("unclosed quote", error);
    }

    [Theory]
    [InlineData("/S & del")]
    [InlineData("/S | more")]
    [InlineData("/S ; rm")]
    [InlineData("/S `x`")]
    public void Tokenize_ShellUnsafeCharacter_Fails(string args)
    {
        Assert.False(AppRemovalService.TryTokenizeArgs(args, out _, out string error));
        Assert.Contains("shell-unsafe", error);
    }

    [Fact]
    public void Tokenize_ShellLauncherToken_Fails()
    {
        Assert.False(AppRemovalService.TryTokenizeArgs("cmd.exe /c whoami", out _, out string error));
        Assert.Contains("shell launcher", error);
    }

    // ── Store removal ───────────────────────────────────────────────────────

    [Fact]
    public void ValidateStore_MissingPackageFullName_IsRefused()
    {
        var app = new AppEntry { Id = "s", DisplayName = "Store App", PackageFamilyName = "Foo_8wekyb3d8bbwe" };

        var result = _svc.ValidateStoreRemoval(app);

        Assert.False(result.IsValid);
        Assert.Contains("Package full name unavailable", result.RefusalReason);
    }

    [Theory]
    [InlineData("Microsoft.VCLibs_8wekyb3d8bbwe")]
    [InlineData("Microsoft.NET.Native.Framework.2.2_8wekyb3d8bbwe")]
    public void ValidateStore_FrameworkOrVCLibs_IsRefused(string family)
    {
        var app = new AppEntry
        {
            Id = "s", DisplayName = "Framework",
            PackageFamilyName = family,
            PackageFullName = family + "_1.0",
        };

        var result = _svc.ValidateStoreRemoval(app);

        Assert.False(result.IsValid);
        Assert.Contains("framework package", result.RefusalReason);
    }

    [Fact]
    public void ValidateStore_ProtectedSystemComponent_IsRefused()
    {
        var app = new AppEntry
        {
            Id = "s", DisplayName = "Protected",
            PackageFamilyName = "Foo_8wekyb3d8bbwe",
            PackageFullName = "Foo_1.0_x64__8wekyb3d8bbwe",
            RemovalStatus = RemovalStatus.ProtectedSystemComponent,
        };

        var result = _svc.ValidateStoreRemoval(app);

        Assert.False(result.IsValid);
        Assert.Contains("Protected system component", result.RefusalReason);
    }

    [Fact]
    public void ValidateStore_ValidApp_IsAccepted()
    {
        var app = new AppEntry
        {
            Id = "s", DisplayName = "Some App",
            PackageFamilyName = "SomeApp_8wekyb3d8bbwe",
            PackageFullName = "SomeApp_1.0.0.0_x64__8wekyb3d8bbwe",
        };

        var result = _svc.ValidateStoreRemoval(app);

        Assert.True(result.IsValid);
        Assert.Equal(app.PackageFullName, result.ResolvedArguments);
        Assert.Contains("PackageManager", result.ResolvedExePath);
    }

    // ── Authenticode outcome mapping ────────────────────────────────────────

    [Fact]
    public void Authenticode_MissingFile_IsVerificationError()
    {
        string missing = Path.Combine(_tempRoot, "does-not-exist.exe");

        var (outcome, reason) = AppRemovalService.CheckAuthenticodeDetailed(missing);

        Assert.Equal(AppRemovalService.AuthenticodeResult.VerificationError, outcome);
        Assert.Contains("not found", reason);
    }

    [Fact]
    public void Authenticode_UnsignedFile_NeverReportsValidSigned()
    {
        string file = MakeFile(_tempRoot, "not-signed.bin");

        var (outcome, _) = AppRemovalService.CheckAuthenticodeDetailed(file);

        // A zero-byte placeholder is never trusted: it is either classified as
        // Unsigned or the verification itself fails. It must never be ValidSigned.
        Assert.NotEqual(AppRemovalService.AuthenticodeResult.ValidSigned, outcome);
    }

    [Fact]
    public void Authenticode_LegacyWrapper_MapsMissingFileToNotValidNotUnsigned()
    {
        string missing = Path.Combine(_tempRoot, "nope.exe");

        var (valid, unsigned, reason) = AppRemovalService.CheckAuthenticode(missing);

        Assert.False(valid);
        Assert.False(unsigned);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }
}
