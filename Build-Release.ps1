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
$iscc = 'D:\InnoSetup6\ISCC.exe'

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

# 3a) Build the HdHub connect helper (lets the user verify on the HdHub
# website once; saves the personal addon config used by HdHubClient).
$hdhubSrc = Join-Path $root 'updater\PeraFilxHdHubSetup.cs'
$hdhubOut = Join-Path $root 'updater\PeraFilxHdHubSetup.exe'
& $csc /nologo /target:exe /optimize+ `
    /out:"$hdhubOut" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
    "$hdhubSrc"
if ($LASTEXITCODE -ne 0) { throw "HdHub helper compile failed ($LASTEXITCODE)" }

# 3b) Build the HdHub dnlib patcher (injects config read + Connect HdHub
# sidebar row into the shipped DLLs).
$hdpatchSrc = Join-Path $root 'updater\HdHubPatch.cs'
$hdpatchOut = 'D:\--\tools\HdHubPatch.exe'
if (Test-Path 'D:\--\tools\dnlib.dll') {
    & $csc /nologo /out:"$hdpatchOut" /r:'D:\--\tools\dnlib.dll' "$hdpatchSrc"
    if ($LASTEXITCODE -ne 0) { throw "HdHubPatch compile failed ($LASTEXITCODE)" }
} else {
    Write-Warning "dnlib.dll not found - keeping existing HdHubPatch.exe if present."
}

# 3c) Bake the PeraFlix logo into the updater + HdHub helper exes.
$rcedit = 'D:\--\tools\rcedit-x64.exe'
$appIco = Join-Path $root 'assets\branding\peraflix.ico'
if ((Test-Path $rcedit) -and (Test-Path $appIco)) {
    & $rcedit $updaterOut --set-icon $appIco --set-version-string "ProductName" "PeraFlix" --set-version-string "FileDescription" "PeraFlix Update" --set-version-string "CompanyName" "PeraFlix"
    if ($LASTEXITCODE -ne 0) { throw "Updater icon failed ($LASTEXITCODE)" }
    & $rcedit $hdhubOut --set-icon $appIco --set-version-string "ProductName" "PeraFlix" --set-version-string "FileDescription" "PeraFlix HdHub Setup" --set-version-string "CompanyName" "PeraFlix"
    if ($LASTEXITCODE -ne 0) { throw "HdHub helper icon failed ($LASTEXITCODE)" }
    Write-Host "Updater + HdHub helper icons applied"
} else {
    Write-Warning "rcedit/icon not found - updater/helper exe will have the generic icon."
}

# 4) Put the up-to-date app files into the installer source folder.
if (-not (Test-Path $appDir)) { throw "App folder not found: $appDir" }
Copy-Item $updaterOut (Join-Path $appDir 'PeraFilxUpdater.exe') -Force
Copy-Item $hdhubOut (Join-Path $appDir 'PeraFilxHdHubSetup.exe') -Force
Copy-Item $verFile (Join-Path $appDir 'version.txt') -Force

# 4b) Sync theme + in-app Update section + startup gate into the shipped app DLLs at the new version.
$patcher = 'D:\--\tools\ThemeUpdatePatch.exe'
if (Test-Path $patcher) {
    $stage = Join-Path $env:TEMP ('perafilx_patch_' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $stage | Out-Null
    Copy-Item (Join-Path $appDir 'shuffler.dll') $stage
    Copy-Item (Join-Path $appDir 'Shuffler.Core.dll') $stage
    & $patcher $stage '.sync' $new
    if ($LASTEXITCODE -ne 0) { throw "ThemeUpdatePatch failed ($LASTEXITCODE)" }
    Copy-Item (Join-Path $stage 'shuffler.dll.sync') (Join-Path $appDir 'shuffler.dll') -Force
    Copy-Item (Join-Path $stage 'Shuffler.Core.dll.sync') (Join-Path $appDir 'Shuffler.Core.dll') -Force
    # Remove Feed/Lounge/Watch parties/Friends/PeraFlix sidebar sections + routes (idempotent).
    $nosecPatcher = 'D:\--\tools\RemoveSectionsPatch.exe'
    if (Test-Path $nosecPatcher) {
        Copy-Item (Join-Path $appDir 'shuffler.dll') $stage -Force
        & $nosecPatcher $stage '.nosecsync'
        if ($LASTEXITCODE -ne 0) { throw "RemoveSectionsPatch failed ($LASTEXITCODE)" }
        Copy-Item (Join-Path $stage 'shuffler.dll.nosecsync') (Join-Path $appDir 'shuffler.dll') -Force
        Write-Host "Removed-sections patch synced"
    }
    # Splash redesign (horizontal lockup + bottom progress bar + BBH Bartle wordmark).
    $splashPatcher = 'D:\--\tools\SplashPatch.exe'
    if (Test-Path $splashPatcher) {
        Copy-Item (Join-Path $appDir 'shuffler.dll') $stage -Force
        & $splashPatcher $stage '.splashsync'
        if ($LASTEXITCODE -ne 0) { throw "SplashPatch failed ($LASTEXITCODE)" }
        Copy-Item (Join-Path $stage 'shuffler.dll.splashsync') (Join-Path $appDir 'shuffler.dll') -Force
        Write-Host "Splash patch synced"
    }
    # Movie Detail styling (red chips/star/read-more, Boldonse title, no Watch Together button).
    $detailPatcher = 'D:\--\tools\DetailPatch.exe'
    if (Test-Path $detailPatcher) {
        Copy-Item (Join-Path $appDir 'shuffler.dll') $stage -Force
        & $detailPatcher $stage '.detailsync'
        if ($LASTEXITCODE -ne 0) { throw "DetailPatch failed ($LASTEXITCODE)" }
        Copy-Item (Join-Path $stage 'shuffler.dll.detailsync') (Join-Path $appDir 'shuffler.dll') -Force
        Write-Host "Detail patch synced"
    }
    # Developer Credit / About PeraFlix sidebar items REMOVED (idempotent inverse of
    # CreditsPatch/AboutPatch: strips the injected blocks + LaunchCredits/LaunchAbout).
    $rmCreditsPatcher = 'D:\--\tools\RemoveCreditsAboutPatch.exe'
    if (Test-Path $rmCreditsPatcher) {
        Copy-Item (Join-Path $appDir 'shuffler.dll') $stage -Force
        & $rmCreditsPatcher $stage '.rmcredits'
        if ($LASTEXITCODE -ne 0) { throw "RemoveCreditsAboutPatch failed ($LASTEXITCODE)" }
        Copy-Item (Join-Path $stage 'shuffler.dll.rmcredits') (Join-Path $appDir 'shuffler.dll') -Force
        Write-Host "Developer Credit / About sections removed"
    }
    # Persistent "Update Available" sidebar indicator: shows only while
    # %LOCALAPPDATA%\PeraFlix\update-state\available.txt exists (written by the
    # updater in --gate/--launch/--check/direct modes when a newer release is
    # known). Clicking it launches PeraFilxUpdater.exe --launch which auto-
    # downloads, installs, rollback-verifies and relaunches PeraFlix.
    $toastPatcher = 'D:\--\tools\UpdateToastPatch.exe'
    if (Test-Path $toastPatcher) {
        Copy-Item (Join-Path $appDir 'shuffler.dll') $stage -Force
        & $toastPatcher $stage '.updatetosync'
        if ($LASTEXITCODE -ne 0) { throw "UpdateToastPatch failed ($LASTEXITCODE)" }
        Copy-Item (Join-Path $stage 'shuffler.dll.updatetosync') (Join-Path $appDir 'shuffler.dll') -Force
        Write-Host "Update Available sidebar indicator synced"
    }
    # Skeleton loading pulse animation (detail/rail/search/downloads skeletons + loader marks).
    $skelPatcher = 'D:\--\tools\SkeletonPatch.exe'
    if (Test-Path $skelPatcher) {
        Copy-Item (Join-Path $appDir 'shuffler.dll') $stage -Force
        & $skelPatcher $stage '.skelsync'
        if ($LASTEXITCODE -ne 0) { throw "SkeletonPatch failed ($LASTEXITCODE)" }
        Copy-Item (Join-Path $stage 'shuffler.dll.skelsync') (Join-Path $appDir 'shuffler.dll') -Force
        Write-Host "Skeleton pulse patch synced"
    }
    # HdHub streaming fix: HdHubClient reads the personal addon config saved by
    # PeraFilxHdHubSetup.exe (%LOCALAPPDATA%\PeraFlix\hdhub-config.txt), and a
    # "Connect HdHub" sidebar row launches the setup helper.
    $hdPatcher = 'D:\--\tools\HdHubPatch.exe'
    if (Test-Path $hdPatcher) {
        Copy-Item (Join-Path $appDir 'shuffler.dll') $stage -Force
        Copy-Item (Join-Path $appDir 'Shuffler.Core.dll') $stage -Force
        & $hdPatcher $stage
        if ($LASTEXITCODE -ne 0) { throw "HdHubPatch failed ($LASTEXITCODE)" }
        Copy-Item (Join-Path $stage 'Shuffler.Core.dll.hdhubsync') (Join-Path $appDir 'Shuffler.Core.dll') -Force
        Copy-Item (Join-Path $stage 'shuffler.dll.hdhubsync') (Join-Path $appDir 'shuffler.dll') -Force
        Write-Host "HdHub streaming patch synced"
    } else {
        Write-Warning "HdHubPatch.exe not found - HdHub streaming fix was NOT applied."
    }
    Remove-Item $stage -Recurse -Force
    Write-Host "Theme/Update patch synced at v$new"
} else {
    Write-Warning "ThemeUpdatePatch.exe not found ($patcher) - app DLLs not re-patched. Version strings in .iss/version.txt were still bumped."
}

# 5) Build the installer (name comes from AppVersion in the .iss).
& $iscc $issPath
if ($LASTEXITCODE -ne 0) { throw "Installer build failed ($LASTEXITCODE)" }
$setupName = "PeraFilxSetup-$new.exe"
$setupPath = Join-Path $root $setupName
if (-not (Test-Path $setupPath)) { throw "Installer not found: $setupPath" }
Write-Host "Built: $setupPath"

# 6) Git tag + GitHub Release (skip with -NoPush).
if (-not $NoPush -and -not (Get-Command git -ErrorAction SilentlyContinue)) {
    Write-Warning "git not found on PATH - skipping tag/push/release. Installer v$new was built locally; publish it manually."
}
if (-not $NoPush -and (Get-Command git -ErrorAction SilentlyContinue)) {
    git add -A
    git commit -m "Release v$new"
    git tag "v$new"
    git push origin main
    git push origin "v$new"
    $notes = "PeraFlix $new for Windows.`n`n- Fixed movie and series streaming sources. HdHub now requires a quick one-time verification (captcha or Discord login) on its website; the old built-in link only returned empty placeholders, so the Watch tab showed 'No sources found for this title'.`n- New 'Connect HdHub' button in the sidebar opens the HdHub verification page, detects the copied Manifest URL automatically (or lets you paste it), verifies it against HdHub and saves it locally. Streams load right away without restarting PeraFlix.`n- If the captcha link expires after 7 days, click Connect HdHub again (Discord login never expires).`n- Empty-source message now points to Connect HdHub when verification is needed.`n- Keeps: branded splash/theme, auto-update from GitHub releases with rollback and the Update Available sidebar indicator.`n`nUp to date v: works the same as the last build, with the new motion layer and timing fixes for the HTML section screens. Built from tag v.`n`nDownload $setupName, or update inside PeraFlix: click Update Available in the sidebar or tap Update Now on the Update screen."
    gh release create "v$new" $setupPath --repo $repo --title "PeraFlix $new" --notes $notes
    if ($LASTEXITCODE -ne 0) { throw "GitHub Release failed ($LASTEXITCODE)" }
    Write-Host "Release v$new published."
}
