$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$client = Join-Path $PSScriptRoot 'control-client.ps1'

function Assert-Rejected([scriptblock]$Action) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    if (-not $rejected) { throw 'An invalid request was accepted.' }
}

Assert-Rejected { & $client -PipeName 'other-pipe' -RequestJson '{"command":"state"}' }
$unusedName = 'DesktopTwin.Control.' + [guid]::NewGuid().ToString('N')
Assert-Rejected { & $client -PipeName $unusedName -RequestJson '{' }
Assert-Rejected { & $client -PipeName $unusedName -RequestJson ('"' + ('x' * 4096) + '"') }
Assert-Rejected { & $client -PipeName $unusedName -RequestJson '{"command":"state"}' -TimeoutMilliseconds 200 }

$name = 'DesktopTwin.Control.' + [guid]::NewGuid().ToString('N')
$job = Start-Job -ArgumentList $name -ScriptBlock {
    param($name)
    $pipe = [IO.Pipes.NamedPipeServerStream]::new($name, [IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.WaitForConnection()
        $header = [byte[]]::new(4)
        $pipe.ReadExactly($header, 0, 4)
        $size = [BitConverter]::ToInt32($header, 0)
        $data = [byte[]]::new($size)
        $pipe.ReadExactly($data, 0, $size)
        if ([Text.Encoding]::UTF8.GetString($data) -ne '{"command":"state"}') { throw 'Unexpected request.' }
        $reply = [Text.Encoding]::UTF8.GetBytes('{"ok":true,"result":{"value":42}}')
        $header = [BitConverter]::GetBytes([int]$reply.Length)
        foreach ($byte in $header + $reply) { $pipe.WriteByte($byte); $pipe.Flush() }
        if ($pipe.ReadByte() -ne 1) { throw 'Missing acknowledgement.' }
        'server passed'
    } finally { $pipe.Dispose() }
}
try {
    $response = & $client -PipeName $name -RequestJson '{"command":"state"}'
    if (($response | ConvertFrom-Json).result.value -ne 42) { throw 'Unexpected response.' }
    $null = $job | Wait-Job -Timeout 10
    if ($job.State -ne 'Completed') { throw "Server did not complete: $($job.State)." }
    $server = Receive-Job $job
    if ($server -ne 'server passed') { throw 'Server failed.' }
    'Framing, fragmented reply and acknowledgement passed.'
} finally { Remove-Job $job -Force }
