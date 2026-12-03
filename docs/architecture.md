# 架构与操作边界

本文对应当前源码行为。Windows 或第三方程序的行为以接口定义和运行证据确认，不从注释推导性能保证。

## 组件

| 组件 | 职责 |
| --- | --- |
| `MainWindow` / `MainWindowViewModel` | 显示、命令、用户提示和服务组装 |
| `WpfDesktopSessionView` / `RdpSessionClient` | 将具体窗口与原生控件适配到 UI 无关的会话端口 |
| `DesktopSessionHost` | 延迟创建一个视窗，配置初值、转发事件并负责关闭前解除订阅 |
| `TrayIconController` | 托盘菜单与具体窗口的呈现交互，属于 View 层 |
| `ChildSessionService` | 通过注入的依赖编排启动、注销、程序启动与状态发布 |
| `SessionConnection` | 唯一的连接阶段、重连合并、重试预算和截止时间所有者 |
| `IChildSessionPlatform` / `WindowsChildSessionPlatform` | Windows 会话、服务状态读取与程序启动操作的边界和生产适配器 |
| `ISessionDispatcher` / `WpfSessionDispatcher` | 将状态转换及控件命令串行调度到宿主 UI 线程 |
| `RdpActiveXHost` | MsRdpClient10 COM 配置、连接/断开命令及原生回调 |
| `DesktopViewport` | 按桌面分辨率在可用区域内等比居中安排原生 RDP 宿主，窗口与全屏共用布局 |
| `ChildSessionProcessLauncher` / `SessionLaunchWorker` | 临时任务只引导独立启动代理进入指定会话；清理后授权启动并核对回执 |
| `ChildSessionEnvironmentCheck` / `EnvironmentFixer` | 诊断采集与显式系统修复 |
| `AsyncSnapshotRefresh<T>` | 合并界面的异步采集请求，丢弃过期/关闭后的结果 |
| `SettingsService` | 发布不可变设置快照；事务更新、合并保存与同步冲刷，磁盘锁不阻塞普通更新 |
| `AppSettingsNormalizer` | 无 IO 的设置修复与版本迁移；SettingsService 负责存储和延迟写入，原有 JSON 字段名保持兼容 |
| `DiagnosticIssueHistory` | 独立维护诊断历史与已解决证据；DiagnosticsWindow 负责渲染 |

App 提供视窗工厂并保留具体 MainWindow 引用。会话服务只使用 `IDesktopSessionView`、`IRdpSessionClient`，不创建或引用具体窗口和 ActiveX 控件。视窗配置失败会关闭部分创建的视窗，重试时重新创建；关闭前先解除事件订阅。

架构测试禁止任何服务依赖具体窗口，没有豁免名单；契约和 DesktopSessionHost 也不能依赖 WPF 或 Interop。会话编排、连接状态机和注销观察不依赖 WPF、Interop 或注册表。App 显式注入 Windows 平台适配器、UI 调度器和 `TimeProvider`。会话端口不暴露环境诊断或修复动作；检查与修复只由诊断面板请求。ViewModel 通过幂等 `Dispose` 释放资源；WPF 窗口在关闭时调用。发布门禁见 [质量门禁](quality-gates.md)。

## 画面布局

`DesktopViewport` 根据 `DesktopAspectRatio` 测量并安排 `WindowsFormsHost` 的实际矩形，不使用视觉变换缩放原生 HWND。窗口贴边、调整尺寸、隐藏恢复及分辨率变更均由 WPF 布局重新计算；多余空间露出父容器的黑色背景，不再改写系统分屏给出的外层窗口尺寸。比例固定跟随分身分辨率，旧版 `KeepAspectRatio` 设置不再参与运行。

`WindowsFormsHost` 安排 `RdpControlContainer`，由容器的 Dock 布局保持 ActiveX 的原点与填充尺寸，容器负责释放其子控件。直接承载 ActiveX 时，控件自行改变原生尺寸后，WPF 相同的布局约束可能不会再覆盖该尺寸；对应实现见 [.NET WPF 的 ArrangeOverride](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/WindowsFormsIntegration/System/Windows/Integration/WindowsFormsHost.cs)。新回归测试覆盖纵向/横向比例往返和控件自行偏移；远端分辨率变化与登录完成也会排队刷新原生缩放，即使属性值或宿主矩形没变。

