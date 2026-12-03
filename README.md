# DesktopTwin · 桌面分身

在窗口里连接 Windows 自带的子会话，让另一组桌面程序在同一台电脑上运行。

本仓库延续 [batvbs/DesktopTwin](https://github.com/batvbs/DesktopTwin) 的实现；桌面分身代码最初来自 [BetterGI](https://github.com/babalae/better-genshin-impact)。许可证为 GPL-3.0，第三方说明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

## 当前工具与依赖版本

以下版本读取 `main` 分支的 [SDK 配置](global.json)、[程序项目](src/DesktopTwin/DesktopTwin.csproj)和[测试项目](tests/DesktopTwin.Tests/DesktopTwin.Tests.csproj)，依赖更新后自动刷新；徽章可能有短暂缓存。

| 类型 | 工具或依赖 | 当前版本 |
| --- | --- | --- |
| 构建工具 | .NET SDK | ![.NET SDK 版本](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Fglobal.json&query=%24.sdk.version&label=version) |
| 程序依赖 | CommunityToolkit.Mvvm | ![CommunityToolkit.Mvvm 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Fsrc%2FDesktopTwin%2FDesktopTwin.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27CommunityToolkit.Mvvm%27%5D%2F%40Version&label=version) |
| 程序依赖 | Microsoft.Xaml.Behaviors.Wpf | ![Microsoft.Xaml.Behaviors.Wpf 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Fsrc%2FDesktopTwin%2FDesktopTwin.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27Microsoft.Xaml.Behaviors.Wpf%27%5D%2F%40Version&label=version) |
| 程序依赖 | WPF-UI | ![WPF-UI 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Fsrc%2FDesktopTwin%2FDesktopTwin.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27WPF-UI%27%5D%2F%40Version&label=version) |
| 构建依赖 | Microsoft.NET.ILLink.Tasks | ![Microsoft.NET.ILLink.Tasks 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Fsrc%2FDesktopTwin%2FDesktopTwin.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27Microsoft.NET.ILLink.Tasks%27%5D%2F%40Version&label=version) |
| 测试依赖 | coverlet.collector | ![coverlet.collector 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Ftests%2FDesktopTwin.Tests%2FDesktopTwin.Tests.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27coverlet.collector%27%5D%2F%40Version&label=version) |
| 测试依赖 | Microsoft.NET.Test.Sdk | ![Microsoft.NET.Test.Sdk 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Ftests%2FDesktopTwin.Tests%2FDesktopTwin.Tests.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27Microsoft.NET.Test.Sdk%27%5D%2F%40Version&label=version) |
| 测试依赖 | NetArchTest.Rules | ![NetArchTest.Rules 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Ftests%2FDesktopTwin.Tests%2FDesktopTwin.Tests.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27NetArchTest.Rules%27%5D%2F%40Version&label=version) |
| 测试依赖 | xunit | ![xunit 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Ftests%2FDesktopTwin.Tests%2FDesktopTwin.Tests.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27xunit%27%5D%2F%40Version&label=version) |
| 测试依赖 | xunit.runner.visualstudio | ![xunit.runner.visualstudio 版本](https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Fcrazysmile-PhD%2FDesktopTwin%2Fmain%2Ftests%2FDesktopTwin.Tests%2FDesktopTwin.Tests.csproj&query=%2F%2FPackageReference%5B%40Include%3D%27xunit.runner.visualstudio%27%5D%2F%40Version&label=version) |

## 工作方式

程序调用 Windows Child Session API，并用系统的 RDP ActiveX 控件显示子会话。它有另一套桌面、窗口和应用进程，仍使用本机 CPU、GPU、内存与当前账户可访问的文件。它不提供虚拟机或沙盒隔离，也不保证软件能双开。

连接时直接调用 Windows Child Session，不做环境预检，也不因诊断启发式判断阻止尝试。Windows 环境检查与修复按 [BetterGI 原版范围](docs/bgi-diagnostics-baseline.md) 保留，由用户从“诊断”主动打开。退出时等待 Windows 接受注销请求后关闭主程序；请求超时或失败会提示并保留窗口。Windows 仍可能继续清理分身；“关闭系统 Child Sessions 功能”仍等待注销完成。

微软将 Child Session 定义为绑定父会话的特殊本机回环远程桌面会话。系统同时只能有一个处于活动且已连接状态的子会话；父会话结束时子会话也会结束。详见 [Child Sessions](https://learn.microsoft.com/en-us/windows/win32/termserv/child-sessions)。本程序另有全局单实例限制。

## 使用

1. 在 Windows 上运行构建产物。程序清单要求管理员权限；首次连接前会说明启用系统 Child Sessions 功能。
2. 点击“启动并连接”。连接完成后，在分身窗口内运行程序，或从控制中心选择要启动的本地 `.exe`。
3. 需要自动启动目标程序时启用对应设置。程序只在新建会话并完成登录后自动启动目标，接管已有会话时不重复打开。

会话状态由 RDP 回调与窗口操作刷新，闲置时不再每 500 毫秒查询系统。目标程序启动直接使用当前请求，不以 DesktopTwin 设置文件写入成功为前提；设置由保存服务合并写入，失败时会提示。正常退出前会等待待保存的设置；若保存失败，可返回修复或选择不保存退出。

正常的 Child Session 连接会复用父会话身份，不能把“首次必定弹登录框”当成固定流程。若实际出现凭据提示，按提示使用账户凭据；不要从 `C:\Users` 文件夹名称推断登录名。详见 [排查手册](docs/troubleshooting.md)。

程序不保存、验证或向 RDP 提供账户密码；若 Windows 显示凭据框，请自行输入。旧版设置中的 Automation 数据会保留，但不会解密或用于连接。

| 操作 | 实际效果 |
| --- | --- |
| 隐藏窗口 | 保留 RDP 连接与分身程序；不代表停止图形处理 |
| 观看模式 | 屏蔽从此窗口进入分身的键鼠输入，继续显示画面 |
| 关闭并确认 / 退出 | 注销分身，里面的程序会结束，请先保存工作 |
| 改声音、系统组合键或分辨率 | 通过现有设置重连流程应用 |

连接、设置重连与重试由同一会话状态机管理；等待中的连续设置合并后应用，注销会撤销旧连接与排队启动。连接超时停止本轮操作，已登录后意外断开会提示失败，可检查日志后重新启动；等待上限和排查步骤见[排查手册](docs/troubleshooting.md#连接慢黑屏或看似卡死)。

## 画面与性能

默认选择“控制中心 → 桌面分辨率 → 适应窗口（推荐）”：按窗口可用空间和本机 DPI 请求远端桌面尺寸，避免把完整的 1920×1080 桌面缩成小图。窗口停止调整 300 毫秒后请求更新，不重连；RDP 拒绝请求或两秒内未确认实际尺寸时提示，保留当前连接。实际支持情况仍取决于 Windows/RDP。

拒绝的分辨率请求不计入成功缓存；两秒未确认的请求解除去重，后续窗口尺寸事件可重试相同尺寸，不自动循环重连。

选择 1920×1080 等固定分辨率时，始终按实际远端画面的比例等比显示，剩余空间留黑边。“自适应缩放”控制固定分辨率是否显示完整桌面；关闭时采用 1:1 像素，空间不足可能需要滚动。“保持宽高比”开关已移除，旧字段会被忽略，保存时移除。

原生 RDP 控件由黑色 WinForms 容器管理原点和填充布局，避免调整窗口后残留控件偏移、灰色空区或画面裁切。远端桌面尺寸改变时，即使控件宽高没有改变，也会重新排布原生缩放画面。

首次升级到设置结构 v2 时启用适应窗口，取消旧版自动进入小窗的状态。主动选择的小窗宽度为 750 DIP，普通窗口目标宽度为 1280 DIP；启动恢复和尺寸切换时会缩入所在显示器的工作区。标题栏拖到上边界时保留可点击的区域；换屏、改变 DPI 或从隐藏恢复时重新检查位置。新版中手动选择的固定分辨率与小窗状态会保留。

最大化按钮或托盘“全屏显示”进入所在显示器的全屏；工具栏“还原”回到进入前的窗口大小与位置。全屏与普通窗口共用比例布局、缩放和置顶设置，不再临时改写缩放或自动置顶。全屏、隐藏和最小化期间不会把全屏坐标保存为普通或小窗位置；显示器移除后，还原位置会缩入现有工作区。

全屏工具栏仅在窗口位于前台且可见时显示；鼠标移到顶部可唤出，离开工具栏后闲置六秒收起，固定后保持显示。固定工具栏时停止游标轮询，隐藏、最小化、失焦和关闭也会停止计时器。

本机连接不等于零开销。另一个游戏进程、子会话桌面、RDP 显示与其他串流软件都可能占用资源；隐藏窗口也不是注销。

连接前程序自动尝试共享帧缓冲和硬件解码两项优化。不支持的属性会被跳过，不增加用户开关。日志中的“属性接受”只表示请求被接受，不能证明实际协商启用，更不能推导出固定帧率、零延迟、无损显示或某个内存占用。接口定义见 [IMsRdpExtendedSettings.Property](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpextendedsettings-property)。

低帧率、操作等待与高占用要分别测量，步骤见 [性能排查](docs/performance.md)。当前没有发布覆盖各显卡、Windows 版本与游戏的性能基准。

输入热路径已减少重复处理与逐包托管分配；唤醒合并、单次计时器和串行异步交换复用等待状态，回归测试覆盖挂起读写、完整帧、统一超时和关闭行为。局部分配减少不等于已测得真实游戏延迟、FPS 或整机节电比例。

Framework 接收端复用连接级缓冲、原生完成事件与 OVERLAPPED；挂起 IO 直接等待内核完成事件，省去托管等待路径。租约到期仍取消阻塞读写，排空后由接收线程释放持有输入。

队列输入的回复可满足写入前已提出的状态请求，避免先发一笔重复心跳；输入通知只在队列由空变为非空时发出。CPU 排查分别报告空闲、被动查询、活动心跳与批量输入两端进程的成本，方法见性能说明。

输入交换复用可停用的原生截止计时器，完成后不再留下托管计时器队列的空唤醒；被动查询后直接等待下一条通知。写入和完整回复仍共享 1 秒截止时间，租约与断线释放继续沿用。

主端管道复用一个原生完成等待对象，同步完成直接返回，挂起 IO 在完成线程上接续串行收发，减少完成回调后的重复排队。查询通知仍异步唤醒收发者，租约、逐包确认及关闭释放保持原有约束。

活动授权、心跳和等待共用高精度单调时钟，避免粗粒度毫秒读数造成短余量反复唤醒。已有通知不安排超时，旧计时回调复核当前等待；心跳频率、租约与断线释放继续保留。

## 升级说明

已移除 UU 视角切换、热键、视角锁定、串流修复和程序内自动登录。旧版 Automation 数据保留以避免丢失已有加密数据，但不再参与运行。

主窗口显示后会在后台删除旧版热键代理的自启项，停止当前用户数据目录内的旧代理并删除其程序、请求和心跳文件。清理失败会记入日志，下次启动重试；不会卸载或操作 UU 软件及其服务。分身内启动目标程序仍使用一次性启动代理，不安装自启项或常驻监听。

## 环境与限制

目标运行环境为 Windows 10/11，依赖 Windows 的 RDP ActiveX、Child Session API 和任务计划程序。框架依赖产物需要 .NET 11 Desktop Runtime；自带运行时产物不需要另装它。两种产物均需要支持 x86-64-v2 指令集的处理器（包括 SSE4.2 和 POPCNT），详见 [.NET 11 硬件要求](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-11/runtime#updated-minimum-hardware-requirements)。与 BetterGI 一样以 Windows 10 或更新的 64 位系统为目标，按系统接口实际可用性连接，不另设家庭版限制；具体补丁、策略及驱动组合仍需实际验证。

这些要求适用于当前源码；已发布的旧版本请以对应发行说明为准。

“控制中心 → 相对鼠标（实验性）”默认关闭。开启后在分身会话内启动随连接存活的输入接收端，本机捕获 Raw Input 位移，经当前用户命名管道送入分身；RDP 保持绝对坐标，供普通桌面和菜单操作使用。开关直接启停游戏鼠标，不重连 RDP；未连接时保存到下次连接。启动失败后可关闭再开启重试。

游戏隐藏光标、窗口位于前台且鼠标在画面内时自动捕获；显示菜单、按住 Alt、隐藏窗口、切到观看模式或失去焦点时释放。Ctrl+Alt 可主动释放，再点击画面恢复；按键和点击按原生消息记录，快速操作也不依赖定时轮询恰好采到。原始移动替代捕获期间的 RDP 鼠标移动，避免双重发送。前台未捕获时，光标状态查询仍保留 250ms 最小间隔；每次请求后，同一个计时器安排约 32ms 后再检查一次已有回复，以便较快恢复捕获。若回复尚未到达，则等待下一次周期检查；本地输入窗口缺失时不查询远端状态；捕获期间保留 32ms 检查及活动租约。后台撤权并释放输入后，通道阻塞等待新请求或管道关闭；活动输入超时或断线仍释放并退出。接收端启动失败及时报告原始原因，不等待无望完成的握手。不安装驱动或自启项。后端使用 `SendInput`，具体游戏的 Raw Input 兼容性仍需实测。排查与证据见 [鼠标转视角](docs/troubleshooting.md#鼠标转视角)。

诊断面板保留原版的 Child Session API、TermService、RDP 开关、ServiceDll、服务键、疑似启动项与系统文件检查。Windows Hello 只在全部检查项里展示原始值，不判故障、不修改。已删除额外的家庭版、凭据猜测与 RDP 安全参数重设。疑似 RDP 启动项仅供人工核查，程序不会依据关键词删除计划任务或自启项。打开或激活面板只读现有系统文件证据；点击现有“重新检测”才请求系统文件完整性校验，系统文件只检测，不由程序替换或修复；如需修复，请在管理员终端运行 `sfc /scannow` 后重新检测。部分检查是程序的启发式判断，不等于 Windows 官方前置条件。其他修复可能改注册表或服务；具体范围见 [诊断与修复边界](docs/auto-repair-feasibility.md)。

新的重检会取消旧校验的排队等待；取得 SFC 执行权后再次检查任务是否过期。已经启动的 SFC 按原有超时策略收尾，过期结果不能覆盖新一轮状态。

快速失焦后恢复控制、或已过期租约重新续期时，先确认远端释放旧按键／按钮，再发送新授权下的输入，避免撤权被合并通知吞掉。正常活动续租不会释放仍按住的输入。实现与 TLA+ 检查见 [撤权模型](docs/formal/README.md)。

## 从源码构建

在 Windows 上安装 `global.json` 指定的 .NET SDK。SDK 的编译器使用系统 .NET Framework 程序集生成兼容 Framework 的嵌入式代理；未修改的代理不重新编译，相同输入生成相同产物。

```powershell
git clone https://github.com/crazysmile-PhD/DesktopTwin.git
cd DesktopTwin
dotnet restore DesktopTwin.sln --locked-mode
dotnet build DesktopTwin.sln -c Release -warnaserror
dotnet test DesktopTwin.sln -c Release --no-build
```

框架依赖发布示例：

```powershell
dotnet publish src/DesktopTwin/DesktopTwin.csproj -c Release -r win-x64 --self-contained false -o publish
```

`publish\DesktopTwin.exe` 依赖同目录发布文件与目标机运行时。发布流程中的单文件/自带运行时选项见 [.github/workflows/build.yml](.github/workflows/build.yml)。源码 `main` 的修复不代表已存在对应版本的 Release 包。

自带运行时单文件关闭程序集压缩，优先减少启动时解压工作，代价是 exe 更大；本地打包与 CI 使用相同设置。具体启动收益需在同一机器测量。日志中的“性能计时”区分应用首帧、连接及注销阶段，详见[性能排查](docs/performance.md)。

## 设置、日志与文档

设置位于 `%AppData%\DesktopTwin\settings.json`，日志位于 `%AppData%\DesktopTwin\logs\`。旧版可能在设置的 Automation 字段中留下 DPAPI 加密数据；本版本保留该字段，但不会解密或使用其中的凭据。

界面内置简体中文，可放置同目录、同基础文件名的 `.lng` 文件替换译文，详见 [本地化说明](Localization/README.md)。

- [排查手册](docs/troubleshooting.md)：连接、凭据、黑屏、升级与反馈信息。
- [性能排查](docs/performance.md)：区分帧率、等待与资源占用。
- [本地交互桥接](docs/local-control.md)：显式启用受限 API，在实际分身中验证缩放、焦点与游戏输入。
- [架构](docs/architecture.md)：线程、操作边界和等待预算。
- [参与开发](CONTRIBUTING.md)：构建、测试和人工验证范围。
- [质量门禁](docs/quality-gates.md)：静态分析、架构依赖、覆盖率及剩余债务。
- [变更记录](CHANGELOG.md)：历史版本；当前行为以本说明及代码为准。
