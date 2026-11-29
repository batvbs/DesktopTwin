param(
    [Parameter(Mandatory = $true)][string]$TlaToolsJar,
    [string]$ResultsDirectory = (Join-Path $PSScriptRoot '../artifacts/tla-revocation')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$jar = (Resolve-Path -LiteralPath $TlaToolsJar).Path
$models = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../docs/formal')).Path
[void][IO.Directory]::CreateDirectory($ResultsDirectory)
$results = (Resolve-Path -LiteralPath $ResultsDirectory).Path
$cases = @(
    @{ Name = 'before'; Expected = 12 },
    @{ Name = 'ack-mutation'; Expected = 12 },
    @{ Name = 'fixed'; Expected = 0 }
)
Push-Location $models
try {
    foreach ($case in $cases) {
        $config = 'InputRevocationBarrier-' + $case.Name
        $log = Join-Path $results ($config + '.log')
        $metadata = Join-Path $results ($case.Name + '-' + [Guid]::NewGuid().ToString('N'))
        & java -XX:+UseParallelGC -Xmx1g -cp $jar tlc2.TLC -workers 1 -config ($config + '.cfg') -metadir $metadata InputRevocationBarrier.tla *> $log
        $code = $LASTEXITCODE
        Get-Content -LiteralPath $log -Tail 8
        if ($code -ne $case.Expected) { throw "TLC $config returned $code; expected $($case.Expected). See $log" }
    }
}
finally { Pop-Location }
Write-Host 'Revocation model: original and mutation rejected; fixed safety and liveness passed.'
