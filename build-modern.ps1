[CmdletBinding()]
param(
    [switch] $NoRestore,
    [switch] $CreateArchive,
    [switch] $PublicArchive,
    [string] $DistributionRoot = (Join-Path $PSScriptRoot 'dist')
)

$ErrorActionPreference = 'Stop'
if ($PublicArchive -and -not $CreateArchive) {
    throw '-PublicArchive requires -CreateArchive.'
}
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or -not [Environment]::Is64BitOperatingSystem) {
    throw 'WTReplay Desktop requires 64-bit Windows.'
}

$dotnet = & (Join-Path $PSScriptRoot 'scripts/resolve-dotnet.ps1')
$sdkRoot = [IO.Path]::GetDirectoryName($dotnet)
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) {
    throw "The project-local .NET SDK is missing from $sdkRoot."
}

$cacheRoot = Join-Path $PSScriptRoot 'obj\modern'
$environment = @{
    DOTNET_CLI_HOME = (Join-Path $cacheRoot 'dotnet-cli')
    DOTNET_ROOT = $sdkRoot
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    NUGET_PACKAGES = (Join-Path $cacheRoot 'packages')
    NUGET_HTTP_CACHE_PATH = (Join-Path $cacheRoot 'nuget-http')
    NUGET_PLUGINS_CACHE_PATH = (Join-Path $cacheRoot 'nuget-plugins')
    NUGET_SCRATCH = (Join-Path $cacheRoot 'nuget-scratch')
    TEMP = (Join-Path $cacheRoot 'temp')
    TMP = (Join-Path $cacheRoot 'temp')
}
$previousEnvironment = @{}
foreach ($key in $environment.Keys) {
    $previousEnvironment[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
}

$publishStaging = Join-Path $cacheRoot ([Guid]::NewGuid().ToString('N'))
$stagedApp = Join-Path $publishStaging 'Modern'
$stagedZip = Join-Path $publishStaging 'War-Thunder-Legacy-Replay-win-x64.zip'

try {
    [IO.Directory]::CreateDirectory($environment.TEMP) | Out-Null
    foreach ($key in $environment.Keys) {
        [Environment]::SetEnvironmentVariable($key, $environment[$key], 'Process')
    }

    $entryProject = Join-Path $PSScriptRoot 'app\WTReplay.Desktop\WTReplay.Desktop.csproj'
    $projectRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($PSScriptRoot))
    $distRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($DistributionRoot))
    if (-not $distRoot.StartsWith($projectRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The distribution root must be inside the project directory.'
    }
    $publishDirectory = Join-Path $distRoot 'Modern'
    $publishedZip = Join-Path $distRoot 'War-Thunder-Legacy-Replay-win-x64.zip'
    if (-not $NoRestore) {
        & $dotnet restore $entryProject --runtime win-x64 --source 'https://api.nuget.org/v3/index.json'
        if ($LASTEXITCODE -ne 0) {
            throw "Package restore failed with exit code $LASTEXITCODE."
        }
    }

    # Public packaging uses its own output so local builds cannot leave their symbols in the release.
    $configuration = if ($PublicArchive) { 'PublicRelease' } else { 'Release' }
    $publishArguments = @('publish', $entryProject, '--configuration', $configuration, '--runtime', 'win-x64',
        '--self-contained', 'true', '--no-restore', '--disable-build-servers', '--output', $stagedApp)
    if ($PublicArchive) {
        $publishArguments += @('-p:Optimize=true', '-p:DebugType=None', '-p:DebugSymbols=false', "-p:PathMap=$projectRoot=/_/")
    }
    & $dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Desktop publish failed with exit code $LASTEXITCODE."
    }

    foreach ($requiredFile in @('WTReplay.Desktop.exe', 'WTReplay.Desktop.pri', 'coreclr.dll', 'Microsoft.UI.Xaml.dll', 'e_sqlite3.dll', 'versions.json', 'LICENSE')) {
        if (-not (Test-Path -LiteralPath (Join-Path $stagedApp $requiredFile) -PathType Leaf)) {
            throw "Publish output is missing $requiredFile."
        }
    }

    if ($CreateArchive) {
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        if ($PublicArchive) {
            foreach ($item in @('START-HERE.md', 'THIRD-PARTY-NOTICES.md', 'licenses')) {
                Copy-Item -LiteralPath (Join-Path $PSScriptRoot $item) -Destination $stagedApp -Recurse
            }
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'scripts/Setup-Windows-SDK.cmd') -Destination $stagedApp
            $skip = @('Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll')
            $zip = [IO.Compression.ZipFile]::Open($stagedZip, [IO.Compression.ZipArchiveMode]::Create)
            try {
                foreach ($file in (Get-ChildItem -LiteralPath $stagedApp -Recurse -File)) {
                    $relative = [IO.Path]::GetRelativePath($stagedApp, $file.FullName).Replace('\', '/')
                    if ($relative -in $skip -or $file.Extension -ieq '.pdb') { continue }
                    $entry = "War-Thunder-Legacy-Replay/$relative"
                    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                        $zip, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
                }
            } finally {
                $zip.Dispose()
            }
        } else {
            [IO.Compression.ZipFile]::CreateFromDirectory($stagedApp, $stagedZip, [IO.Compression.CompressionLevel]::Optimal, $true)
        }
    }

    foreach ($process in (Get-CimInstance -ClassName Win32_Process -Filter "Name = 'WTReplay.Desktop.exe'")) {
        if ($null -eq $process.ExecutablePath -or [IO.Path]::GetFullPath($process.ExecutablePath).StartsWith(
                $publishDirectory + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'A WTReplay Desktop process is running from the target folder. Close it, then retry the update.'
        }
    }

    $previousPublish = Join-Path $distRoot ('.Modern-previous-' + [Guid]::NewGuid().ToString('N'))
    $previousZip = Join-Path $distRoot ('.Modern-zip-previous-' + [Guid]::NewGuid().ToString('N'))
    $hadPreviousPublish = $false
    $hadPreviousZip = $false
    $newZipPublished = $false
    $newAppPublished = $false
    $preserveStagingOnFailure = $false

    try {
        [IO.Directory]::CreateDirectory($distRoot) | Out-Null
        if ([IO.Directory]::Exists($publishDirectory)) {
            $currentAttributes = [IO.File]::GetAttributes($publishDirectory)
            if ($currentAttributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'The target application folder is a reparse point. The update stopped before changing it.'
            }
            $dataDirectory = [IO.Path]::GetFullPath((Join-Path $publishDirectory 'data'))
            $dataPrefix = $dataDirectory + [IO.Path]::DirectorySeparatorChar
            $unownedLinks = @(Get-ChildItem -LiteralPath $publishDirectory -Force -Recurse | Where-Object {
                if (-not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
                $entry = [IO.Path]::GetFullPath($_.FullName)
                -not ($entry.Equals($dataDirectory, [StringComparison]::OrdinalIgnoreCase) -or
                    $entry.StartsWith($dataPrefix, [StringComparison]::OrdinalIgnoreCase))
            })
            if ($unownedLinks.Count -gt 0) {
                throw 'The target application folder contains reparse points outside data. The update stopped before changing it.'
            }
            [IO.Directory]::Move($publishDirectory, $previousPublish)
            $hadPreviousPublish = $true

            $previousData = Join-Path $previousPublish 'data'
            $candidateData = Join-Path $stagedApp 'data'
            if ([IO.Directory]::Exists($previousData)) {
                if ([IO.Directory]::Exists($candidateData) -or [IO.File]::Exists($candidateData)) {
                    throw 'The publish output unexpectedly contains a data path.'
                }
                [IO.Directory]::Move($previousData, $candidateData)
            } elseif ([IO.File]::Exists($previousData)) {
                if ([IO.Directory]::Exists($candidateData) -or [IO.File]::Exists($candidateData)) {
                    throw 'The publish output unexpectedly contains a data path.'
                }
                [IO.File]::Move($previousData, $candidateData)
            }
        }

        if ($CreateArchive) {
            if ([IO.File]::Exists($publishedZip)) {
                [IO.File]::Replace($stagedZip, $publishedZip, $previousZip)
                $hadPreviousZip = $true
            } else {
                [IO.File]::Move($stagedZip, $publishedZip)
            }
            $newZipPublished = $true
        }

        [IO.Directory]::Move($stagedApp, $publishDirectory)
        $newAppPublished = $true
    } catch {
        try {
            if ($newAppPublished) {
                [IO.Directory]::Move($publishDirectory, $stagedApp)
                $newAppPublished = $false
            }
            if ($hadPreviousPublish -and [IO.Directory]::Exists($previousPublish)) {
                $previousData = Join-Path $previousPublish 'data'
                $candidateData = Join-Path $stagedApp 'data'
                if ([IO.Directory]::Exists($candidateData)) {
                    [IO.Directory]::Move($candidateData, $previousData)
                } elseif ([IO.File]::Exists($candidateData)) {
                    [IO.File]::Move($candidateData, $previousData)
                }
                [IO.Directory]::Move($previousPublish, $publishDirectory)
                $hadPreviousPublish = $false
            }
            if ($newZipPublished) {
                if ($hadPreviousZip) {
                    [IO.File]::Replace($previousZip, $publishedZip, [NullString]::Value)
                    $hadPreviousZip = $false
                } elseif ([IO.File]::Exists($publishedZip)) {
                    [IO.File]::Delete($publishedZip)
                }
                $newZipPublished = $false
            }
        } catch {
            $preserveStagingOnFailure = [IO.Directory]::Exists((Join-Path $stagedApp 'data')) -or
                [IO.File]::Exists((Join-Path $stagedApp 'data'))
            $locations = @()
            if ([IO.Directory]::Exists($previousPublish)) { $locations += $previousPublish }
            if ($preserveStagingOnFailure) { $locations += $publishStaging }
            $locationText = if ($locations.Count -gt 0) { ' Recovery data is preserved at ' + ($locations -join ', ') + '.' } else { '' }
            throw ('The publish update failed and automatic recovery could not finish. ' + $_.Exception.Message + $locationText)
        }
        throw
    }

    if ($hadPreviousPublish) {
        try { [IO.Directory]::Delete($previousPublish, $true) }
        catch { Write-Warning "The update succeeded. Previous application files remain at $previousPublish." }
    }
    if ($hadPreviousZip) {
        try { [IO.File]::Delete($previousZip) }
        catch { Write-Warning "The update succeeded. The previous ZIP remains at $previousZip." }
    }

    Write-Output "App: $(Join-Path $publishDirectory 'WTReplay.Desktop.exe')"
    if ($CreateArchive) { Write-Output "ZIP: $publishedZip" }
} finally {
    foreach ($key in $previousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previousEnvironment[$key], 'Process')
    }

    if ([IO.Directory]::Exists($publishStaging) -and -not $preserveStagingOnFailure) {
        $stagingFullPath = (Resolve-Path -LiteralPath $publishStaging).ProviderPath
        $allowedPrefix = (Resolve-Path -LiteralPath $cacheRoot).ProviderPath + [IO.Path]::DirectorySeparatorChar
        if ($stagingFullPath.StartsWith($allowedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            [IO.Directory]::Delete($stagingFullPath, $true)
        }
    }
}
