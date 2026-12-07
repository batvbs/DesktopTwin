# 架构说明

## 一句话

DesktopTwin 是「Windows RDP 子会话」的一层薄封装：**系统提供能力，本程序负责编排与呈现**。

## 分层

```
View (WPF)              MainWindow / Dialogs / Behaviors
   │  绑定 + 命令
ViewModel               MainWindowViewModel（状态映射、命令、通知）
   │  调用
Services                ChildSessionService      会话生命周期与状态机
                        ChildSessionProcessLauncher  跨会话启动进程
                        ChildSessionEnvironmentCheck 只读环境预检
                        StartupSnoozeService        启动项隔离与按日志恢复
                        StartupGuardService         子会话启动程序守卫
                        McpLoopbackServer            MCP 环回 HTTP 端点
                        McpProtocolHandler           JSON-RPC / MCP 工具分发
                        SessionAgentControlClient    命名管道客户端
                        SettingsService / AppLog     持久化与日志
   │  调用
Interop                 ChildSessionNativeMethods  wtsapi32 / user32
                        RdpActiveXHost            AxHost + COM 事件
                        WindowNativeMethods       GetWindowRect / SetWindowPos
```

依赖方向自上而下，没有反向依赖。唯一的例外是 `ChildSessionService` 直接持有 `MainWindow` 引用：
这是一个「一窗口 + 一会话」的单窗口应用，为二者引入接口只会增加阅读成本。若将来需要多窗口，
把 `MainWindow` 换成 `ISessionView` 接口即可，改动集中在 `EnsureDesktopWindow` 一处。

## 关键流程

### 1. 启动与连接

```
StartAsync
  ├─ RefreshEnvironmentCheck()        只读预检，结论缓存给界面与失败诊断
  ├─ EnsureChildSessionsEnabled()     WTSIsChildSessionsEnabled → WTSEnableChildSessions(true)
  ├─ PrepareStartupIsolationAsync()  按日志隔离启动项（默认关闭），见「启动项隔离」
  └─ ConnectCore()
       ├─ TryGetChildSessionId()      已有会话就复用，不重复创建
       ├─ 创建并显示窗口
       └─ RdpActiveXHost.ConnectToChildSession(1920×1080)
            ├─ Server = "localhost"   ← 只连本机，不接受外部地址
            ├─ SecuredSettings2.KeyboardHookMode / AudioRedirectionMode
            ├─ AdvancedSettings7.RDPPort / EnableCredSspSupport / EnableWindowsKey / SmartSizing
            ├─ IMsRdpExtendedSettings["ConnectToChildSession"] = true
            └─ Connect()
```

连接是**异步完成**的：`StartAsync` 用 `TaskCompletionSource` 等待 `OnLoginComplete` 事件，最多等 60 秒。
首次创建会话时，Windows 要初始化一整个桌面，慢是正常的，因此失败后会按 1s / 2s / 4s 重试 3 次。

### 2. 在分身里启动程序

进程只能在自己所属的会话里创建窗口，所以跨会话启动必须借道任务计划程序：

```
LaunchProgramCoreAsync
  ├─ 校验会话号（可能已被重建）
  ├─ SettingsService.Flush()                 目标程序可能读同一份配置
  ├─ 注册临时任务（InteractiveToken + RunLevel 最高/普通）
  ├─ RunEx(null, TASK_RUN_USE_SESSION_ID, 会话号, null)
  └─ 立即 DeleteTask                         失败也不影响已启动的进程
```

`RunLevel` 由设置决定：默认「普通权限」，这样能减少与反作弊/账号安全机制的冲突；
需要时可在设置勾选「以管理员权限启动目标程序」。

### 3. 启动项隔离

分身会话用同一个账户登录，Windows 会把这个账户的开机自启动项在子会话里再跑一遍；
单实例程序还会把窗口交回主桌面，看起来就是「主桌面又冒出来一个窗口」。这个流程默认不启用
（用户让启动项照常在分身里运行）；只有在设置里关掉「允许开机自启动项在分身里运行」后，
连接前才会先隔离启动入口，同时保留可见的标准 Explorer 桌面：

