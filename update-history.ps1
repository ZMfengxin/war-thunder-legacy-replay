<#
.SYNOPSIS
复用本地缓存和桌面 Steam 登录，增量维护历史版本目录。
.EXAMPLE
.\update-history.ps1 -Publish
补齐剩余版本并更新 dist/Modern 直接运行目录。
.EXAMPLE
.\update-history.ps1 -CacheOnly
离线核验已有资料并合并目录。
#>
[CmdletBinding()]
param(
    [string] $SteamExe,
    [switch] $CacheOnly,
    [switch] $NoBuild,
    [switch] $Publish,
    [string[]] $AdditionalCacheRoot = @()
)

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$stateRoot = Join-Path $projectRoot 'obj/modern/history-maintenance'
$sourceRoot = Join-Path $projectRoot 'dist/Modern/data/historical-metadata'
$catalogPath = Join-Path $projectRoot 'dist/Modern/data/historical-builds.json'
$dotnet = & (Join-Path $projectRoot 'scripts/resolve-dotnet.ps1')
$sdkRoot = [IO.Path]::GetDirectoryName($dotnet)
$historyTool = Join-Path $projectRoot 'tools/HistoryMaintenance/bin/Release/net10.0/HistoryMaintenance.dll'
if (-not $SteamExe) { $SteamExe = (Get-ItemProperty 'HKCU:/Software/Valve/Steam').SteamExe }
$SteamExe = [IO.Path]::GetFullPath($SteamExe)
if (-not (Test-Path -LiteralPath $SteamExe -PathType Leaf)) { throw "找不到 Steam 程序 $SteamExe" }

$environment = @{
    DOTNET_ROOT = $sdkRoot
    DOTNET_CLI_HOME = (Join-Path $projectRoot 'obj/modern/dotnet-cli')
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    NUGET_PACKAGES = (Join-Path $projectRoot 'obj/modern/packages')
    TEMP = (Join-Path $projectRoot 'obj/modern/temp')
    TMP = (Join-Path $projectRoot 'obj/modern/temp')
}
$previousEnvironment = @{}
foreach ($key in $environment.Keys) { $previousEnvironment[$key] = [Environment]::GetEnvironmentVariable($key, 'Process') }
$previousEncoding = [Console]::OutputEncoding

try {
    [IO.Directory]::CreateDirectory($stateRoot) | Out-Null
    [IO.Directory]::CreateDirectory($environment.TEMP) | Out-Null
    foreach ($key in $environment.Keys) { [Environment]::SetEnvironmentVariable($key, $environment[$key], 'Process') }
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    if (-not $NoBuild) {
        & $dotnet build (Join-Path $projectRoot 'tools/HistoryMaintenance/HistoryMaintenance.csproj') --configuration Release --no-restore --disable-build-servers
        if ($LASTEXITCODE -ne 0) { throw '历史目录工具编译失败。' }
    }
    if (-not (Test-Path -LiteralPath $historyTool -PathType Leaf)) { throw '历史目录工具尚未编译，请移除 -NoBuild 后重试。' }

    $cacheRoots = [Collections.Generic.List[string]]::new()
    $cacheRoots.Add($sourceRoot)
    $cacheRoots.Add((Join-Path ([IO.Path]::GetDirectoryName($SteamExe)) 'depotcache'))
    $cacheRoots.Add((Join-Path ([IO.Path]::GetDirectoryName($SteamExe)) 'steamapps/depotcache'))
    $cacheRoots.Add((Join-Path $projectRoot 'clients'))
    foreach ($directory in Get-ChildItem (Join-Path $projectRoot 'obj/modern') -Directory) {
        if ($directory.Name -match '^(desktop-session-live$|history-catalog-live-|steam-history-live-check|steam-window-fix-|steam-session-fix-|steam-history-feedback$|steam-history-auto-final-|metadata-recovery-live-)') {
            $cacheRoots.Add($directory.FullName)
        }
    }
    $binRoot = Join-Path $projectRoot 'app/WTReplay.Desktop/bin'
    if (Test-Path -LiteralPath $binRoot) {
        foreach ($directory in Get-ChildItem $binRoot -Directory -Recurse -Filter data) { $cacheRoots.Add($directory.FullName) }
    }
    foreach ($directory in $AdditionalCacheRoot) { $cacheRoots.Add([IO.Path]::GetFullPath($directory)) }
    $roots = @($cacheRoots | Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -Unique)
    $catalogImports = @(
        (Join-Path $projectRoot 'src/historical-builds.json')
        foreach ($directory in $roots) {
            Get-ChildItem -LiteralPath $directory -Filter historical-builds.json -File -Recurse | Select-Object -ExpandProperty FullName
        }
    ) | Select-Object -Unique
    $mirrors = @((Join-Path $projectRoot 'dist/Modern/historical-builds.json'))
    $backupRoot = Join-Path $stateRoot ('backups/' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss-fff'))
    [IO.Directory]::CreateDirectory($backupRoot) | Out-Null
    $index = 0
    foreach ($path in @($catalogPath) + $mirrors) {
        if (Test-Path -LiteralPath $path) { Copy-Item -LiteralPath $path -Destination (Join-Path $backupRoot ("catalog-$index.json")) }
        $index++
    }
    $options = @{
        catalogPath = $catalogPath
        sourceRoot = $sourceRoot
        steamExe = $SteamExe
        stateDirectory = $stateRoot
        catalogImports = @($catalogImports)
        cacheRoots = $roots
        mirrorPaths = $mirrors
        cacheOnly = [bool] $CacheOnly
    }
    $optionsPath = Join-Path $stateRoot 'run.json'
    [IO.File]::WriteAllText($optionsPath, ($options | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
    $logPath = Join-Path $stateRoot ('run-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') + '.jsonl')
    & $dotnet $historyTool --maintain-history $optionsPath | ForEach-Object {
        [IO.File]::AppendAllText($logPath, $_ + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
        try { $entry = $_ | ConvertFrom-Json } catch { Write-Output $_; return }
        if ($entry.kind -eq 'progress' -and $entry.total -gt 0) {
            Write-Progress -Activity '增量核对历史版本目录' -Status $entry.message -PercentComplete ([Math]::Min(100, 100 * $entry.completed / $entry.total))
        } else { Write-Output $entry.message }
    }
    $resultCode = $LASTEXITCODE
    Write-Progress -Activity '增量核对历史版本目录' -Completed
    Write-Output "结果保存在 $(Join-Path $stateRoot 'result.json')"
    if ($resultCode -ne 0) { throw "历史目录维护退出码为 $resultCode。已保存的结果可供下次续跑，详情见 $logPath" }
    if ($Publish) {
        & (Join-Path $projectRoot 'build-modern.ps1') -NoRestore
    }
} finally {
    [Console]::OutputEncoding = $previousEncoding
    foreach ($key in $previousEnvironment.Keys) { [Environment]::SetEnvironmentVariable($key, $previousEnvironment[$key], 'Process') }
}
