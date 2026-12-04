# 重新生成 Windows.Graphics.Capture 的最小 CsWinRT 投影。
#
# 正常构建不需要运行本脚本；Generated/ 已提交。只有在升级 CsWinRT、
# Windows SDK 投影或 RdpWgcCapture 用到的类型发生变化时才需要重新生成。
#
# 依赖：
#   - Microsoft.Windows.CsWinRT 2.3.1（dotnet restore 后位于 NuGet 缓存）
#   - microsoft.windows.sdk.net.ref 10.0.19041.57 的 contract winmd
#     （优先读 NuGet 缓存；没有时下载到临时目录）
#   - 当前系统的 Windows.Foundation.winmd

[CmdletBinding()]
param(
    [string]$CsWinRT = "",
    [string]$Contract = "",
    [string]$Foundation = "$env:WINDIR\System32\WinMetadata\Windows.Foundation.winmd",
    [string]$Output = "$PSScriptRoot\Generated"
)

$ErrorActionPreference = "Stop"

$sdkPackageVersion = "10.0.19041.57"
$nugetRoot = if ($env:NUGET_PACKAGES) {
    $env:NUGET_PACKAGES
} else {
    Join-Path $env:USERPROFILE ".nuget\packages"
}

if (-not $CsWinRT) {
    $CsWinRT = Join-Path $nugetRoot "microsoft.windows.cswinrt\2.3.1\cswinrt.exe"
}

if (-not $Contract) {
    $cachedContract = Join-Path $nugetRoot "microsoft.windows.sdk.net.ref\$sdkPackageVersion\winmd\Windows.Foundation.UniversalApiContract.winmd"
    if (Test-Path $cachedContract) {
        $Contract = $cachedContract
    } else {
        $downloadDir = Join-Path $env:TEMP "DesktopTwin.WgcProjection.$sdkPackageVersion"
        $packageName = "microsoft.windows.sdk.net.ref.$sdkPackageVersion"
        $nupkg = Join-Path $downloadDir "$packageName.nupkg"
        $zip = Join-Path $downloadDir "$packageName.zip"
        $extract = Join-Path $downloadDir "pkg"
        $url = "https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.net.ref/$sdkPackageVersion/$packageName.nupkg"

        New-Item -ItemType Directory -Path $downloadDir -Force | Out-Null
        if (-not (Test-Path $nupkg)) {
            Write-Host "NuGet 缓存中没有 $packageName，正在下载..."
            $tempNupkg = "$nupkg.tmp"
            try {
                Invoke-WebRequest -Uri $url -OutFile $tempNupkg -UseBasicParsing
            } catch {
                throw "下载 $packageName 失败；请检查网络，或用 -Contract 指定本地 contract winmd。$($_.Exception.Message)"
            }
            Move-Item $tempNupkg $nupkg -Force
        }
        if (-not (Test-Path $extract)) {
            Copy-Item $nupkg $zip -Force
            Expand-Archive -Path $zip -DestinationPath $extract -Force
        }

        $Contract = Join-Path $extract "winmd\Windows.Foundation.UniversalApiContract.winmd"
    }
}

foreach ($path in @($CsWinRT, $Contract, $Foundation)) {
    if (-not (Test-Path $path)) {
        throw "找不到生成依赖：$path"
    }
}

