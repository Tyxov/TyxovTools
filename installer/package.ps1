<#
    Tyxov Tools — release packager.

    Publishes the self-contained 64-bit build, then compiles the Inno Setup
    script into one setup wizard you can hand to anyone.

        powershell -ExecutionPolicy Bypass -File installer\package.ps1

    Output:
        dist\TyxovTools-Setup-<version>.exe

    Needs Inno Setup 6 on the build machine (not on the target machine):
        winget install JRSoftware.InnoSetup
#>
[CmdletBinding()]
param(
    # Publish configuration to build.
    [string]$Configuration = 'Release',

    # Path to ISCC.exe. Auto-detected from the usual install locations when omitted.
    [string]$IsccPath,

    # Skip re-running dotnet publish and only re-compile the installer.
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

# dotnet and ISCC write progress and warnings to stderr. PowerShell 7.4+ promotes
# any native stderr line to a terminating error while $ErrorActionPreference is
# Stop, which aborts a build that is actually fine. Success is judged from
# $LASTEXITCODE below, so switch that promotion off.
$PSNativeCommandUseErrorActionPreference = $false

$RepoRoot   = Split-Path -Parent $PSScriptRoot          # ...\TyxovTools\TyxovTools
$Project    = Join-Path $RepoRoot 'TyxovTools.csproj'
$PublishDir = Join-Path $RepoRoot 'bin\publish\win-x64'
$DistRoot   = Join-Path $RepoRoot 'dist'
$IssFile    = Join-Path $PSScriptRoot 'TyxovTools.iss'

if (-not (Test-Path -LiteralPath $Project)) {
    throw "TyxovTools.csproj was not found at '$Project'."
}
if (-not (Test-Path -LiteralPath $IssFile)) {
    throw "TyxovTools.iss was not found at '$IssFile'."
}

if (-not $SkipBuild) {
    Write-Host "Publishing $Configuration build ..."
    & dotnet publish $Project -c $Configuration -p:PublishProfile=win-x64 -v m
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
}

$exe = Join-Path $PublishDir 'TyxovTools.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    throw "Publish output '$exe' is missing. Run without -SkipBuild first."
}

$version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion

# A CI build stamps the informational version with "+<commit>" (ProductVersion
# carries it through). Inno Setup's version fields only accept dotted numbers, so
# an unsanitised value fails the compile on a runner even though the same build
# works on a workstation.
if ($version) { $version = ($version -split '\+')[0].Trim() }
if (-not $version) { $version = '1.0.0' }

# ── Locate the Inno Setup compiler ──────────────────────────────────────────
if (-not $IsccPath) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    $onPath = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($onPath) { $candidates += $onPath.Source }
    $IsccPath = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if (-not $IsccPath) {
    throw "Inno Setup 6 was not found. Install it with: winget install JRSoftware.InnoSetup"
}

New-Item -ItemType Directory -Force -Path $DistRoot | Out-Null

# Clear artifacts left by the older PowerShell-installer layout so the dist
# folder only ever shows the current deliverable.
foreach ($legacy in @(
        (Join-Path $DistRoot "TyxovTools-$version-win-x64.zip"),
        (Join-Path $DistRoot "TyxovTools-$version-win-x64"))) {
    if (Test-Path -LiteralPath $legacy) { Remove-Item -LiteralPath $legacy -Recurse -Force }
}

Write-Host "Compiling installer with $IsccPath ..."
& $IsccPath "/DAppVersion=$version" $IssFile
if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)." }

$setup  = Join-Path $DistRoot "TyxovTools-Setup-$version.exe"
$setupMb = [Math]::Round((Get-Item -LiteralPath $setup).Length / 1MB, 1)
Write-Host ""
Write-Host "Installer: $setup ($setupMb MB)"
