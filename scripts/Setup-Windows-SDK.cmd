@echo off
setlocal
set "WTREPLAY_RELEASE_DIR=%~dp0"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -Command ^
  "$ErrorActionPreference = 'Stop'; $folder = $env:WTREPLAY_RELEASE_DIR;" ^
  "if (-not [IO.File]::Exists((Join-Path $folder 'WTReplay.Desktop.exe'))) { throw 'Run this file from the fully extracted Windows release.' }" ^
  "function Get-StreamSha256([IO.Stream] $stream) {" ^
  "  $sha = [Security.Cryptography.SHA256]::Create();" ^
  "  try { [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') } finally { $sha.Dispose() }" ^
  "}" ^
  "function Get-FileSha256([string] $path) {" ^
  "  $file = [IO.File]::OpenRead($path);" ^
  "  try { Get-StreamSha256 $file } finally { $file.Dispose() }" ^
  "}" ^
  "$expected = @{" ^
  "  'Microsoft.Windows.SDK.NET.dll' = '0EC371D93798852E36461C8ADDDBEADCE0F963A04752F0B64E54FE19C1C834A7';" ^
  "  'WinRT.Runtime.dll' = 'BCF3A14E8712A90837FC5C0D8C8A24696AF2BD7F74E9767597EC81EDEDFB23DB';" ^
  "}; $missing = @();" ^
  "foreach ($name in $expected.Keys) {" ^
  "  $target = Join-Path $folder $name;" ^
  "  if (-not (Test-Path -LiteralPath $target)) { $missing += $name; continue }" ^
  "  if ((Get-FileSha256 $target) -ne $expected[$name]) { throw ('Unexpected existing file: ' + $name + '. Extract a fresh release folder and retry.') }" ^
  "}" ^
  "if ($missing.Count -eq 0) { Write-Host 'Windows runtime files are ready. Open WTReplay.Desktop.exe.'; exit 0 }" ^
  "Write-Host 'The package will download two Windows SDK files from Microsoft NuGet.';" ^
  "Write-Host 'Microsoft Windows SDK license: https://aka.ms/WinSDKLicenseURL';" ^
  "if ((Read-Host 'Type Y to accept the license and download, or press Enter to exit') -ine 'Y') { exit 0 }" ^
  "$url = 'https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.net.ref/10.0.19041.57/microsoft.windows.sdk.net.ref.10.0.19041.57.nupkg';" ^
  "Write-Host 'Downloading and verifying Microsoft Windows SDK files...';" ^
  "$response = Invoke-WebRequest -UseBasicParsing -Uri $url -TimeoutSec 120;" ^
  "$bytes = [IO.MemoryStream]::new($response.Content, $false);" ^
  "try {" ^
  "  $hash = Get-StreamSha256 $bytes;" ^
  "  if ($hash -ne '90B18F2CF7D7A23F5B0BFE2B86D8DDA45881481F677CE36ECCAF6E9AB50B6B4B') { throw 'Microsoft NuGet package checksum did not match.' }" ^
  "  $bytes.Position = 0; Add-Type -AssemblyName System.IO.Compression; Add-Type -AssemblyName System.IO.Compression.FileSystem;" ^
  "  $zip = [IO.Compression.ZipArchive]::new($bytes, [IO.Compression.ZipArchiveMode]::Read, $true);" ^
  "  try {" ^
  "    foreach ($name in $missing) {" ^
  "      $target = Join-Path $folder $name; $entry = $zip.GetEntry('lib/net8.0/' + $name);" ^
  "      if ($null -eq $entry) { throw ('Missing file in Microsoft NuGet package: ' + $name) }" ^
  "      $temporary = Join-Path $folder ([Guid]::NewGuid().ToString() + '.tmp');" ^
  "      try {" ^
  "        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $temporary);" ^
  "        if ((Get-FileSha256 $temporary) -ne $expected[$name]) { throw ('Microsoft file checksum did not match: ' + $name) }" ^
  "        [IO.File]::Move($temporary, $target);" ^
  "      } finally { [IO.File]::Delete($temporary) }" ^
  "    }" ^
  "  } finally { $zip.Dispose() }" ^
  "} finally { $bytes.Dispose() }" ^
  "Write-Host 'Windows runtime files are ready. Open WTReplay.Desktop.exe.'"
set "WTREPLAY_SETUP_EXIT=%ERRORLEVEL%"
if not "%WTREPLAY_SETUP_EXIT%"=="0" echo Setup failed. Check your connection and folder permissions, then retry.
pause
exit /b %WTREPLAY_SETUP_EXIT%
