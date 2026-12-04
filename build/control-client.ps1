param(
    [Parameter(Mandatory)][string]$PipeName,
    [Parameter(Mandatory)][string]$RequestJson,
    [ValidateRange(1, 30000)][int]$TimeoutMilliseconds = 6500
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PipeName -cnotmatch '^DesktopTwin\.Control\.[0-9a-fA-F]{32}$') {
    throw 'PipeName must be DesktopTwin.Control.<32 hex digits>.'
}
if (-not [BitConverter]::IsLittleEndian) { throw 'This client requires little-endian framing.' }
$null = $RequestJson | ConvertFrom-Json -ErrorAction Stop
$request = [Text.Encoding]::UTF8.GetBytes($RequestJson)
if ($request.Length -lt 1 -or $request.Length -gt 4096) { throw 'Request must be 1–4096 UTF-8 bytes.' }

function Read-Exactly([IO.Stream]$Stream, [int]$Count, [Threading.CancellationToken]$Token) {
    $buffer = [byte[]]::new($Count)
    $offset = 0
    while ($offset -lt $Count) {
        $read = $Stream.ReadAsync($buffer, $offset, $Count - $offset, $Token).GetAwaiter().GetResult()
        if ($read -eq 0) { throw 'The pipe closed before the complete response arrived.' }
        $offset += $read
    }
    return ,$buffer
}

$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $PipeName, [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
$deadline = [Threading.CancellationTokenSource]::new($TimeoutMilliseconds)
try {
    $token = $deadline.Token
    $null = $pipe.ConnectAsync($token).GetAwaiter().GetResult()
    $header = [BitConverter]::GetBytes([int]$request.Length)
    $null = $pipe.WriteAsync($header, 0, $header.Length, $token).GetAwaiter().GetResult()
    $null = $pipe.WriteAsync($request, 0, $request.Length, $token).GetAwaiter().GetResult()
    $null = $pipe.FlushAsync($token).GetAwaiter().GetResult()
    $replyHeader = Read-Exactly $pipe 4 $token
    $length = [BitConverter]::ToInt32($replyHeader, 0)
    if ($length -lt 1 -or $length -gt 1048576) { throw 'Invalid response length.' }
    $reply = Read-Exactly $pipe $length $token
    $ack = [byte[]]@(1)
    $null = $pipe.WriteAsync($ack, 0, 1, $token).GetAwaiter().GetResult()
    $null = $pipe.FlushAsync($token).GetAwaiter().GetResult()
    [Text.Encoding]::UTF8.GetString($reply)
}
finally {
    $pipe.Dispose()
    $deadline.Dispose()
}
