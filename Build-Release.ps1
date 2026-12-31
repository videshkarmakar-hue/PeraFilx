# PeraFilx build + version sync script.
# Every build gets a new version tag, a matching installer, and (unless -NoPush) a GitHub Release.
#
# Usage:
#   .\Build-Release.ps1            # bump patch version, build, commit, tag, push, publish Release
#   .\Build-Release.ps1 -NoPush    # bump patch version and build the installer locally only
#   .\Build-Release.ps1 -Version 2.1.0 -NoPush   # set an exact version
param(
    [switch]$NoPush,
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$repo = 'videshkarmakar-hue/PeraFilx'
$appDir = 'D:\--\PeraFilx'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$iscc = 'C:\Users\vides\AppData\Local\Temp\opencode\InnoSetup6\ISCC.exe'

# 1) Bump version: patch +1 unless an exact version is given.
$verFile = Join-Path $root 'version.txt'
$current = (Get-Content $verFile -Raw).Trim()
if ($Version) {
    $new = $Version.TrimStart('v')
} else {
    $parts = $current.Split('.')
    while ($parts.Count -lt 3) { $parts += '0' }
    $parts[2] = ([int]$parts[2] + 1).ToString()
    $new = $parts -join '.'
}
Write-Host "Version: $current -> $new"
Set-Content -Path $verFile -Value $new -Encoding ascii -NoNewline

# 2) Keep installer script and update screen in sync with the version.
$issPath = Join-Path $root 'PeraFilxSetup.iss'
$iss = Get-Content $issPath -Raw
$iss = [regex]::Replace($iss, '#define AppVersion "[^"]+"', ('#define AppVersion "' + $new + '"'))
Set-Content -Path $issPath -Value $iss -Encoding utf8

$htmlPath = Join-Path $root 'perafilx_update_section.html'
if (Test-Path $htmlPath) {
    $html = Get-Content $htmlPath -Raw
    $html = [regex]::Replace($html, "const CURRENT_VERSION = '[^']+'", ("const CURRENT_VERSION = '" + $new + "'"))
    Set-Content -Path $htmlPath -Value $html -Encoding utf8 -NoNewline
}

$readmePath = Join-Path $root 'README.md'
if (Test-Path $readmePath) {
    $readme = Get-Content $readmePath -Raw
    $readme = $readme.Replace('Version-' + $current + '-', 'Version-' + $new + '-')
    Set-Content -Path $readmePath -Value $readme -Encoding utf8 -NoNewline
}

# 3) Build the update agent (standalone exe, .NET Framework csc).
$updaterSrc = Join-Path $root 'updater\PeraFilxUpdater.cs'
$updaterOut = Join-Path $root 'updater\PeraFilxUpdater.exe'
& $csc /nologo /target:exe /optimize+ `
    /out:"$updaterOut" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
    "$updaterSrc"
if ($LASTEXITCODE -ne 0) { throw "Updater compile failed ($LASTEXITCODE)" }

# 4) Put the up-to-date app files into the installer source folder.
if (-not (Test-Path $appDir)) { throw "App folder not found: $appDir" }
Copy-Item $updaterOut (Join-Path $appDir 'PeraFilxUpdater.exe') -Force

# 5) Build the installer (name comes from AppVersion in the .iss).
& $iscc $issPath
if ($LASTEXITCODE -ne 0) { throw "Installer build failed ($LASTEXITCODE)" }
$setupName = "PeraFilxSetup-$new.exe"
$setupPath = Join-Path $root $setupName
if (-not (Test-Path $setupPath)) { throw "Installer not found: $setupPath" }
Write-Host "Built: $setupPath"

# 6) Git tag + GitHub Release (skip with -NoPush).
if (-not $NoPush) {
    git add version.txt PeraFilxSetup.iss perafilx_update_section.html README.md updater/PeraFilxUpdater.cs Build-Release.ps1
    git commit -m "Release v$new"
    git tag "v$new"
    git push origin main
    git push origin "v$new"
    $notes = "PeraFlix $new for Windows.`n`nDownload $setupName, or update inside PeraFilx: open the Update screen and tap Update Now."
    gh release create "v$new" $setupPath --repo $repo --title "PeraFlix $new" --notes $notes
    if ($LASTEXITCODE -ne 0) { throw "GitHub Release failed ($LASTEXITCODE)" }
    Write-Host "Release v$new published."
}
