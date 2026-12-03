param(
    [Parameter(Mandatory = $true)][string]$BaselineAssemblyPath,
    [Parameter(Mandatory = $true)][string]$CandidateAssemblyPath,
    [Parameter(Mandatory = $true)][string]$BaselineCommit,
    [Parameter(Mandatory = $true)][string]$CandidateCommit,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidateRange(0,3)][int]$StartIndex = 0
)
$ErrorActionPreference = 'Stop'
$taskOutput = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$taskAssemblies = @{ baseline=(Resolve-Path -LiteralPath $BaselineAssemblyPath).Path; candidate=(Resolve-Path -LiteralPath $CandidateAssemblyPath).Path }
$taskCommits = @{ baseline=$BaselineCommit; candidate=$CandidateCommit }
$taskProbe = Join-Path $PSScriptRoot 'bin/Release/net11.0-windows'
$taskDriver = Join-Path $taskProbe 'DesktopTwin.Tests.dll'
New-Item -ItemType Directory -Path $taskOutput -Force | Out-Null
dotnet build (Join-Path $PSScriptRoot 'Probe.csproj') -c Release "-p:DesktopTwinAssemblyPath=$($taskAssemblies.baseline)" --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Probe build failed.' }
$taskOriginalTiering = $env:DOTNET_TieredCompilation
try {
    $env:DOTNET_TieredCompilation = '0'
    $taskRuns = @('baseline','candidate','candidate','baseline')
    for ($taskIndex = $StartIndex; $taskIndex -lt $taskRuns.Count; $taskIndex++) {
        $taskVariant = $taskRuns[$taskIndex]
        Copy-Item -LiteralPath $taskAssemblies[$taskVariant] -Destination (Join-Path $taskProbe 'DesktopTwin.dll') -Force
        $taskPath = Join-Path $taskOutput ('no-tiering-{0:D2}-{1}.json' -f ($taskIndex + 1), $taskVariant)
        dotnet $taskDriver all $taskCommits[$taskVariant] $taskPath count 5000 3
        if ($LASTEXITCODE -ne 0) { throw "Probe failed: $taskVariant" }
    }
    $env:DOTNET_TieredCompilation = $null
    foreach ($taskVariant in @('candidate','baseline')) {
        Copy-Item -LiteralPath $taskAssemblies[$taskVariant] -Destination (Join-Path $taskProbe 'DesktopTwin.dll') -Force
        dotnet $taskDriver active $taskCommits[$taskVariant] (Join-Path $taskOutput "default-$taskVariant.json") count 5000 3 10000
        if ($LASTEXITCODE -ne 0) { throw "Default probe failed: $taskVariant" }
    }
}
finally { $env:DOTNET_TieredCompilation = $taskOriginalTiering }
