<#
  Builds pxd Image Viewer for the Microsoft Store: pxdImageViewer-<version>.msix in packaging\out.

    .\packaging\build-msix.ps1 -IdentityName pxdtek.pxdImageViewer -Publisher "CN=…" -PublisherDisplayName pxdtek
    .\packaging\build-msix.ps1 ... -Register     # local test (Developer Mode): registers packaging\out\layout in place

  The app is native AOT (one exe plus Skia/HarfBuzz/ANGLE DLLs, no .NET needed), so the layout is the AOT publish
  output. The native linker can't work from a network drive, so like build.ps1 it builds from a copy on C:\dev.
  Logos come from the app itself (--store-assets). The Store signs the upload; nothing is signed here.
#>
param(
    [string]$IdentityName = "pxd.pxdImageViewer.Placeholder",
    [string]$Publisher = "CN=00000000-0000-0000-0000-000000000000",
    [string]$PublisherDisplayName = "pxd",
    [string]$MakeAppx = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\makeappx.exe",
    [string]$Work = "C:\dev\pxdImageViewer-msix-build",
    [switch]$Register
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $PSScriptRoot "out"
$layout = Join-Path $out "layout"
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $layout | Out-Null

# The AOT toolchain finds the C++ linker with vswhere, which isn't on PATH by default.
$installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if ((Test-Path "$installer\vswhere.exe") -and ($env:PATH -notlike "*$installer*")) { $env:PATH = "$installer;$env:PATH" }

# 1. The app (native AOT), built from a local copy
robocopy $root $Work /MIR /XD bin obj dist out .git .vs /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "Copying the source failed ($LASTEXITCODE)." }
dotnet publish "$Work\App\pxdImageViewer.csproj" -c Release -r win-x64 -p:StoreBuild=true -o "$Work\publish" --nologo
if ($LASTEXITCODE) { throw "publish failed" }
Get-ChildItem "$Work\publish" -File | Where-Object Extension -ne ".pdb" | Copy-Item -Destination $layout

# 2. Logos, drawn by the app itself
New-Item -ItemType Directory -Force (Join-Path $layout "Assets") | Out-Null
& (Join-Path $layout "pxdImageViewer.exe") --store-assets (Join-Path $layout "Assets") | Out-Null
$wait = 0
while (-not (Test-Path (Join-Path $layout "Assets\StoreLogo.scale-200.png")) -and $wait -lt 60) { Start-Sleep 1; $wait++ }
if (-not (Test-Path (Join-Path $layout "Assets\StoreLogo.scale-200.png"))) { throw "--store-assets made no logos" }

# 3. The manifest
[xml]$proj = Get-Content (Join-Path $root "App\pxdImageViewer.csproj")
$v = [version](($proj.Project.PropertyGroup | Where-Object Version | Select-Object -First 1).Version)
$version = "{0}.{1}.{2}.0" -f $v.Major, $v.Minor, [math]::Max(0, $v.Build)
(Get-Content (Join-Path $PSScriptRoot "AppxManifest.xml") -Raw).
    Replace("{{IDENTITY_NAME}}", $IdentityName).Replace("{{PUBLISHER}}", $Publisher).
    Replace("{{PUBLISHER_DISPLAY_NAME}}", $PublisherDisplayName).Replace("{{VERSION}}", $version) |
    Set-Content (Join-Path $layout "AppxManifest.xml") -Encoding utf8

# 4. Logos: plain names as a fallback, plus resources.pri so Windows picks the scale and target-size files
$assetDir = Join-Path $layout "Assets"
Get-ChildItem $assetDir -Filter "*.scale-200.png" | ForEach-Object {
    Copy-Item $_.FullName (Join-Path $assetDir ($_.Name -replace "\.scale-200", "")) -Force
}
$makePri = Join-Path (Split-Path $MakeAppx) "makepri.exe"
if (Test-Path $makePri) {
    $priConfig = Join-Path $out "priconfig.xml"
    & $makePri createconfig /cf $priConfig /dq en-US /pv 10.0.0 /o | Out-Null
    & $makePri new /pr $layout /cf $priConfig /mn (Join-Path $layout "AppxManifest.xml") /of (Join-Path $layout "resources.pri") /o | Out-Null
    if ($LASTEXITCODE) { throw "makepri failed" }
}

if ($Register) {
    Add-AppxPackage -Register (Join-Path $layout "AppxManifest.xml")
    Write-Host "Registered. Start it from the Start menu (pxd Image Viewer)."
    return
}

# 5. Pack
& $MakeAppx pack /o /d $layout /p (Join-Path $out "pxdImageViewer-$version.msix")
if ($LASTEXITCODE) { throw "makeappx failed" }
Write-Host "Done: $(Join-Path $out "pxdImageViewer-$version.msix")  (upload this in Partner Center; the Store signs it)"
