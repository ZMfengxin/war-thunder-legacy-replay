[CmdletBinding()]
param(
    [ValidateSet('All', 'TaskDeleteChecks', 'NoticeChecks')]
    [string] $Suite = 'All',
    [string] $AppDirectory
)

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (-not $AppDirectory) { $AppDirectory = Join-Path $projectRoot 'dist/Modern' }
$AppDirectory = (Resolve-Path -LiteralPath $AppDirectory).ProviderPath
$dotnet = & (Join-Path $projectRoot 'scripts/resolve-dotnet.ps1')
$project = Join-Path $PSScriptRoot 'RegressionChecks.csproj'
$workRoot = Join-Path $projectRoot 'obj/modern/regression-checks'
$packages = Join-Path $projectRoot 'obj/modern/packages'
$environment = @{
    DOTNET_ROOT = [IO.Path]::GetDirectoryName($dotnet)
    DOTNET_CLI_HOME = (Join-Path $projectRoot 'obj/modern/dotnet-cli')
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    NUGET_PACKAGES = $packages
    NUGET_HTTP_CACHE_PATH = (Join-Path $projectRoot 'obj/modern/nuget-http')
    NUGET_SCRATCH = (Join-Path $projectRoot 'obj/modern/nuget-scratch')
    PATH = ($AppDirectory + [IO.Path]::PathSeparator + [Environment]::GetEnvironmentVariable('PATH', 'Process'))
    TEMP = (Join-Path $workRoot 'temp')
    TMP = (Join-Path $workRoot 'temp')
    WTREPLAY_NOTICE_CHECK_ROOT = (Join-Path $workRoot ('notice-' + [Guid]::NewGuid().ToString('N')))
    WTREPLAY_PROJECT_ROOT = $projectRoot
}
$previous = @{}
foreach ($key in $environment.Keys) { $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process') }

function Build-Check([string] $Name) {
    & $dotnet build $project --configuration Release --runtime win-x64 --no-restore --disable-build-servers "-p:CheckSuite=$Name" "-p:RegressionAppDirectory=$AppDirectory" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Regression check build failed: $Name" }
    $assembly = Join-Path $PSScriptRoot "bin/$Name/Release/net10.0-windows10.0.19041.0/win-x64/WTReplay.Regression.$Name.dll"
    if (-not [IO.File]::Exists($assembly)) { throw "Missing check assembly: $assembly" }
    return $assembly
}

try {
    [IO.Directory]::CreateDirectory($environment.TEMP) | Out-Null
    foreach ($key in $environment.Keys) { [Environment]::SetEnvironmentVariable($key, $environment[$key], 'Process') }
    if (-not [IO.File]::Exists((Join-Path $AppDirectory 'WTReplay.Desktop.dll'))) {
        throw 'Build the modern distribution before running these checks.'
    }
    # Only the existing project package cache is used; this does not download dependencies.
    & $dotnet restore $project --runtime win-x64 --source $packages --ignore-failed-sources -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed; retain the project package cache.' }
    $selected = if ($Suite -eq 'All') {
        @('TaskDeleteChecks', 'NoticeChecks')
    } else { @($Suite) }
    $worker = $null
    if ($selected -contains 'TaskDeleteChecks') {
        # The fixture renames this EXE to steam.exe. Use a portable Framework
        # executable so the renamed worker does not need a companion DLL.
        $worker = Join-Path $workRoot 'IdleWorker.exe'
        $compiler = Join-Path ([Environment]::GetFolderPath('Windows')) 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        & $compiler /nologo /target:exe /platform:x64 "/out:$worker" (Join-Path $PSScriptRoot 'IdleWorker.cs')
        if ($LASTEXITCODE -ne 0) { throw 'The isolated transfer worker could not be built.' }
    }
    foreach ($name in $selected) {
        $assembly = Build-Check $name
        $fixture = Join-Path $workRoot ($name + '-' + [Guid]::NewGuid().ToString('N'))
        $checkArguments = @($fixture)
        if ($name -eq 'TaskDeleteChecks') { $checkArguments += $worker }
        if ($name -eq 'NoticeChecks') { $checkArguments = @() }
        & $dotnet $assembly @checkArguments
        if ($LASTEXITCODE -ne 0) { throw "Regression check failed: $name" }
    }
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
}
