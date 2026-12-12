# Builds LiteClip and puts it, plus ffmpeg.exe, into .\dist\LiteClip
# Usage (PowerShell, needs the .NET SDK):  .\scripts\package.ps1
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist\LiteClip"
dotnet build "$root\src\LiteClip\LiteClip.csproj" -c Release
New-Item -ItemType Directory -Force $dist | Out-Null
Copy-Item "$root\src\LiteClip\bin\Release\net48\*" $dist -Recurse -Exclude *.pdb -Force
if (-not (Test-Path "$dist\ffmpeg.exe")) {
    $zip = Join-Path $env:TEMP "ffmpeg-win64-gpl.zip"
    Write-Host "Downloading ffmpeg..."
    Invoke-WebRequest "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip" -OutFile $zip
    $tmp = Join-Path $env:TEMP "ffmpeg-extract"
    Expand-Archive $zip $tmp -Force
    Copy-Item (Get-ChildItem $tmp -Recurse -Filter ffmpeg.exe | Select-Object -First 1).FullName $dist
}
Copy-Item "$root\package\READ ME FIRST.txt" $dist -Force
Remove-Item "$dist\Microsoft.Web.WebView2.Wpf.dll", "$dist\runtimes" -Recurse -Force -ErrorAction SilentlyContinue
$version = (Get-Item "$dist\LiteClip.exe").VersionInfo.ProductVersion.Split('+')[0]
$zip = Join-Path $root "dist\LiteClip-$version.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path $dist -DestinationPath $zip
Write-Host "Done: $dist and $zip"