默认的 `AutomaticDesktopSize` 根据内容区物理像素和本机 DPI 计算 `RdpDisplaySettings`，初次连接即使用该尺寸；联机变化通过 300 毫秒合并的 `UpdateSessionDisplaySettings` 请求处理，不触发设置重连。日志区分请求接受和 `OnRemoteDesktopSizeChange` 确认；界面始终按回报的实际尺寸显示，拒绝或两秒内未确认时提示一次。不会因为尺寸更新失败自动断开或注销。接口依据为微软的 [UpdateSessionDisplaySettings](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/legacy/mt703457(v=vs.85)) 和 [缩放属性](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpextendedsettings-property)。

`RdpDisplayRequestController` 只缓存原生调用接受的请求。相同请求在两秒确认窗口内合并；确认缺失后允许后续窗口事件重试，已经确认且实际尺寸未变时继续去重。COM 失败会清除缓存，连接开始和登录完成时重置。时间由 `TimeProvider` 注入，回归测试不连接真实子会话。

固定分辨率继续使用 `SmartSizing` 控制等比重采样或 1:1 显示。`WindowPlacement` 在物理像素坐标中处理工作区边界，允许其他显示器合法的负坐标。启动先恢复已有位置，再约束整个窗口；`WM_MOVING` 在拖动矩形生效前保留完整标题栏，显示器/DPI 改变与隐藏恢复也会检查位置。

全屏只管理窗口边框、显示器边界与工具栏。进入前保存物理像素坐标及尺寸约束，进入后通过原生窗口定位使用显示器完整边界；还原时共用 `WindowPlacement` 的工作区约束。窗口位置、显示器和 DPI 事件合并后重新定位，不把显示器原点直接除以当前 DPI。普通与小窗的位置保存、延迟调整在全屏的不可调整大小状态下暂停，防止全屏坐标污染持久设置。

窗口与全屏均由 `DesktopViewport` 安排画面；全屏不再维护第二套缩放、居中与分辨率警告分支。自适应桌面尺寸继续走既有合并请求，固定尺寸遵守当前 SmartSizing；全屏期间的新选择在还原后继续生效。Topmost 只使用现有用户设置绑定，不随全屏、登录或激活事件自动改写。

工具栏只在可见、未最小化且处于活动状态时打开；固定时停止游标检查。未固定的前台全屏保留 180ms 的原生游标热区检查，因为画面由独立 HWND 承载；工具栏悬停通过鼠标事件暂停六秒收起计时器。隐藏、失焦、最小化与关闭停止相关计时器，关闭时解除回调。未连接的原生窗口探针验证正常与小窗的全屏往返、现有显示器边界、隐藏、最小化、最大化入口及偏好保留；多显示器混合 DPI 和真实 RDP 渲染仍须在对应环境实测。

