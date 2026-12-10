# MCP 复核延后项

本文件记录 CodeRabbit 本地复核中**判定延后**的问题，避免遗忘。已修复项不在这里；判定不成立的提问也不会记录。

## 判定规则

- **安全类**：涉及输入目标、提权、隔离边界的问题，即使难触发也延后，单独列出。
- **难触发且后果小**：需要并发/竞态、损坏文件或旧版本代理才会出现，且失败后可以自愈或只影响提示信息。
- 复核范围：`github/main...HEAD`（PR #22）。

## 安全类

### 1. act 的焦点 TOCTOU

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.Act.cs`（`focusFirst` 之后、`type` 步骤下发之前）
- 问题：聚焦校验和文本下发之间没有原子性。若这期间前台窗口被切到 B，`type` 又没有绑定 `windowId`，文本可能进入 B。
- 触发条件：另一个程序或用户在毫秒级窗口内抢走焦点。
- 影响：文本进入非目标窗口，可能触发误操作。
- 建议：`type` 前重新校验前台窗口并拒绝，或让 agent 侧按 `windowId` 定向输入；至少在 `effect` 中标为 `unverified`。
- 状态：延后（安全类）。

### 2. 后台文本回退到顶层窗口

- 位置：`src/SessionAgent/SessionAgentUia.cs`（`WriteTextBackground` 的 `GetElementHandle` 回退）
- 问题：元素既没有 `ValuePattern`、也没有自己的 HWND 时，代码把 `WM_CHAR` 投递到顶层窗口，可能写入当前焦点控件或完全没有效果，但仍返回 `ok=true`。
- 触发条件：无 HWND 的无窗口控件（部分 WPF/Electron/自绘控件）使用 `delivery=background`。
- 影响：文本写错控件或丢失，且调用方以为成功。
- 建议：无 ValuePattern 且元素没有自身 HWND 时返回 `background_not_supported`；或先确认焦点元素就是目标元素，再投递。
- 状态：延后（安全类）。

## 难触发且后果小

### 3. browser_list 回写竞态

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.Browser.cs`（`BrowserListAsync` 的 `changed` 回写）
- 问题：list 先取快照、逐个探测端口，最后按 `browserId` 无条件写回。若探测期间同一 `browserId` 被 `restart`，旧快照会覆盖新实例的端口/调试地址。
- 影响：`desktop_browser_list` 和 `browsers.json` 短暂显示旧地址，下次 list 会自愈。
- 建议：写回时校验实例代次（`startedAt`/`pid`），不一致就跳过。
- 状态：延后（难触发、可自愈）。

### 4. `_replaying` 是单实例标志

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.Procedure.cs`
- 问题：回放用 `bool _replaying` 标记，整个过程期间抑制录制。若两个请求并发（一个回放、一个普通工具调用），普通调用不会被录制；两个回放重叠时，先结束的会提前清除标志。
- 影响：录制丢失步骤或回放标记错乱；MCP 客户端通常串行调用，概率低。
- 建议：改成计数器，或用 `SemaphoreSlim` 串行化回放。
- 状态：延后（难触发、后果小）。

### 5. `clientBounds` 回退到外框

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.cs`（`TryGetWindowClientBounds` 的 `clientBounds ?? bounds`）
- 问题：旧代理不返回 `clientBounds` 时会退回窗口外框，按客户区裁剪的截图会把标题栏和边框算进去。
- 影响：只影响未升级的旧代理；当前要求 `ApiVersion >= 5`。
- 建议：把 `clientBounds` 作为必需字段，或按代理版本拒绝。
- 状态：延后（旧版本场景）。

### 6. 旧代理返回 `unknown_operation`

- 位置：`src/DesktopTwin/Services/McpProtocolHandler.Dispatch.cs`（代理调用入口）
- 问题：旧代理没有 `apiVersion` 时不认新工具名，直接返回 `unknown_operation`，而不是 `agent_version_mismatch`。
- 影响：错误码不够明确；重连后代理会被替换，自动恢复。
- 建议：调用前检查 `agentCompatible`，不兼容时直接返回 `agent_version_mismatch`。
- 状态：延后（错误码体验）。

### 7. 测试缺口：帧几何在窗口移动后的失效

- 位置：`tests/DesktopTwin.Tests/McpTests.cs`（`desktop_observe` 帧测试）
- 问题：现有测试在截图之后才改变窗口几何，没有覆盖“`window_list` 与 `screenshot` 之间窗口已经移动”的情况。
- 影响：仅测试覆盖不足，产品逻辑已有帧校验。
- 建议：补充一个在两次调用之间修改几何的测试。
- 状态：延后（测试缺口）。

### 8. 测试缺口：`process_launch` 相对路径