```
PrepareStartupIsolationAsync(startupAppsEnabled)
  ├─ StartupSnoozeService.EnsureSnoozed(ExplorerRunPolicies)
  │    ├─ 枚举 HKCU/HKLM Run/RunOnce、StartupApproved、计划任务与 UWP State
  │    ├─ StartupSnoozeJournal 先落盘原值（是否存在 / REG_DWORD / 值）
  │    ├─ 四处固定的 Explorer Run/RunOnce 策略写入 REG_DWORD 1
  │    ├─ 启动文件夹、计划任务、商店应用逐项关停并回读确认
  │    └─ 单项失败只恢复该项并记录警告，其余启动项继续；Explorer 策略按整组回滚；日志读不出来就保留日志等下次恢复
  ├─ StartStartupGuard(已确认关闭的启动程序)
  └─ 连接（见上一节）
```

- 只改 Explorer 的 Run/RunOnce 策略，不直接改写 `Run`、`Run32` 或受安全软件保护的
  原始值；日志没写成功就一条也不动。
- 启动项隔离是尽力而为，不是保证：枚举或关停单个项目失败时跳过该项并记录警告，
  不阻断连接；无法覆盖的项会列在托盘提示里，仍需用户留意。
- 恢复按原值写回，只删除本次确认写入的值；值被外部改动时失败关闭，不猜造。
- 恢复失败会保留日志：下次启动先补恢复，恢复成功前不允许连接。
- `StartupGuardService` 处理绕过启动入口的副本（例如 Session 0 服务重新拉起）：
  按子会话、规范化后的完整路径和启动时间核对，无法证明来源时失败关闭并结束该子会话。
- 连接期间不使用隐藏外壳；登录后必须确认本次子会话里的 `%WINDIR%\explorer.exe`
  可见桌面，否则判定连接失败并注销该会话。
- 注销、退出和异常退出都会触发 `RestoreStartupIsolationCore`，按日志逐项恢复启动项。

### 4. MCP 控制

MCP 端点只监听 IPv4 环回地址。主进程本身不调用 `SendInput` 控制分身，而是把工具请求转发给子会话里的
`SessionAgent`：

```
MCP client
  └─ POST /mcp/{accessToken}
       └─ McpLoopbackServer          Host / Origin / 路径令牌 / Bearer 校验
            └─ McpProtocolHandler     initialize、tools/list、tools/call
                 └─ SessionAgentControlClient
                      └─ 命名管道（当前用户 ACL + 随机管道名）
                           └─ SessionAgent（RDP 子会话，STA 串行线程）
                                └─ 子会话桌面 / 窗口 / 进程 / 剪贴板
```

这条链路没有主会话输入回退：如果命名管道不可用，工具返回 `agent_unavailable`；如果子会话拒绝注入，
工具失败而不是改向主桌面发送输入。详细配置与工具清单见 [MCP 桌面控制](mcp.md)。

### 5. 注销

```
LogoffAndHideAsync
  ├─ 校验 expectedSessionId（防止误注销重建后的新会话）
  ├─ 断开 RDP
  ├─ WTSLogoffSession（TerminateChildSession）
  └─ 隐藏窗口
```

应用退出时同样会尝试注销（`wait: false`），失败只记日志。
会话残留并不会阻止关机——Windows 关机时会结束所有会话——但残留会话会继续占资源，
下次启动也可能重连到它，所以这一步仍然要尽力做。

## 状态与线程

- `ChildSessionService` 的 `DispatcherTimer` 仍每 500ms 触发一次，但 WTS、注册表和服务
  查询会先在线程池完成；RDP ActiveX 的 `ConnectedState` 和状态发布留在 UI 线程。
  这样轮询频率和检查范围不变，系统调用不会压住界面输入。
- RDP ActiveX 的事件回调（`OnLoginComplete` / `OnDisconnected` / `OnLogonError`）来自 COM，
  已在 `RdpActiveXHost` 内部转换到宿主控件线程再抛事件。
