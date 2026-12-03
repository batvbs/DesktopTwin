[CmdletBinding()]
param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot "src/DesktopTwin/DesktopTwin.csproj"
$artifactsDir = Join-Path $repoRoot "artifacts"
$publishRoot = Join-Path $artifactsDir "publish"
$distDir = Join-Path $artifactsDir "dist"

Write-Host "仓库根目录：$repoRoot"

$version = (Get-Item $project | Select-String -Pattern "<Version>([^<]+)</Version>").Matches[0].Groups[1].Value
if (-not $version) {
    $version = "0.0.0"
}

$standaloneName = "DesktopTwin-$version.exe"
$frameworkName = "DesktopTwin-$version-NET11.exe"

foreach ($dir in @($publishRoot, $distDir)) {
    if (Test-Path $dir) {
        Remove-Item $dir -Recurse -Force
    }
}

function Publish-Variant {
    param(
        [Parameter(Mandatory = $true)][string]$OutputDir,
        [Parameter(Mandatory = $true)][bool]$SelfContained
    )

    $publishArgs = @(
        "publish", $project,
        "-c", $Configuration,
        "-r", "win-x64",
        "-o", $OutputDir,
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:DebugType=none",
        "--nologo"
    )

    if ($SelfContained) {
        $publishArgs += @("--self-contained", "true")
        $publishArgs += @("-p:EnableCompressionInSingleFile=false")
    }
    else {
        $publishArgs += @("--self-contained", "false")
    }

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败（SelfContained=$SelfContained），退出码 $LASTEXITCODE"
    }

    Get-ChildItem $OutputDir -Filter *.pdb -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force
}

Write-Host ""
Write-Host "=== 1/3 发布：自带运行时 ==="
Publish-Variant -OutputDir (Join-Path $publishRoot "standalone") -SelfContained $true

Write-Host ""
Write-Host "=== 2/3 发布：框架依赖 ==="
Publish-Variant -OutputDir (Join-Path $publishRoot "framework") -SelfContained $false

Write-Host ""
Write-Host "=== 3/3 输出到 artifacts/dist ==="

New-Item -ItemType Directory -Path $distDir -Force | Out-Null

$standaloneExe = Join-Path $distDir $standaloneName
$frameworkExe = Join-Path $distDir $frameworkName

Copy-Item (Join-Path $publishRoot "standalone/DesktopTwin.exe") $standaloneExe
Copy-Item (Join-Path $publishRoot "framework/DesktopTwin.exe") $frameworkExe

$readmeTemplate = Join-Path $PSScriptRoot "release-readme.txt"
if (-not (Test-Path $readmeTemplate)) {
    throw "缺少说明文件模板：$readmeTemplate"
}

$standaloneHash = (Get-FileHash $standaloneExe -Algorithm SHA256).Hash
$frameworkHash = (Get-FileHash $frameworkExe -Algorithm SHA256).Hash

$readme = (Get-Content $readmeTemplate -Raw -Encoding UTF8).
    Replace("{{VERSION}}", $version).
    Replace("{{SHA256_STANDALONE}}", $standaloneHash).
    Replace("{{SHA256_FRAMEWORK}}", $frameworkHash)

$readmePath = Join-Path $distDir "README.txt"
[System.IO.File]::WriteAllText($readmePath, $readme, (New-Object System.Text.UTF8Encoding($true)))

Write-Host ""
Write-Host "完成：$distDir"
Write-Host ("  {0}" -f $standaloneName)
Write-Host ("    {0,7:N1} MB   {1}" -f ((Get-Item $standaloneExe).Length / 1MB), $standaloneHash)
Write-Host ("  {0}" -f $frameworkName)
Write-Host ("    {0,7:N1} MB   {1}" -f ((Get-Item $frameworkExe).Length / 1MB), $frameworkHash)
Write-Host ("  README.txt")
Write-Host ("    {0,7:N1} KB   {1}" -f ((Get-Item $readmePath).Length / 1KB), (Get-FileHash $readmePath -Algorithm SHA256).Hash)
