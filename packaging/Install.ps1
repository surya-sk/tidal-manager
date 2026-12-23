# Builds Tidal Manager (Release) and registers it as a Windows app for the current user: Start menu entry,
# icon and media-controls identity, like JellyfinMetro. Needs Developer Mode (loose-file registration).
param([string]$Version = "1.0.0.0")
$ErrorActionPreference = "Stop"
$repo = Split-Path $PSScriptRoot
$project = Join-Path $repo "src\TidalManager.App"
dotnet build $project -c Release -p:Platform=x64 -nologo -v q
if ($LASTEXITCODE) { throw "Build failed." }
$build = Join-Path $project "bin\x64\Release\net10.0-windows10.0.26100.0\win-x64"
foreach ($required in "TidalManager.App.exe", "TidalManager.App.pri", "MainWindow.xbf") {
    if (-not (Test-Path (Join-Path $build $required))) { throw "Build output is missing $required." }
}
$dest = Join-Path $env:LOCALAPPDATA "Programs\TidalManager\$Version"
Get-Process TidalManager.App -ErrorAction SilentlyContinue | Stop-Process
Get-Process TidalManager.App -ErrorAction SilentlyContinue | Wait-Process -Timeout 15
if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $build "*") $dest -Recurse -Force
# Tiles from the app icon.
Add-Type -AssemblyName System.Drawing
$icon = [System.Drawing.Image]::FromFile((Join-Path $project "Assets\AppIcon.png"))
New-Item -ItemType Directory -Force (Join-Path $dest "Assets") | Out-Null
foreach ($size in 44, 50, 150) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.InterpolationMode = "HighQualityBicubic"
    $graphics.DrawImage($icon, 0, 0, $size, $size)
    $bitmap.Save((Join-Path $dest "Assets\Logo$size.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose(); $bitmap.Dispose()
}
$icon.Dispose()
$manifest = (Get-Content (Join-Path $PSScriptRoot "AppxManifest.xml") -Raw) -replace '(<Identity [^>]*?)Version="[0-9.]+"', "`$1Version=""$Version"""
[IO.File]::WriteAllText((Join-Path $dest "AppxManifest.xml"), $manifest)
Add-AppxPackage -Register (Join-Path $dest "AppxManifest.xml") -ForceApplicationShutdown
$app = Get-AppxPackage -Name "SuryaSK.TidalManager"
if (-not $app -or $app.Status -ne "Ok") { throw "Windows didn't register the app." }
Write-Host "Installed Tidal Manager $($app.Version)"
Start-Process explorer.exe "shell:AppsFolder\$($app.PackageFamilyName)!App"
