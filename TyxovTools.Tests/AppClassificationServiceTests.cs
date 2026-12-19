using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// Locks the pure classification rules that decide protected vs. removable.
/// These tests guard the gatekeeper against drifting toward over-broad matches
/// (the removal dialog trusts whatever status this returns).
/// </summary>
public class AppClassificationServiceTests
{
    private static (AppCategory Category, RemovalStatus Status, string Reason) Classify(
        string name,
        string publisher = "Contoso Ltd",
        string uninstall = @"C:\Program Files\Contoso\uninstall.exe",
        string packageFamilyName = "",
        AppType appType = AppType.Win32,
        bool systemComponent = false)
        => AppClassificationService.Classify(
            name, publisher, uninstall, packageFamilyName, appType, systemComponent);

    [Fact]
    public void SystemComponentFlag_IsProtected()
    {
        var r = Classify("Any Entry", uninstall: "", systemComponent: true);
        Assert.Equal(RemovalStatus.ProtectedSystemComponent, r.Status);
        Assert.Equal(AppCategory.SystemComponent, r.Category);
    }

    [Fact]
    public void WindowsDefender_IsProtected()
        => Assert.Equal(RemovalStatus.ProtectedSystemComponent,
                        Classify("Windows Defender Antivirus").Status);

    [Fact]
    public void DotNetRuntime_IsProtected()
        => Assert.Equal(RemovalStatus.ProtectedSystemComponent,
                        Classify("Microsoft .NET 8.0 Runtime").Status);

    [Fact]
    public void VcRedistributable_IsProtected()
        => Assert.Equal(RemovalStatus.ProtectedSystemComponent,
                        Classify("Microsoft Visual C++ 2015-2022 Redistributable (x64)").Status);

    [Fact]
    public void MicrosoftWindowsPublisher_IsProtected()
        => Assert.Equal(RemovalStatus.ProtectedSystemComponent,
                        Classify("Some Windows Feature", publisher: "Microsoft Windows").Status);

    [Fact]
    public void StoreOsCriticalPrefix_IsProtected()
        => Assert.Equal(RemovalStatus.ProtectedSystemComponent,
                        Classify("Microsoft Store", publisher: "Microsoft Corporation",
                                 uninstall: "", packageFamilyName: "Microsoft.WindowsStore_8wekyb3d8bbwe",
                                 appType: AppType.StoreApp).Status);

    [Fact]
    public void StoreInboxApp_IsOptional()
        // Inbox apps Windows lets a user remove (Calculator, Photos…) must stay
        // removable — only OS-critical prefixes are protected.
        => Assert.Equal(RemovalStatus.Optional,
                        Classify("Calculator", publisher: "Microsoft Corporation",
                                 uninstall: "", packageFamilyName: "Microsoft.WindowsCalculator_8wekyb3d8bbwe",
                                 appType: AppType.StoreApp).Status);

    [Fact]
    public void StoreNonOsPackage_IsNotProtected()
        => Assert.Equal(RemovalStatus.Optional,
                        Classify("Network Connectivity", uninstall: "",
                                 packageFamilyName: "Microsoft.NetworkConnectivity_8wekyb3d8bbwe",
                                 appType: AppType.StoreApp).Status);

    [Fact]
    public void OrdinaryThirdPartyApp_IsOptional()
    {
        var r = Classify("Adobe Acrobat Reader DC", publisher: "Adobe Inc.");
        Assert.Equal(RemovalStatus.Optional, r.Status);
        Assert.Equal(AppCategory.ThirdParty, r.Category);
    }

    [Fact]
    public void MicrosoftApp_IsOptionalButCategorisedMicrosoft()
    {
        var r = Classify("Microsoft 365", publisher: "Microsoft Corporation");
        Assert.Equal(RemovalStatus.Optional, r.Status);
        Assert.Equal(AppCategory.Microsoft, r.Category);
    }

    [Fact]
    public void NoUninstallPath_IsNotRecommended()
        => Assert.Equal(RemovalStatus.NotRecommended,
                        Classify("Mystery Tool", uninstall: "").Status);
}
