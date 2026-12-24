<#
.SYNOPSIS
    Builds the installer and (optionally) copies it to the sync folder, verifying every step.

.DESCRIPTION
    Fails with a non-zero exit code, and never prints success, when:
      2  the destination folder is unavailable
      3  the Inno Setup compiler (ISCC.exe) is missing
      4  dotnet publish fails
      5  the installer compiler fails
      6  the published version does not match the project version
      7  the expected installer is missing or older than this build (stale)
      8  copying fails
      9  the copied file's SHA-256 does not match the source
    The copy is written to a temporary name, verified, then renamed, so a failed or corrupt copy never
    replaces the installer already in the destination.

.PARAMETER Destination
    Folder to copy the installer to. Default: %FCC_SYNC_DIR%, else D:\FCC Sync Folder.
.PARAMETER NoCopy
    Build and verify only (what build-release.bat does).
.PARAMETER SkipBuild
    Testing only: verify and copy an existing build instead of building. Requires -BuiltAfter.
#>
[CmdletBinding()]
param(
    [string]$Destination = $(if ($env:FCC_SYNC_DIR) { $env:FCC_SYNC_DIR } else { 'D:\FCC Sync Folder' }),
    [string]$IsccPath,
    [switch]$NoCopy,
    [switch]$SkipBuild,
    [datetime]$BuiltAfter,
    [string]$ProjectRoot,
    [string]$PublishDir,
    [string]$InstallerDir
)

$ErrorActionPreference = 'Stop'
# The copy in the destination is named after the release version (from <Version> in the project), e.g.
# ChurchDisplayApp-Setup-1.4.3.exe, so it is obvious which build is in the sync folder. Set below.
$targetName = $null

function Fail([string]$message, [int]$code) {
    Write-Host "[ERROR] $message" -ForegroundColor Red
    Write-Host "Nothing was reported as successful. Exit code $code."
    exit $code
}

# Windows PowerShell 5.1 leaves $PSScriptRoot empty in parameter defaults, so resolve it here.
if (-not $ProjectRoot) { $ProjectRoot = Split-Path -Parent $PSScriptRoot }
Set-Location $ProjectRoot
if (-not $PublishDir)   { $PublishDir   = Join-Path $ProjectRoot 'bin\Publish\win-x64' }
if (-not $InstallerDir) { $InstallerDir = Join-Path $ProjectRoot 'bin\Installer' }

Write-Host '==================================================='
Write-Host 'Church Display App - build and verified sync'
Write-Host '==================================================='

# 1. Destination first, so a missing drive is found before a long build.
if (-not $NoCopy) {
    if (-not (Test-Path -LiteralPath $Destination -PathType Container)) {
        Fail "Destination folder '$Destination' is not available." 2
    }
}

# 2. Build.
if ($SkipBuild) {
    if (-not $PSBoundParameters.ContainsKey('BuiltAfter')) { Fail '-SkipBuild needs -BuiltAfter.' 7 }
    $buildStart = $BuiltAfter
} else {
    if (-not $IsccPath) {
        $onPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        $IsccPath = if ($onPath) { $onPath.Source } else { 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe' }
    }
    if (-not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
        Fail "Inno Setup compiler not found at '$IsccPath'. Install Inno Setup 6 or pass -IsccPath." 3
    }

    # Filesystem timestamps can be slightly coarse; allow 2 seconds.
    $buildStart = (Get-Date).AddSeconds(-2)

    # A clean publish folder, so no file from an earlier build can end up in the installer.
    if (Test-Path -LiteralPath $PublishDir) { Remove-Item -LiteralPath $PublishDir -Recurse -Force }

    Write-Host 'Publishing...'
    & dotnet publish (Join-Path $ProjectRoot 'ChurchDisplayApp.csproj') -c Release --self-contained true --runtime win-x64 `
        -p:PublishSingleFile=false -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false -o $PublishDir
    if ($LASTEXITCODE -ne 0) { Fail "dotnet publish failed (exit $LASTEXITCODE)." 4 }

    Write-Host 'Creating installer...'
    & $IsccPath (Join-Path $ProjectRoot 'ChurchDisplayApp.iss')
    if ($LASTEXITCODE -ne 0) { Fail "Installer compiler failed (exit $LASTEXITCODE)." 5 }
}

# 3. Version: the published exe must carry the project's version.
$exe = Join-Path $PublishDir 'ChurchDisplayApp.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { Fail "Published app not found at '$exe'." 6 }
$fileVersion = (Get-Item -LiteralPath $exe).VersionInfo.FileVersion
[xml]$proj = Get-Content -LiteralPath (Join-Path $ProjectRoot 'ChurchDisplayApp.csproj') -Raw
$projectVersion = @($proj.Project.PropertyGroup | ForEach-Object { $_.FileVersion } | Where-Object { $_ })[0]
if (-not $projectVersion) { Fail 'Could not read FileVersion from ChurchDisplayApp.csproj.' 6 }
if ($fileVersion -ne $projectVersion) {
    Fail "Published app is version '$fileVersion' but the project is '$projectVersion'." 6
}
$releaseVersion = @($proj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
if (-not $releaseVersion -or -not $fileVersion.StartsWith("$releaseVersion.")) {
    Fail "Project <Version> '$releaseVersion' does not match FileVersion '$fileVersion'." 6
}
$targetName = "ChurchDisplayApp-Setup-$releaseVersion.exe"

# 4. The installer must be the one for this version, made by this build.
$installer = Join-Path $InstallerDir "ChurchDisplayApp-$fileVersion-Setup.exe"
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) {
    Fail "Expected installer '$installer' was not produced." 7
}
$installerTime = (Get-Item -LiteralPath $installer).LastWriteTime
if ($installerTime -lt $buildStart) {
    Fail "Installer '$installer' ($installerTime) is older than this build ($buildStart): it is stale." 7
}
if (-not $SkipBuild -and (Get-Item -LiteralPath $exe).LastWriteTime -lt $buildStart) {
    Fail "Published app '$exe' is older than this build: publish did not refresh it." 7
}
$sourceHash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
Write-Host "Installer verified: $(Split-Path -Leaf $installer) (version $fileVersion, SHA-256 $sourceHash)"

if ($NoCopy) {
    Write-Host "Build complete and verified. Installer: $installer"
    exit 0
}

# 5. Copy to a temporary name, verify, then put it in place.
$partial = Join-Path $Destination "$targetName.partial"
$final = Join-Path $Destination $targetName
try {
    Copy-Item -LiteralPath $installer -Destination $partial -Force
} catch {
    Remove-Item -LiteralPath $partial -Force -ErrorAction SilentlyContinue
    Fail "Copy to '$Destination' failed: $($_.Exception.Message)" 8
}

$copyHash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash
if ($copyHash -ne $sourceHash) {
    Remove-Item -LiteralPath $partial -Force -ErrorAction SilentlyContinue
    Fail "Copied installer does not match the source (SHA-256 $copyHash vs $sourceHash). The existing installer in the destination was left alone." 9
}

try {
    Move-Item -LiteralPath $partial -Destination $final -Force
} catch {
    Fail "Could not put the verified installer in place at '$final': $($_.Exception.Message)" 8
}

$finalHash = (Get-FileHash -LiteralPath $final -Algorithm SHA256).Hash
if ($finalHash -ne $sourceHash) { Fail "Installer at '$final' does not match the source after the rename." 9 }

Write-Host ''
Write-Host "Sync complete and verified: $final" -ForegroundColor Green
Write-Host "Version $fileVersion, SHA-256 $finalHash"
exit 0
