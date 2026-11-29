[CmdletBinding()]
param(
    [string]$Path
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$launcherPath = if ($Path) { $Path } else { Join-Path $repoRoot "src/DesktopTwin/Services/ChildSessionProcessLauncher.cs" }

if (-not (Test-Path $launcherPath)) {
    throw "找不到 $launcherPath"
}

$content = Get-Content $launcherPath -Raw -Encoding UTF8
$failures = @()

$invariants = @(
    @{
        Name    = "HKCU COM 注册根路径"
        Pattern = 'Software\Classes'
        Hint    = "请改用 ChildSessionProcessLauncher.UserClassesPrefix 拼接，不要再写字面量。"
    },
    @{
        Name    = "任务计划程序 CLSID"
        Pattern = '0f87369f-a4e5-4cfc-bd3e-73e6154572dd'
        Hint    = "请改用 ChildSessionProcessLauncher.TaskSchedulerClsid，不要再写字面量。"
    }
)

foreach ($item in $invariants) {
    $count = ([regex]::Matches($content, [regex]::Escape($item.Pattern))).Count
    if ($count -ne 1) {
        $failures += "$($item.Name)（$($item.Pattern)）出现了 $count 次，应当只出现 1 次。$($item.Hint)"
    }
}

if ($failures.Count -gt 0) {
    Write-Host "常量单一来源校验未通过：" -ForegroundColor Red
    foreach ($failure in $failures) {
        Write-Host "  - $failure" -ForegroundColor Red
    }
    exit 1
}

Write-Host "常量单一来源校验通过：$($invariants.Count) 项均为唯一定义。"
