$ErrorActionPreference = 'Stop'
$localSdk = Join-Path $PSScriptRoot '../tools/dotnet/dotnet.exe'
if ($env:WTREPLAY_DOTNET) {
    (Resolve-Path -LiteralPath $env:WTREPLAY_DOTNET -ErrorAction Stop).ProviderPath
} elseif (Test-Path -LiteralPath $localSdk -PathType Leaf) {
    (Resolve-Path -LiteralPath $localSdk).ProviderPath
} else {
    $command = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $command) { throw 'Install the x64 .NET 10 SDK and add dotnet to PATH.' }
    $command.Source
}
