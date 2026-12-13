[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$OutputDirectory,
    [string]$Dotnet = (Join-Path $PSScriptRoot '../.tools/dotnet/dotnet.exe')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$publish = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $publish) { throw "Choose a new output directory: $publish" }
$dotnetPath = (Resolve-Path -LiteralPath $Dotnet).Path
$env:DOTNET_CLI_HOME = Join-Path $project '.tools/cli-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (-not $env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $project '.tools/nuget' }
if (-not $env:NUGET_HTTP_CACHE_PATH) { $env:NUGET_HTTP_CACHE_PATH = Join-Path $project '.tools/nuget-http-cache' }

& $dotnetPath publish (Join-Path $project 'src/MoodleCourseDownloader') -c Release -r win-x64 --self-contained true -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
# Keep app-local dependencies isolated. An installed global .NET runtime is not required for either executable.
& $dotnetPath publish (Join-Path $project 'src/MoodleCourseDownloader.Agent') -c Release -r win-x64 --self-contained true -o (Join-Path $publish 'Agent')
if ($LASTEXITCODE -ne 0) { throw 'Agent publish failed.' }
foreach ($entry in @('MoodleCourseDownloader.exe', 'hostfxr.dll', 'Agent/MoodleCourseDownloader.Agent.exe',
        'Agent/hostfxr.dll', 'Agent/ModelContextProtocol.dll', 'Agent/AGENT-SETUP.md')) {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $entry) -PathType Leaf)) { throw "Missing runtime artifact: $entry" }
}
if ((Get-FileHash -LiteralPath (Join-Path $publish 'Agent/AGENT-SETUP.md')).Hash -ne
    (Get-FileHash -LiteralPath (Join-Path $project 'AGENT-SETUP.md')).Hash) {
    throw 'The packaged setup guide differs from the source guide.'
}