$includes = @(
    "Windows.Graphics.Capture.GraphicsCaptureItem",
    "Windows.Graphics.Capture.Direct3D11CaptureFramePool",
    "Windows.Graphics.Capture.Direct3D11CaptureFrame",
    "Windows.Graphics.Capture.GraphicsCaptureSession",
    "Windows.Graphics.Capture.IGraphicsCaptureItem",
    "Windows.Graphics.Capture.IDirect3D11CaptureFrame",
    "Windows.Graphics.Capture.IDirect3D11CaptureFramePool",
    "Windows.Graphics.Capture.IGraphicsCaptureSession",
    "Windows.Graphics.SizeInt32",
    "Windows.Graphics.DirectX.DirectXPixelFormat",
    "Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice",
    "Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface",
    "Windows.Graphics.DirectX.Direct3D11.Direct3DSurfaceDescription",
    "Windows.Graphics.DirectX.Direct3D11.Direct3DMultisampleDescription",
    "Windows.Graphics.Imaging.SoftwareBitmap",
    "Windows.Graphics.Imaging.BitmapEncoder",
    "Windows.Graphics.Imaging.BitmapTransform",
    "Windows.Graphics.Imaging.BitmapBounds",
    "Windows.Graphics.Imaging.BitmapPixelFormat",
    "Windows.Graphics.Imaging.BitmapAlphaMode",
    "Windows.Graphics.Imaging.BitmapBufferAccessMode",
    "Windows.Graphics.Imaging.BitmapBuffer",
    "Windows.Graphics.Imaging.BitmapPlaneDescription",
    "Windows.Graphics.Imaging.BitmapCodecInformation",
    "Windows.Graphics.Imaging.BitmapTypedValue",
    "Windows.Graphics.Imaging.BitmapDecoder",
    "Windows.Graphics.Imaging.BitmapProperties",
    "Windows.Graphics.Imaging.BitmapFlip",
    "Windows.Graphics.Imaging.BitmapInterpolationMode",
    "Windows.Graphics.Imaging.BitmapRotation",
    "Windows.Graphics.Imaging.IBitmapBuffer",
    "Windows.Graphics.Imaging.IBitmapEncoder",
    "Windows.Graphics.Imaging.IBitmapTransform",
    "Windows.Graphics.Imaging.ISoftwareBitmap",
    "Windows.Graphics.Imaging.IBitmapCodecInformation",
    "Windows.Graphics.Imaging.IBitmapFrame",
    "Windows.Graphics.Imaging.IBitmapFrameWithSoftwareBitmap",
    "Windows.Graphics.Imaging.IBitmapDecoder",
    "Windows.Graphics.Imaging.ImageStream",
    "Windows.Graphics.Imaging.BitmapFrame",
    "Windows.Graphics.Imaging.PixelDataProvider",
    "Windows.Graphics.Imaging.ExifOrientationMode",
    "Windows.Graphics.Imaging.ColorManagementMode",
    "Windows.Graphics.Imaging.IBitmapPropertiesView",
    "Windows.Graphics.Imaging.IBitmapProperties",
    "Windows.Graphics.Imaging.BitmapPropertySet",
    "Windows.Graphics.Imaging.IBitmapTypedValue",
    "Windows.Graphics.Imaging.IPixelDataProvider",
    "Windows.Storage.Streams.InMemoryRandomAccessStream",
    "Windows.Storage.Streams.DataReader",
    "Windows.Storage.Streams.IRandomAccessStream",
    "Windows.Storage.Streams.IInputStream",
    "Windows.Storage.Streams.IOutputStream",
    "Windows.Storage.Streams.IBuffer",
    "Windows.Storage.Streams.IDataReader",
    "Windows.Storage.Streams.ByteOrder",
    "Windows.Storage.Streams.InputStreamOptions",
    "Windows.Storage.Streams.UnicodeEncoding",
    "Windows.Storage.Streams.Buffer",
    "Windows.Storage.Streams.IContentTypeProvider",
    "Windows.Storage.Streams.RandomAccessStreamReference",
    "Windows.Foundation"
)

if (Test-Path $Output) {
    Remove-Item $Output -Recurse -Force
}

New-Item -ItemType Directory -Path $Output -Force | Out-Null

$arguments = @(
    "-input", $Contract,
    "-input", $Foundation,
    "-output", $Output,
    "-target", "net8.0",
    "-exclude", "Windows.Foundation.Diagnostics"
)

foreach ($include in $includes) {
    $arguments += @("-include", $include)
}

& $CsWinRT @arguments
if ($LASTEXITCODE -ne 0) {
    throw "cswinrt 生成失败，退出码 $LASTEXITCODE"
}

Write-Host "已生成到 $Output"