- 启动阶段的分身进程拉起、启动项隔离/恢复中的计划任务 COM 操作，以及首次 SessionAgent
  同步放在 `Task.Run` 里；共享操作分别用 `SemaphoreSlim` / `_agentStartSync` 串行化，
  避免并发注册同名任务。并非所有入口都已异步化：用户在设置界面切换相关开关时，
  SessionAgent 同步仍可能沿同步命令路径执行。
- 状态轮询触发的 SessionAgent 心跳/进程探针和子会话结束后的登录自启项补同步通过
  单飞标记排队到线程池，500ms 状态事件只负责判断是否需要排队，避免探针或安装任务堆叠。
  后台化范围是启动与连接准备路径；设置界面触发的同步命令仍可能占用 UI 线程，
  性能结论只适用于已经测量的路径。

## RDP 设置切换：音频重连，观看模式不重连

`AudioRedirectionMode`（是否重定向音频）在连接建立时设置，所以修改音频开关仍会主动
断线重连一次，并把待生效改动记在 `_pendingRdpSettingChanges` 里。

观看/控制模式不再走重连路径。程序继续使用同一个 RDP 连接、子会话和登录状态，只对
当前 `Input Capture Window` 应用输入阻断，并切换 `KeyboardHookMode`（系统组合键发到哪一侧）。
Microsoft 的文档把 `KeyboardHookMode` 描述为连接时属性，但实际连接建立后写入即可生效；
项目已用真实连接验证按键路由会随模式改变。若即时写入或输入窗口阻断失败，切换会
失败关闭并保持可验证的安全状态，不会悄悄改走重连。

## 输入屏蔽（观看模式）

RDP ActiveX 内部有一个标题为 `Input Capture Window` 的子窗口，所有键鼠输入都经过它。
`ChildSessionNativeMethods.SetRdpInputWindowEnabled` 通过 `EnumChildWindows` 找到它并 `EnableWindow(false)`，
即可实现「只显示画面、不接收输入」，画面渲染不受影响。

同一个连接内切换模式会复用这个窗口句柄；重新连接后句柄可能变化，因此观看模式必须在
每次 `OnLoginComplete` 后重新施加（见 `ChildSessionService`）。

## 游戏鼠标模式（相对输入）

这是唯一需要**双进程**的功能：主进程负责捕获，分身会话内的接收端负责注入。
不安装驱动，也不向游戏进程注入。

1. 主进程的 `View/RelativeInputController` 在分身窗口前台、非观看模式时启用；
   `Interop/RelativeMouseCapture` 通过 Raw Input 捕获鼠标相对位移。
2. `Services/RelativeInputSession` 建立命名管道，`RelativeInputPump` /
   `RelativeInputTransport` 把 `InputPacket` 批量发送给接收端。
   管道 ACL 只授权当前用户 SID，接收端还会校验 PID、会话号和用户身份。
3. 接收端由 `ChildSessionProcessLauncher.LaunchInputReceiverAsync` 启动，
   代码在 `src/InputReceiver`；它用 `SendInput` 的 `MOUSEEVENTF_MOVE` 注入相对位移。
4. 前台租约通过 `SetForegroundLease` 授权。失焦、Alt 菜单、Ctrl+Alt 释放或观看模式
   都会撤销租约；旧输入包带撤销代次，不能在新租约下发送。
5. 状态包带 `Sequence` 和 `Exchange` 水位。前台恢复后只接受恢复之后发起的交换回复，
   避免用后台期间的旧光标状态判断是否捕获。

游戏光标必须由游戏隐藏，且分身窗口保持前台；独占全屏或反作弊输入钩子可能让
Raw Input 收不到位移，此时应改用窗口化/无边框窗口模式。

## 为什么不用 Windows 服务 / 驱动

- 驱动需要签名与内核权限，成本和风险都不成比例；
- 服务无法直接呈现 UI，还要额外处理会话隔离；
- 本程序的目标就是「薄封装」，任何下沉到服务层的设计都会让安装与卸载变复杂。
