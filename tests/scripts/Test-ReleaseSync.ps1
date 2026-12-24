<#
    Tests for scripts\release-sync.ps1 and sync-fcc.bat. Everything happens in a throwaway temp folder:
    every run passes an explicit -Destination (or FCC_SYNC_DIR) inside it, so the real sync folder is never
    used, and -SkipBuild with a fake installer means nothing is built or published. Exit code 0 = all passed.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script = Join-Path $root 'scripts\release-sync.ps1'
$work = Join-Path ([IO.Path]::GetTempPath()) ("cda-release-test-" + [guid]::NewGuid().ToString('N'))
$failures = 0

function Run([string[]]$extra) {
    # Continue: in Windows PowerShell 5.1 a child's stderr would otherwise throw here.
    $ErrorActionPreference = 'Continue'
    $out = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $script @extra 2>&1
    return @{ Code = $LASTEXITCODE; Out = ($out -join "`n") }
}

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { Write-Host "PASS  $name" -ForegroundColor Green }
    else { Write-Host "FAIL  $name $detail" -ForegroundColor Red; $script:failures++ }
}

try {
    New-Item -ItemType Directory -Path $work | Out-Null
    $publish = Join-Path $work 'publish'; New-Item -ItemType Directory $publish | Out-Null
    $installers = Join-Path $work 'installer'; New-Item -ItemType Directory $installers | Out-Null
    $dest = Join-Path $work 'sync'; New-Item -ItemType Directory $dest | Out-Null

    # A real app exe (for its version), and a fake installer for that version.
    $builtExe = Join-Path $root 'bin\Release\net8.0-windows\ChurchDisplayApp.exe'
    if (-not (Test-Path $builtExe)) { throw "Build the app first: $builtExe not found" }
    Copy-Item $builtExe (Join-Path $publish 'ChurchDisplayApp.exe')
    $version = (Get-Item (Join-Path $publish 'ChurchDisplayApp.exe')).VersionInfo.FileVersion
    $installer = Join-Path $installers "ChurchDisplayApp-$version-Setup.exe"
    $bytes = New-Object byte[] 200000; (New-Object Random 7).NextBytes($bytes)
    [IO.File]::WriteAllBytes($installer, $bytes)
    $common = @('-PublishDir', $publish, '-InstallerDir', $installers)
    [xml]$proj = Get-Content (Join-Path $root 'ChurchDisplayApp.csproj') -Raw
    $releaseVersion = @($proj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
    $targetName = "ChurchDisplayApp-Setup-$releaseVersion.exe"
    $fresh = (Get-Date).AddMinutes(-1).ToString('o')

    # Missing compiler: fails before building anything.
    $r = Run (@('-Destination', $dest, '-IsccPath', (Join-Path $work 'no\ISCC.exe')) + $common)
    Check 'missing compiler exits 3' ($r.Code -eq 3) $r.Out
    Check 'missing compiler leaves the publish folder alone' (Test-Path (Join-Path $publish 'ChurchDisplayApp.exe'))

    # Unavailable destination.
    $r = Run (@('-Destination', (Join-Path $work 'offline-drive'), '-SkipBuild', '-BuiltAfter', $fresh) + $common)
    Check 'unavailable destination exits 2' ($r.Code -eq 2) $r.Out

    # Old installer (made before this build).
    (Get-Item $installer).LastWriteTime = (Get-Date).AddDays(-30)
    $r = Run (@('-Destination', $dest, '-SkipBuild', '-BuiltAfter', $fresh) + $common)
    Check 'stale installer exits 7' ($r.Code -eq 7) $r.Out
    Check 'stale installer is not copied' (-not (Test-Path (Join-Path $dest $targetName)))
    (Get-Item $installer).LastWriteTime = Get-Date

    # Missing installer for this version.
    $other = Join-Path $work 'empty-installers'; New-Item -ItemType Directory $other | Out-Null
    $r = Run @('-Destination', $dest, '-SkipBuild', '-BuiltAfter', $fresh, '-PublishDir', $publish, '-InstallerDir', $other)
    Check 'missing installer exits 7' ($r.Code -eq 7) $r.Out

    # Wrong version: the published exe is not this project's build.
    $wrong = Join-Path $work 'wrong-publish'; New-Item -ItemType Directory $wrong | Out-Null
    Set-Content -Path (Join-Path $wrong 'ChurchDisplayApp.exe') -Value 'not an app'
    $r = Run @('-Destination', $dest, '-SkipBuild', '-BuiltAfter', $fresh, '-PublishDir', $wrong, '-InstallerDir', $installers)
    Check 'wrong version exits 6' ($r.Code -eq 6) $r.Out

    # Failed copy: the destination file is locked. The installer already there must be left untouched.
    $existing = Join-Path $dest $targetName
    Set-Content -Path $existing -Value 'previous good installer'
    $partial = "$existing.partial"
    Set-Content -Path $partial -Value 'locked'
    $lock = [IO.File]::Open($partial, 'Open', 'ReadWrite', 'None')
    try { $r = Run (@('-Destination', $dest, '-SkipBuild', '-BuiltAfter', $fresh) + $common) }
    finally { $lock.Dispose() }
    Check 'failed copy exits 8' ($r.Code -eq 8) $r.Out
    Check 'failed copy never prints success' ($r.Out -notmatch 'Sync complete')
    Check 'failed copy leaves the previous installer' ((Get-Content $existing) -eq 'previous good installer')
    Remove-Item $partial -Force -ErrorAction SilentlyContinue

    # Successful isolated copy, verified by hash.
    $r = Run (@('-Destination', $dest, '-SkipBuild', '-BuiltAfter', $fresh) + $common)
    Check 'successful copy exits 0' ($r.Code -eq 0) $r.Out
    Check 'successful copy reports success' ($r.Out -match 'Sync complete and verified')
    $srcHash = (Get-FileHash $installer -Algorithm SHA256).Hash
    $dstHash = (Get-FileHash $existing -Algorithm SHA256).Hash
    Check 'copied installer matches source hash' ($srcHash -eq $dstHash)
    Check 'no temporary file left behind' (-not (Test-Path $partial))

    # The .bat wrapper passes the failure code through (FCC_SYNC_DIR points at a missing temp folder).
    $env:FCC_SYNC_DIR = Join-Path $work 'missing-sync'
    try {
        & cmd.exe /c "`"$(Join-Path $root 'sync-fcc.bat')`" -SkipBuild -BuiltAfter $fresh -PublishDir `"$publish`" -InstallerDir `"$installers`"" | Out-Null
        $batCode = $LASTEXITCODE
    } finally { Remove-Item Env:FCC_SYNC_DIR }
    Check 'sync-fcc.bat returns the failure code' ($batCode -eq 2) "got $batCode"
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures -gt 0) { Write-Host "$failures check(s) failed" -ForegroundColor Red; exit 1 }
Write-Host 'All release script checks passed' -ForegroundColor Green
exit 0
