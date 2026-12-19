<#
    Tyxov Tools - command-line installer.

    One line, no admin, no .NET to install first:

        irm https://raw.githubusercontent.com/Tyxov/TyxovTools/main/install.ps1 | iex

    It asks GitHub for the newest release, downloads the setup wizard from it,
    runs that wizard quietly, then launches the app. Everything lands in your
    own profile (%LocalAppData%\Programs\Tyxov Tools), so no elevation prompt
    ever appears.

    Requirements: Windows 10 1809+ or Windows 11, 64-bit.

    Switches (only usable when the file is run directly, not piped):

        .\install.ps1 -Repo someone/TyxovTools   # pull from another fork
        .\install.ps1 -Launch:$false             # install, do not start the app
#>
[CmdletBinding()]
param(
    # The GitHub "owner/repo" that publishes the releases.
    [string]$Repo = 'Tyxov/TyxovTools',

    # Start the app once the wizard has finished.
    [bool]$Launch = $true
)

$ErrorActionPreference = 'Stop'

# PowerShell 5.1 still negotiates TLS 1.0 by default on older builds, which
# GitHub refuses. Pin 1.2 before the first request.
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Write-Step([string]$Text) { Write-Host "  $Text" -ForegroundColor Cyan }
function Write-Ok([string]$Text)   { Write-Host "  $Text" -ForegroundColor Green }
function Write-Warn2([string]$Text){ Write-Host "  $Text" -ForegroundColor Yellow }

Write-Host ""
Write-Host "  Tyxov Tools installer" -ForegroundColor Magenta
Write-Host ""

$api = "https://api.github.com/repos/$Repo/releases/latest"
Write-Step "Looking up the newest release of $Repo ..."

try {
    # GitHub rejects requests with no User-Agent, so send one.
    $headers = @{
        'User-Agent' = 'TyxovTools-Installer'
        'Accept'     = 'application/vnd.github+json'
    }
    $release = Invoke-RestMethod -Uri $api -Headers $headers -UseBasicParsing
}
catch {
    Write-Host "  Could not read the release list from GitHub." -ForegroundColor Red
    Write-Host "  $($_.Exception.Message)" -ForegroundColor Red
    Write-Host ""
    Write-Host "  Grab the setup by hand instead:" -ForegroundColor Yellow
    Write-Host "  https://github.com/$Repo/releases/latest" -ForegroundColor Yellow
    exit 1
}

$tag = $release.tag_name
if (-not $tag) { $tag = $release.name }

$asset = @($release.assets) |
    Where-Object { $_.name -like '*.exe' } |
    Sort-Object { if ($_.name -like '*Setup*') { 0 } else { 1 } } |
    Select-Object -First 1

if (-not $asset) {
    Write-Host "  Release $tag has no .exe attached yet." -ForegroundColor Red
    Write-Host "  https://github.com/$Repo/releases/latest" -ForegroundColor Yellow
    exit 1
}

$setup = Join-Path $env:TEMP $asset.name
Write-Step "Downloading $tag ($([Math]::Round($asset.size / 1MB, 1)) MB) ..."

Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $setup -UseBasicParsing

if (-not (Test-Path -LiteralPath $setup)) {
    Write-Host "  The download did not complete." -ForegroundColor Red
    exit 1
}

Write-Ok "Saved to $setup"
Write-Step "Installing (no admin needed) ..."

# /SILENT keeps a progress bar on screen but skips every page. The wizard is
# per-user, so nothing here asks for elevation.
$setupArgs = @('/SILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CLOSEAPPLICATIONS')
$proc = Start-Process -FilePath $setup -ArgumentList $setupArgs -Wait -PassThru

if ($proc.ExitCode -ne 0) {
    Write-Host "  The wizard reported code $($proc.ExitCode)." -ForegroundColor Red
    Write-Host "  Run it yourself to see why: $setup" -ForegroundColor Yellow
    exit $proc.ExitCode
}

Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue

$app = Join-Path $env:LOCALAPPDATA 'Programs\Tyxov Tools\TyxovTools.exe'
if (-not (Test-Path -LiteralPath $app)) {
    Write-Warn2 "Installed, but the app was not found at $app."
    Write-Warn2 "Launch it from the Start Menu instead."
    exit 0
}

Write-Ok "Tyxov Tools $tag is installed."

if ($Launch) {
    Write-Step "Starting ..."
    Start-Process -FilePath $app
}

Write-Host ""