设计参考 [Cockburn、Karlson、Bederson 的综述](https://www.csse.canterbury.ac.nz/andrew.cockburn/papers/fc.pdf) 对全局视图与细节导航的取舍，以及 [Windows 多显示器定位说明](https://learn.microsoft.com/en-us/windows/win32/gdi/positioning-objects-on-multiple-display-monitors)。适应窗口默认和合并等待是本项目的实现选择。

布局测试覆盖半屏、宽屏、自定义比例、负坐标恢复、缩入工作区、DPI 换算、拖动约束、隐藏恢复和未连接 ActiveX 的实际 HWND 边界；已连接 Child Session 的动态分辨率协商、渲染与游戏鼠标仍需单独验证。

## 连接

`StartAsync` 经注入的调度器进入宿主线程，同一启动代际内共用未完成的启动任务。请求先校验代际，再决定是否共用；启动任务引用只在该线程写入，不再另建后台清理任务和配套锁。已有且实际活动的连接直接返回；启动不采集环境诊断，不缓存预检，也不自动修改服务、Hello 或 RDP 安全参数。

诊断范围固定为 [BetterGI 原版清单](bgi-diagnostics-baseline.md)：`Collect` 返回当前问题，`CollectAll` 另列未触发项与只读的 Hello 配置。连接失败只报告错误并提示诊断入口，不自动弹出诊断面板。计划任务、启动项和 sfc 检查均由用户主动请求。残留临时任务的后台清扫推迟到主窗口首帧之后。

连接配置的目标固定为 `127.0.0.1`，并设置 `ConnectToChildSession`。本机图形优化由 `RdpLocalGraphicsOptions` 在连接前分别尝试；失败不会阻断必要设置。控件返回成功不等于图形路径已协商成功。

实验性相对鼠标由 `SessionSettings.RelativeMouseMode` 保存，默认关闭，由独立的会话内接收端处理。原生 RDP 始终保持绝对坐标；`RdpAbsoluteMouseOptions` 在连接前尽力将两项原生相对模式属性复位为 false，不再尝试启用或在登录后重新启用原生相对模式。不支持的可选属性不阻断普通连接，程序错误不静默吞掉。

鼠标开关直接发布状态，`RelativeInputController` 据此启动或关闭接收端，不创建视窗、不触发 RDP 设置重连。关闭后重新开启可重试失败的接收端。就绪通知只来自接收端握手；原生属性接受与模式回调不作为游戏输入成功证据。普通键鼠仍由 RDP 处理，捕获时的 Raw Input、光标限制及会话内 `SendInput` 由下文的输入通道负责。[RelativeMouseMode](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpclientadvancedsettings6-relativemousemode)、[扩展属性](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpextendedsettings-property)。

`SessionConnection` 的阶段只有空闲、等待断开、等待会话释放、连接中、重试退避。连接操作持有一个完成信号和一个当前计时器。首次连接错误最多重试一次，退避 4 秒；设置重连错误最多重试三次，退避 2/4/8 秒。断开观察与登录等待各自最多 60 秒，会话释放最多 10 秒；超时直接结束该操作，不启动新一轮重试。这些阶段预算不是整次操作的总耗时保证。

重连先发出断开，随后每 200ms 检查控件状态与会话活动状态，条件满足立即连接。等待期间连续修改设置只合并意图，实际连接时读取最新尺寸和配置；已经进入连接的修改会取消当前尝试并重新应用。程序不解密或提交登录凭据；Windows 显示凭据框时由用户输入。

每次阶段转换都会处置旧计时器并推进回调版本，已排入 UI 队列的旧回调也不能影响新操作。退避不沿用上一轮连接的截止时间，下一轮登录重新计时；回调缺失不再依赖 500ms 状态采样来判断超时。时间通过 [.NET TimeProvider](https://learn.microsoft.com/en-us/dotnet/standard/datetime/timeprovider-overview) 注入，测试推进虚拟时间，不创建 WPF Dispatcher、不等待真实退避，也不反射修改私有状态。

ActiveX 的 [EnableAutoReconnect](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpclientadvancedsettings2-enableautoreconnect) 默认开启；连接前显式关闭，并在 [OnAutoReconnecting](https://learn.microsoft.com/en-us/windows/win32/termserv/-imstscaxevents--onautoreconnecting) 返回停止，防止原生重试绕过统一预算。已登录连接意外断开时发布失败，由用户重新启动。未连接原生冒烟检查会读回该属性；替身测试不证明真实子会话释放和再连接已在所有 Windows 版本验证。

启动入口在已有连接时同时参考 ActiveX 连接状态和 WTS 会话活动状态。

## 取消与注销

`StartGeneration` 使过期的启动请求与排队程序启动无法进入新操作；连接计时器版本隔离旧回调。注销/释放还取消捕获的会话生命周期 token，撤销排队的程序启动而不等待正在执行的外部 COM 收尾。

注销先校验会话号、撤销旧意图，不等待程序启动占用的 COM 信号量。重复请求共用同一次注销。`SessionLogoffOperation` 区分请求接受与实际完成：WTS 注销使用 `wait: false`，请求接受和后续完成观察各有 15 秒上限；窗口关闭及托盘退出只等待请求接受。请求超时表示结果未知，原始调用返回前不重复注销或重新连接；即使请求迟到后被接受，也要等旧会话消失或被替换后才能重新连接或启动程序。退出期间仍阻止重新连接，释放资源时不重复下发已接受的注销。进程退出不证明 Windows 已完成清理；超时也只表示程序未确认完成。接口语义见 [WTSLogoffSession](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtslogoffsession)。

取消是协作式的。已经进入系统或外部 COM 的调用不一定能被 token 中止；代码不会把“调用方不再等待”当成“底层操作已经结束”。非正常关闭入口的 Dispose 兜底至多等待两秒，若请求仍在途则不重复下发；它不等待 Windows 清理完成。

退出时给临时启动任务清理 10 秒等待期限；超时会提示重试并保持应用打开，后续请求继续等待同一次清理。只有清理完成才能正常退出。Windows 或进程强制退出时无法保证 COM 收尾完成，临时任务仍有过期删除和下次启动清扫作为兜底。

关闭窗口和停用 Child Sessions 前捕获会话号及启动代次，确认后再次核对；会话被替换或代次改变时取消操作，不能把旧确认用于新会话。无会话时退出也先撤销未完成的连接意图；停用功能前再检查是否出现新会话或正在连接的请求。底层注销调用仍独立核对目标会话号。

## 设置与启动确认

设置文件损坏、读取失败或来自较新版本时保留原文件，提示用户修复或升级并重新启动；本次运行中的设置更改不写回。处理方式参考 [VS Code 对无效设置的处理](https://code.visualstudio.com/docs/configure/settings)。管理员启动确认绑定当时显示的路径、参数、权限和会话代次；确认期间目标改变则取消本次启动或授权，不把旧确认用于新目标。

普通设置合并后异步保存；写入失败时界面持续显示文件路径和错误，下次修改设置或退出时重新尝试。正常退出在注销会话之前等待待保存的快照，失败时由用户选择返回或不保存退出；等待超时则保持窗口打开，后续退出复用仍在执行的写入。系统强制终止或断电仍可能中断保存。

影响远程桌面服务的修复检查已登录的非控制台会话，包括断开连接但仍处于登录状态的会话；等待用户自行注销后再重试。状态含义见 [WTS_CONNECTSTATE_CLASS](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/ne-wtsapi32-wts_connectstate_class)。

## 后台工作与状态

游戏鼠标的手势与按钮在 `WindowsFormsHost` 的 `IMessageFilter` 阶段观察，范围限定为 RDP 原生窗口及其子窗口。ActiveX 的预处理可能先于选中输入 HWND 的窗口过程处理消息，因此仅给该 HWND 加窗口过程监听不足以覆盖点击；释放后过滤器仍保留，断开和替换窗口时移除。该顺序见 [WPF/WinForms 消息互操作](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/windows-forms-and-wpf-interoperability-input-architecture)。

游戏相对输入由 `RelativeInputController` 持有：前台、控制模式、画面内指针和远端隐藏光标共同决定捕获。捕获期间对子窗口原生输入进行替换，只发送 Raw Input 位移；普通坐标继续由 RDP 处理。Raw Input 的注册仅有一个进程内所有者，退出捕获时有条件恢复原注册；失焦释放自己的 ClipCursor，不覆盖其他应用取得的限制。

控制器订阅现有会话状态与窗口激活/可见性事件。`RelativeInputActivity` 将实际捕获与被动发现分开：功能启用、已登录、接收端就绪且视窗位于前台控制状态时，未捕获最多每 250ms 请求一次状态，不授权输入；请求后由同一个计时器在 32ms 再检查一次快照，其余时间等待原有查询截止。回复不追加 Dispatcher 任务；若提前检查时回复尚未到达，不额外循环。本地输入窗口缺失时不查询远端状态、不授权输入，仅保留低频本地恢复检查，且不重置发现截止时间。实际捕获或显式测试接口持有按键时使用 32ms 检查和续租。停用、隐藏、最小化、失焦、观看模式与启动等待均停止计时器并撤权。子会话身份复用服务的采样结果，不再随捕获检查重复查询 WTS。

`RelativeInputSession` 持有一个当前用户、同提升级别的管道，核对接收端 PID、路径、用户和会话。接收端为嵌入的 Framework 小程序，通过既有临时任务/启动代理进入会话；先查验任务删除再创建接收端。无窗口创建回执只证明进程创建，随后必须完成接收端自己的握手。启动与握手并行观察，启动失败即保留原始原因并取消、收尾管道等待；握手完成只发送一次未授权状态，创建核验结束前不授权输入。启动预算或调用方取消后关闭管道并停止等待，仍在系统内运行的启动任务由启动器继续追踪清理；取消等待不等于强制结束系统调用。主 UI 的授权 250ms 过期；接收端活动心跳 1500ms 超时即关闭并释放输入。队列有界，仅合并相邻移动，按钮和按键保持顺序，过载断开而不静默丢弃释放。

UI 的连续采样只续租，授权改变才唤醒通道，不重复排队 Reset。`RequestStatus` 合并一次被动刷新，使用现有未授权心跳取回光标状态，完成后不安排周期交换；它不能授予租约。后台撤权并释放输入后，主端阻塞等新授权/请求，接收端停止看门狗并阻塞等管道数据或 EOF。实际授权期间每 50ms 交换状态，已有输入交换会延后重复心跳。活动阶段使用一个单次看门狗，收到输入只更新截止时间；续租与到期关闭在同一锁中判定，旧回调不能在续租完成后关闭管道。收发仍只有一个串行所有者，复用编解码缓冲和一次性超时来源；保留逐笔确认与既有 36-byte 协议，没有增加双向后台循环或批次协议。

输入队列使用固定 128 槽环形缓冲，只合并末尾相邻移动；满队列仍可合并末尾移动，数值越界和无法入队仍报告失败。清空只重置索引，因为数据包仅含值字段。`InputPacket` 在构造和线缆解码边界校验，队列、编码及租约处理不再重复校验同一不可变值。

撤权在队列短锁内同时清空旧输入并推进独立代次；重新授权与通知合并都不能清掉这项释放义务。已过期租约重新续期也推进代次，正常活动续租不推进。`RelativeInputPump` 捕获待释放的代次，发送未授权心跳并等待完整回复后，只确认该次捕获值；等待中又发生的撤权须再次释放。新输入按已确认代次出队，写入前再次核对；旧代次的到期清理不能删除新代次输入。已进入 IO 的旧包仍可能完成，随后必须先释放，才处理新代次输入。线缆协议、单一 IO 所有者和原有期限保持不变。模型边界与复现命令见 [TLA+ 撤权验证](formal/README.md)。

`RelativeInputPump` 负责同一串行收发循环的调度，连接创建、对端核验、失败报告与资源收尾仍由会话持有。每轮先清除一个遗留通知，再检查队列、授权和状态请求；发布者先更新这些持久状态再通知，因此竞态中的新工作可由状态检查或后续通知接续。只有队列由空变为非空时发送输入通知，尾部移动合并及向非空队列追加不重复通知。

授权改变仍先交换心跳。授权心跳完成前不将输入出队；等待期间撤权后又续租，也不能恢复已清除的旧输入，新授权下入队的输入仍可发送。已经授权且有输入时，输入回复取代该轮状态／到期心跳；每笔输入写入前消费已提出的状态请求，该次写入后到来的请求保留到下一轮。处理完输入直接等通知或原活动期限，不强制再跑一轮空状态检查；写入期间的新请求、队列空转非空、撤权和关闭均会留下通知。输入前仍逐笔复核短授权，授予心跳等待期间被撤权会丢弃未发送输入并撤权；取消在阻塞前再次复核。活动检查 50ms、本地授权 250ms、接收端租约 1500ms 继续沿用。

唤醒通知与输入队列分开：`InputWakeSignal` 只有一个读取者，使用容量 1 的 Channel 合并重复通知，已入队的输入仍由原来的 128 槽队列保序保存。重复状态请求只在标志从 0 变为 1 时唤醒，满通知缓冲不会以异常去重。一个复用的单次计时器取代每次等待创建的超时任务；活动循环按距上次交换的剩余时间重新设置它，撤权后停用。旧计时器回调即使已排队，也只提供一次通知，循环仍复核租约与交换截止时间。通知不允许在生产者线程同步执行后续 IO。

通知读取不另建逐次取消注册；关闭先取消 IO，再显式唤醒唯一读取者，循环醒来先检查停止标志。`Completion` 表示收发循环已结束，资源在其后释放。`RelativeInputTransport.ExchangeAsync` 返回只消费一次的 ValueTask，并使用运行时的池化异步方法构建器；同步完成与实际挂起都保留写入、完整回复、身份检查的串行顺序。写入和全部分段读取共享一个 1 秒截止时间，取消或超时后不续用通道。编解码仍使用 BCL 完整帧读取，不新增并行 IO 循环。

主端和 Framework 接收端共用小端固定帧编解码：请求 9 字节、状态 36 字节、握手 12 字节，协议版本仍为 1。接收端在复用缓冲中完整读取一帧，分段读取和 EOF 都显式处理；删除中间内存流、BinaryReader/BinaryWriter 包装及逐字段读取。主端直接等待传输并发布状态，不再为每次交换包一层异步方法。

`InputWakeSignal` 持有同一 TimeProvider 的单调时间和复用计时器；授权发布者与收发循环从这里读取毫秒数，避免不同精度／起点造成心跳余量反复检查或授权期限错位。名义心跳间隔仍为 50 ms，UI 授权仍为 250 ms，接收端仍使用 1500 ms 看门狗。已有通知直接消费，生产者通知停用旧超时；计时回调在锁内检查当前截止，旧回调不唤醒空闲或提前完成较新的等待。单读者 ValueTask 源合并通知；生产者完成等待时仍异步排队，计时到期则直接在现有托管计时器工作线程上接续收发，省去 Channel 的第二次排队。结果消费一次后才能复用；发布结果前结束旧计时状态，允许续体内重新等待或释放。

主端握手仍使用 BCL 管道；首次交换后，`RelativeInputTransport` 为已连接的异步管道创建 `InputPipeStream`，其他 Stream 继续沿用既有路径。适配器借用调用者的 SafePipeHandle 引用，固定钉住传输者自有的请求／回复数组，复用一块 OVERLAPPED、一个完成事件和一个 Windows 线程池等待对象。事件句柄低位抑制该操作的 IOCP 通知，避免在原有完成回调之后再排队续体；同步完成直接返回，挂起操作注册该完成事件并返回只消费一次的 ValueTask。原生等待回调完成状态后直接接续串行循环，输入通知仍禁止在生产者线程运行 IO。传输层仅把任意外部线程交接到托管线程池；事件式 IO 不能由随后退出的短生命周期线程发起。托管池线程和原生完成回调内直接继续，正常查询不逐次交接。

每连接只为永久的传输取消令牌注册一次取消动作。停止／超时取消当前原生 IO，完成事件排空后才能复用或释放 OVERLAPPED 与钉住缓冲；尚未消费的结果也禁止下一次 IO。关闭可与完成竞态，只有一次完成者发布结果。原生回调在接续调用者之前解除等待关联，允许续体内关闭自身；它在发布结果后不再访问旧操作的原生存储。适配器释放等待、上下文、缓冲和借用引用，原管道仍由会话持有。会话收发循环退出时先释放适配器的借用引用，再关闭原管道；即使上层尚未显式 Dispose，会话失败也立即向对端呈现 EOF。相关依据：[IOCP 低位约定](https://learn.microsoft.com/en-us/windows/win32/api/ioapiset/nf-ioapiset-getqueuedcompletionstatus)、[SetThreadpoolWait](https://learn.microsoft.com/en-us/windows/win32/api/threadpoolapiset/nf-threadpoolapiset-setthreadpoolwait) 与 [等待回调排空](https://learn.microsoft.com/en-us/windows/win32/api/threadpoolapiset/nf-threadpoolapiset-waitforthreadpoolwaitcallbacks)。

`InputExchangeDeadline` 每连接持有一个 Windows 线程池单次计时器和一个链接的取消来源。交换开始时记录单调截止时间，完成后以空 due time 停止安排回调，避免反复停用托管计时器后残留的计时器队列空唤醒。已排队的旧回调仍在锁内复核当前期限；真正到期先标记永久失效，再取消 IO，不能跨到下次交换。弱引用上下文允许空闲所有者回收；另一个复用的强引用句柄只在计时期间保留所有者，防止 GC 回收尚未完成的异步取消链。完成、到期和处置都在同一把锁内解除强引用，不增加逐交换分配。SafeHandle 依次停用、排空、关闭计时器并释放两个上下文句柄。回调在执行取消前解除与原生计时器的关联，防止 IO 内联完成并释放计时器时等待自身；这时上下文已读入强局部变量，后续只检查受锁保护的所有者状态。相关契约见 [SetThreadpoolTimer](https://learn.microsoft.com/en-us/windows/win32/api/threadpoolapiset/nf-threadpoolapiset-setthreadpooltimer)、[回调排空](https://learn.microsoft.com/en-us/windows/win32/api/threadpoolapiset/nf-threadpoolapiset-waitforthreadpooltimercallbacks) 与 [解除回调关联](https://learn.microsoft.com/en-us/windows/win32/api/threadpoolapiset/nf-threadpoolapiset-disassociatecurrentthreadfromcallback)。

Framework 接收端的 `ReceiverPipeStream` 继续使用 overlapped 管道，由原来的单个接收线程串行读写；每连接固定两个已钉住的缓冲、一个完成事件和一块 OVERLAPPED 存储，握手复用状态缓冲的前 12 字节。事件句柄低位按 Win32 契约设置，抑制该句柄上的 IOCP 通知，直接等待内核完成；不再进入 Framework 的逐次 APM 结果、等待对象及完成回调路径。读写只能使用自有缓冲，分段读与短写按实际字节数推进。

接收端专用 IO 线程用 `WaitForSingleObject(INFINITE)` 等待尚未完成的操作，同步完成直接取结果；不经过完成事件的托管 `WaitOne` 或同步上下文等待回调。事件原始句柄只在连接时读取一次，并由原事件对象持有；取消仍调用 CancelIoEx 并关闭管道，释放存储前继续等待当前操作排空。该线程只处理协议与原生输入，不承担窗口或 COM 消息分发；此等待方式不用于 UI 线程。依据：[原生单对象等待](https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-waitforsingleobject) 与 [overlapped 完成结果](https://learn.microsoft.com/en-us/windows/win32/api/ioapiset/nf-ioapiset-getoverlappedresult)。

ReadFile／WriteFile 在开始操作时会复位 OVERLAPPED 的完成事件，因此接收端不再额外调用 ResetEvent；仍保留手动复位事件、串行操作和取消排空。真实管道回归先完成一次读取，再验证下一次读取不会消费旧完成状态。依据：[OVERLAPPED 的 hEvent 契约](https://learn.microsoft.com/en-us/windows/win32/api/minwinbase/ns-minwinbase-overlapped)。

取消与提交共用一把短锁，停止标志先阻止新 IO；`CancelIoEx` 请求取消并关闭端点后，接收线程仍等到挂起操作的完成事件，`Dispose` 等到该操作退出后才解除钉住并释放事件／OVERLAPPED。`ReceiverLoop` 独占 `InputLease`，在 EOF、非法包、显式关闭、读写超时的 finally 中释放输入，看门狗只取消 IO。单次看门狗保留启动等待和 1500ms 活动期限；更新活动期限不重复重启计时器，未授权时只在首次请求或撤权时停用，不重复写入相同期限。

原生依据：[完成事件的低位与 IOCP 通知](https://learn.microsoft.com/en-us/windows/win32/api/ioapiset/nf-ioapiset-getqueuedcompletionstatus)、[CancelIoEx 的取消／排空契约](https://learn.microsoft.com/en-us/windows/win32/api/ioapiset/nf-ioapiset-cancelioex)、[GetOverlappedResult 与完成事件](https://learn.microsoft.com/en-us/windows/win32/api/ioapiset/nf-ioapiset-getoverlappedresult)。

`RelativeInputStatus` 是只读值快照，短锁保护发布和读取，复用线缆缓冲不会改写读者已持有的状态。本地 `Sequence` 每个完整有效回复递增，不上协议；字段相同的新回复仍可与旧快照区分。原生输入由单个接收线程拥有一个 INPUT 数组，每次复用前完整清零 union，再写入鼠标、键盘或滚轮字段；结构大小只计算一次。未授权状态重复查询不再反复停用已停用的看门狗。

此通道不创建自启项、不安装驱动，也没有任意程序或脚本命令。`InputLease` 在撤销、断线与退出时释放已注入的键/按钮；菜单释放指针按钮而保留诊断端按住的 Alt。API 测试的位移和键可进入同一会话内通道；硬件捕获仍须额外实测。实现参考 [RDPRelativeInput](https://github.com/TKMAX777/RDPRelativeInput)、[Moonlight](https://github.com/moonlight-stream/moonlight-qt/tree/master/app/streaming/input) 与 [GamingAnywhere 5.1.5](https://chuang.zoolab.org/pubs/pdf/2013mmsys.pdf)，以 C# 独立实现；没有引入其二进制或驱动。

显式传入 `--control-pipe` 时，`App` 持有本地测试桥接并在关闭时取消它。`Diagnostics.LocalControlBridge` 只负责当前用户 ACL、请求边界与协议；`View.DesktopControlTarget` 在 Dispatcher 上调用既有命令、读取状态和核对前台/输入焦点，`Interop.DiagnosticInput` 提供有限的原生输入。普通启动没有监听器。协议与实际验证边界见[本地交互测试桥接](local-control.md)。

- RDP 连接/断线回调和窗口操作刷新状态，只有快照变化时触发 `StateChanged`。全屏窗口在登录完成前不强制置顶，避免依赖窗口枚举或跨进程凭据操作；断开、会话释放与注销的有界观察保留。
- 诊断在打开、激活、手动重检和后台完整性校验完成时采集；复制及反馈优先复用已显示的问题列表，剩余采集也在后台执行。没有每两秒完整重扫。
- 系统文件只检测；需要修复时由用户手动运行 Windows 的 `sfc /scannow`。后台 SFC 校验持有独立取消来源，新重检取消旧请求的异步闸门等待；取得执行权后再次检查代际。取消不终止已经运行的校验，旧结果不能改写新代际的缓存或运行标记。
- 计划任务扫描保留 30 秒缓存；一次全量诊断复用同一持久化扫描结果。关键词匹配只供人工核查，修复流程不会删除命中的任务或自启项。普通读取不会启动文件完整性校验，显式重检才请求后台校验；过期、读取失败和未验证结果不能作为正常证据。
- 目标程序启动的任务计划程序 COM 调用放到后台。启动排队受会话 token 取消，下发前复查会话身份；请求直接传递路径、参数和目录，不强制冲刷无关的 DesktopTwin 设置文件。
- `PerformanceTrace` 使用单调时钟记录阶段耗时；App 创建至首帧不包含此前的单文件解压、运行时加载或 UAC 等待。自带运行时单文件不启用程序集压缩，避免每次加载时的解压工作；它仍可能释放本机库，不等于完全无解包。

启动代理源码位于 `src/SessionLaunchWorker/`，由固定 SDK 的编译器引用系统 Framework 程序集生成独立 `DesktopTwin.LaunchWorker.exe` 并嵌入主程序。两个代理分别按输入增量编译并启用确定性输出。代理只接受一次性 `--launch-worker` 请求，完成或断开后退出，没有热键、心跳、文件监视或常驻模式。

升级清理 `LegacyUuAgentCleanup` 在首帧后运行，删除旧热键代理自启项及固定名称的遗留文件。停止进程前核对完整路径，只处理当前用户数据目录中的 `DesktopTwin.Agent.exe` 或其 `.old` 文件，保留一次性启动代理和其他路径的同名进程。旧版任务前缀仍仅用于清扫历史任务。

程序启动采用如下顺序，不再延迟 45 秒清理：

1. 临时任务只启动独立的 `DesktopTwin.LaunchWorker.exe --launch-worker`。启动代理进入目标会话并连接本地命名管道，主端核对代理的进程路径、会话和用户身份。
2. 主端删除临时任务，再通过 `GetTask` 确认任务不存在。删除失败在本次操作内有限重试；读取异常不能作为“不存在”的证据。只有确认删除后，才向代理发送目标程序路径和参数。
3. 目标由会话内代理直接创建，使用 `Process.Start` 返回的实际进程身份。代理在同一桌面观察可见窗口并用有超时的 `WM_NULL` 确认窗口线程能响应；主端再核对 PID、启动时间、路径和会话。只有这些证据齐全，界面和日志才报告成功。
4. 确认最多观察 30 秒，但证据到达即完成，不固定等待。启动前退出、无可见窗口或窗口无响应都不能报告成功。单实例转交、启动器派生其他程序、托盘/控制台程序可能无法按此条件确认；提示会说明未确认，已经创建的目标不会被当作“没有启动”而自动重试。窗口可响应也不等于游戏资源或业务功能全部加载完成。
5. 注册调用即使抛异常，也仍承担清理义务，防止“Windows 已注册但响应丢失”。取消不取消清理；正常退出停止接收新启动，等待在途操作收尾并重试本次未完成的清理。清理失败会阻止目标启动并报错，不能伪报成功或静默留给下次启动。

为覆盖强制终止发生在注册与删除之间的窗口，任务定义还包含一个禁用的时间触发器（不执行目标），两分钟后到期，`DeleteExpiredTaskAfter=PT0S` 由 Windows 调度服务回收，与 DesktopTwin 是否再次启动无关。这是崩溃恢复措施，正常路径在目标启动前就已查验任务不存在；系统到期回收的执行时刻由 Windows 决定，不承诺恰好两分钟删除。Windows 停机、服务失效或权限被撤销时，应用无法保证当场完成外部资源删除。启动清扫只保留作旧版任务迁移，且仅匹配两种任务前缀加 GUID，避开本次在途任务。

设计依据与验证见 [启动确认与清理](session-launch.md)。
