# DesktopTwin.WgcProjection

这是 `Windows.Graphics.Capture` 所需的最小 C#/WinRT 投影，用来替代完整的
`Microsoft.Windows.SDK.NET.dll`（约 24.9 MB）。

## 为什么需要

`RdpWgcCapture` 只用到 `Windows.Graphics.Capture`、`Windows.Graphics.DirectX`、
`Windows.Graphics.Imaging`、`Windows.Storage.Streams` 和 `Windows.Foundation` 的少量类型。
完整 Windows SDK 投影包含整个 `Windows.*` API，因此框架依赖版会被撑大约 25 MB。

## 生成方式

用同目录的 `generate.ps1` 重新生成：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File src/WgcProjection/generate.ps1
```

脚本使用 CsWinRT 2.3.1 的 `cswinrt.exe`，以 10.0.19041 的
`Windows.Foundation.UniversalApiContract.winmd` 为主，并补充当前系统的
`Windows.Foundation.winmd`。`-include` 列表只保留 `RdpWgcCapture` 实际用到的类型，
生成结果已提交到 `Generated/`，正常构建不需要运行脚本。

首次运行如果 NuGet 缓存中没有 `microsoft.windows.sdk.net.ref` 10.0.19041.57，
脚本会从 NuGet 下载并解压到 `%TEMP%`；离线环境可以用 `-Contract` 指向本地的
`Windows.Foundation.UniversalApiContract.winmd`。脚本保存为 UTF-8 with BOM，
兼容 Windows PowerShell 5.1 和 PowerShell 7。

## Stubs.cs

`GraphicsCaptureItem.CreateFromVisual`、`Direct3D11CaptureFramePool.DispatcherQueue` 和
`RandomAccessStreamReference.CreateFromFile` 会引用 `Windows.UI.Composition.Visual`、
`Windows.System.DispatcherQueue`、`Windows.Storage.IStorageFile`。DesktopTwin 不使用这些成员，
所以 `Stubs.cs` 只提供编译所需的空实现。**不要调用这些成员**；它们没有真实的 WinRT 投影。

## 注意

- 生成输入里的 `Windows.Foundation.winmd` 来自当前系统；如果要让投影完全对应 19041，
  应改用固定版本的 Windows SDK winmd。
- 这个项目只服务于 `RdpWgcCapture`，不是通用 Windows SDK 投影。
- 应用通过 `IncludeWindowsSDKRefFrameworkReferences=false` 关闭完整投影，
  并引用本项目；测试项目也做了同样设置。
