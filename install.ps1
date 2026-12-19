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

$latest = "https://github.com/$Repo/releases/latest"
Write-Step "Looking up the newest release of $Repo ..."

# Deliberately not api.github.com. Unauthenticated REST calls are capped at 60
# per hour per IP, and anyone behind a shared or carrier-grade NAT can arrive to
# find that budget already spent — which reads as a broken installer. The
# /releases/latest page just redirects to the newest tag, and the
# expanded_assets fragment lists what it carries, so the lookup needs no API.
$tag = $null
$name = $null

try {
    $page = Invoke-WebRequest -Uri $latest -UseBasicParsing
    $tag  = ($page.BaseResponse.ResponseUri.AbsolutePath -split '/')[-1]

    # The links on that fragment are root-relative, so only the file name is
    # taken from them and the URL is rebuilt against $Repo. Matching the whole
    # path instead would bake this repo's owner into the link and quietly break
    # the -Repo switch.
    $assets = (Invoke-WebRequest -Uri "https://github.com/$Repo/releases/expanded_assets/$tag" -UseBasicParsing).Content
    $name = [regex]::Matches($assets, '/releases/download/[^"]+?\.exe') |
        ForEach-Object { Split-Path $_.Value -Leaf } |
        Sort-Object { if ($_ -like '*Setup*') { 0 } else { 1 } } |
        Select-Object -First 1
}
catch {
    $tag  = $null
    $name = $null
}

if (-not $tag -or -not $name) {
    Write-Host "  Could not reach GitHub for the newest release." -ForegroundColor Red
    Write-Host ""
    Write-Host "  Grab the setup by hand instead:" -ForegroundColor Yellow
    Write-Host "  $latest" -ForegroundColor Yellow
    throw "Tyxov Tools: install stopped."
}

$url   = "https://github.com/$Repo/releases/download/$tag/$name"
$setup = Join-Path $env:TEMP $name
Write-Step "Downloading $tag ..."

Invoke-WebRequest -Uri $url -OutFile $setup -UseBasicParsing

if (-not (Test-Path -LiteralPath $setup)) {
    Write-Host "  The download did not complete." -ForegroundColor Red
    throw "Tyxov Tools: install stopped."
}

Write-Ok "Saved to $setup"
Write-Step "Installing (no admin needed) ..."

# /SILENT keeps a progress bar on screen but skips every page. The wizard is
# per-user, so nothing here asks for elevation.
#
# Nothing below uses 'exit': the documented way to run this file is
# "irm ... | iex", and inside that pipeline an exit tears down the caller's
# entire PowerShell session, which the user sees as the window vanishing.
$setupArgs = @('/SILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CLOSEAPPLICATIONS')
$proc = Start-Process -FilePath $setup -ArgumentList $setupArgs -Wait -PassThru

if ($proc.ExitCode -ne 0) {
    Write-Host "  The wizard reported code $($proc.ExitCode)." -ForegroundColor Red
    Write-Host "  Run it yourself to see why: $setup" -ForegroundColor Yellow
    throw "Tyxov Tools: install stopped."
}

Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue

$app = Join-Path $env:LOCALAPPDATA 'Programs\Tyxov Tools\TyxovTools.exe'
if (-not (Test-Path -LiteralPath $app)) {
    Write-Warn2 "Installed, but the app was not found at $app."
    Write-Warn2 "Launch it from the Start Menu instead."
    return
}

Write-Ok "Tyxov Tools $tag is installed."

if ($Launch) {
    Write-Step "Starting ..."
    Start-Process -FilePath $app
}

Write-Host ""
