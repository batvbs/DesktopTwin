[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$xamlDir = Join-Path $repoRoot "src/DesktopTwin/View"
$appXaml = Join-Path $repoRoot "src/DesktopTwin/App.xaml"
$viewModelFile = Join-Path $repoRoot "src/DesktopTwin/ViewModel/MainWindowViewModel.cs"

$failures = New-Object System.Collections.Generic.List[string]

$viewModelText = Get-Content $viewModelFile -Raw -Encoding UTF8

$vmProperties = New-Object System.Collections.Generic.HashSet[string]
foreach ($match in [regex]::Matches($viewModelText, '\[ObservableProperty\][\s\S]{0,400}?private\s+[\w\.<>\?\[\]]+\s+_(\w+)\s*[;=]')) {
    $name = $match.Groups[1].Value
    [void]$vmProperties.Add($name.Substring(0, 1).ToUpperInvariant() + $name.Substring(1))
}
foreach ($match in [regex]::Matches($viewModelText, 'public\s+[\w\.<>\?\[\]]+\s+(\w+)\s*(\{|=>)')) {
    [void]$vmProperties.Add($match.Groups[1].Value)
}
foreach ($match in [regex]::Matches($viewModelText, '\[RelayCommand[^\]]*\]\s*(?:private|public)\s+(?:async\s+)?[\w<>]+\s+(\w+)\s*\(')) {
    $name = $match.Groups[1].Value -replace 'Async$', ''
    [void]$vmProperties.Add($name + "Command")
}

Write-Host "ViewModel 可绑定成员：$($vmProperties.Count) 个"

$appText = Get-Content $appXaml -Raw -Encoding UTF8
$resourceKeys = New-Object System.Collections.Generic.HashSet[string]
foreach ($match in [regex]::Matches($appText, 'x:Key="([^"]+)"')) {
    [void]$resourceKeys.Add($match.Groups[1].Value)
}
$knownThemeKeys = @(
    'BooleanToVisibilityConverter',
    'TextThemeFontFamily',
    'ApplicationBackgroundBrush',
    'TextFillColorPrimaryBrush',
    'SolidBackgroundFillColorBaseBrush',
    'DefaultUiTextBoxStyle',
    'DefaultTextBoxStyle'
)

[xml]$project = Get-Content (Join-Path $repoRoot "src/DesktopTwin/DesktopTwin.csproj") -Raw
$uiVersion = ($project.Project.ItemGroup.PackageReference | Where-Object { $_.Include -eq 'WPF-UI' }).Version
$packagesRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$uiDll = Join-Path $packagesRoot "wpf-ui/$uiVersion/lib/net462/Wpf.Ui.dll"
if (-not (Test-Path -LiteralPath $uiDll)) { throw "Missing WPF-UI assembly: $uiDll. Run dotnet restore first." }
$uiAssembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom($uiDll)
$symbolNames = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
foreach ($name in $uiAssembly.GetType('Wpf.Ui.Controls.SymbolRegular', $true).GetEnumNames()) {
    [void]$symbolNames.Add($name)
}

$xamlFiles = Get-ChildItem $xamlDir -Filter *.xaml -Recurse
foreach ($file in $xamlFiles) {
    $text = Get-Content $file.FullName -Raw -Encoding UTF8
    $relative = $file.FullName.Substring($repoRoot.Length + 1)

    foreach ($match in [regex]::Matches($text, '\{Binding\s+([^}]*)\}')) {
        $expression = $match.Groups[1].Value
        if ($expression -match 'ElementName\s*=|RelativeSource\s*=|Source\s*=') {
            continue
        }

        if ($expression -notmatch '^([A-Za-z_][\w\.]*)') {
            continue
        }

        $path = $Matches[1].Split('.')[0]
        if (-not $vmProperties.Contains($path)) {
            $failures.Add("$relative：绑定属性 $path 在 ViewModel 上不存在")
        }
    }

    foreach ($match in [regex]::Matches($text, '\{StaticResource\s+([\w\.]+)\}')) {
        $key = $match.Groups[1].Value
        if (-not $resourceKeys.Contains($key) -and $knownThemeKeys -notcontains $key) {
            $failures.Add("$relative：StaticResource $key 未在 App.xaml 中定义")
        }
    }

    foreach ($match in [regex]::Matches($text, 'Symbol="([A-Za-z0-9]+)"')) {
        $symbol = $match.Groups[1].Value
        if (-not $symbolNames.Contains($symbol)) {
            $failures.Add("$relative：图标 $symbol 不在 SymbolRegular 枚举中")
        }
    }
}

Write-Host "已校验 XAML 文件：$($xamlFiles.Count) 个"

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "发现 $($failures.Count) 处问题：" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}

Write-Host "校验通过：绑定、资源、图标全部可解析。" -ForegroundColor Green
exit 0