- 位置：`tests/DesktopTwin.Tests/McpTests.cs`（wait 相关测试）
- 问题：测试用 `notepad.exe` 相对名，mock 直接成功，没有验证真实路径校验。
- 影响：仅测试覆盖不足。
- 建议：改用绝对路径，或补一个相对路径被拒绝的用例。
- 状态：延后（测试缺口）。

## 复查方式

```powershell
coderabbit review --committed --base github/main --fresh --agent
```

## PR 评论区复核（CodeRabbit 云端，2026-12-10）

云端复核针对 `5966beb`，共 33 条 Major、3 条 Minor。以下为其中仍未处理、判定延后的项；`uia_tree` 深度、wait 多候选、act 中途错误等已在 `4ad4f5d` 修复，不再重复。

### 安全 / 隐私

- **#16 密码输入未脱敏**（`McpProtocolHandler.Procedure.cs:1071`）：`redactPasswords=true` 时，`type` 不传 `elementId`、直接向已聚焦密码框输入，录制仍保存明文。需要按输入前的实际焦点元素判断 `isPassword`；无法判断时应提示并跳过或保守替换。

### 较大改动（暂缓）

- **#1 快照投影不一致**（`Observe.cs:496`）：`RememberSnapshot` 保存未折叠树，客户端收到的是折叠/查询后的树；`diffOnly` 可能出现空差异但计数不同。
- **#2 RDP 视口缩放未计入坐标映射**（`McpHostController.cs:428`）：智能缩放时图像按视口尺寸生成，未指定 `maxWidth/maxHeight` 时帧假定 `imageToScreen=1`，点击会偏移。
- **#4 录制归属在动作完成后才读取**（`Dispatch.cs:24`）：录制 A 时并发停止并启动 B，动作会记到 B。
- **#6 RDP 窗口截图缺少裁剪原点/窗口几何**（`McpProtocolHandler.cs:546`）：显式窗口+区域的 RDP 路径没有把 `windowSpace` 传给帧；部分场景已被 `4ad4f5d` 的 `left/top` 修复，裁剪或缩放时仍需补几何。
- **#9/#30 坐标点击缺少输入前几何复核**（`Frame.cs:474`、`Act.cs:502`）：帧只在批量开始时校验，`wait` 或录制步骤期间窗口移动后，点击仍发到旧坐标。
- **#10 按键累计时长无上限**（`SessionAgentControlServer.cs:1731`）：`repeat=100` + `holdMs=5000` 可占住控制线程约 504 秒。
- **#12 8 秒期限未覆盖进程输出读取**（`SessionAgentControlServer.cs:2452`）：先读 stdout/stderr 再计时，输出流不关闭会一直等待。
- **#18 录制内联定位的元素**（`Procedure.cs:1033`）：`invoke` 只传选择器时，执行时解析出的元素没有写入录制，回放缺少 `elementId`。
- **#20 回放抑制使用全局标志**（`Procedure.cs:57`）：并发请求会互相抑制录制（与“难触发”第 4 项同一问题）。
- **#26 键盘步骤分类未考虑 `mode`**（`Act.cs:366`）：`type` + `mode=unicode` 走 SendInput，但不按键盘步骤做目标窗口保护。
- **#33 浏览器启动超时未确认进程清理**（`Browser.cs:338`）：只返回端口错误，不保留 PID，客户端无法区分“已退出”和“可能仍在运行”。

### 难触发且后果小

- **#4 录制归属竞态**、**#5 实时管道值覆盖安装参数**（`SessionAgentService.cs:2076`）、**#35 测试只断言存在不断言顺序**（`McpTests.cs:824`）。
- 本地第二轮新增：**RuntimeId 读取可能长时间持有 UIA 锁**（`SessionAgentUia.cs:1435`）、**session 0 下精确终止测试退化为只验证拒绝**（`ProcessNativeMethodsTests.cs:45`）。

### 已在第三轮修复

以下小修复已实施：`ensureVisible` 校验 `SetWindowPos`、`zoom` 只在放大前检查像素上限、`wait` 的 `process_list` 失败不再当成进程已退出、证据比较不再把“读取失败”当成变化、前台 `type` 验证要求观察到变化、`act` 的 `keyAction` 映射为代理 `action`、录制保留 `keyAction`、录制实际生效的 `delivery`、`background` 坐标点击转发 `windowId`、`desktop_session_status` 改为 `desktop_status`、等待/启动窗口的截止时间覆盖代理调用、帧校验无法读取窗口几何时返回可重试错误、快照保存实际观察的窗口、保存流程失败时保留录制、回放识别 JSON-RPC 错误、焦点未知时遵守 `ensureForeground`。

仍未修复：`#7` 直接截图帧缺少屏幕几何（需要额外的屏幕信息调用）、`#16` 密码脱敏、`#26` 键盘分类，以及上面“较大改动”全部项。

