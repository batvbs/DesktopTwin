# MCP 桌面控制

DesktopTwin 把「分身桌面」包装成本机 MCP 服务：支持 Streamable HTTP 的客户端可以截图并操作 RDP 子会话。键鼠、文本、UIA、剪贴板和普通权限进程操作全部由子会话里的 `SessionAgent` 执行，**不向主桌面发送输入**；MCP 启动时会尝试进入观看模式，避免 RDP 控件把远程指针联动回主会话。

> 「分身桌面」是 `WTSEnableChildSessions` 创建的 Windows 子会话，不是同一登录会话里的普通虚拟桌面。

## 启用

1. 启动 DesktopTwin，先让分身会话连接成功。
2. 打开 **设置 → MCP 桌面控制**，勾选 **启用 MCP 桌面控制**。
3. 状态显示「MCP 已就绪」后，点击 **复制 MCP 客户端配置**，粘贴到受信任的 MCP 客户端并重启/刷新。

MCP 默认关闭。端口默认 `39721`，被占用时自动改用系统分配端口；复制出的配置始终是实际地址，下次启动优先复用已保存端口。只开 MCP、不开「UU 视角切换」也会自动安装并启动 `SessionAgent`；代理安装/同步失败只记录告警，不会关闭 MCP 监听，分身未连接或代理未就绪时工具返回 `agent_unavailable`。

## 客户端配置

```json
{
  "mcpServers": {
    "desktop-twin": {
      "type": "http",
      "url": "http://127.0.0.1:39721/mcp/<随机令牌>",
      "headers": {
        "Authorization": "Bearer <随机令牌>"
      }
    }
  }
}
```

令牌等同于分身桌面的控制权限，不要写入公开仓库、截图或聊天记录。

服务只接受 `127.0.0.1` 的 IPv4 环回请求，接收 JSON-RPC 2.0 `POST`，支持 `initialize`、`notifications/initialized`、`ping`、`tools/list`、`tools/call`，以及返回空列表的 `resources/list`、`prompts/list`。不提供 SSE 推送。若本机代理拦截环回请求，请把 `127.0.0.1` 加入 `NO_PROXY`。

手动检查（占位符替换为配置中的值）：

```bat
curl.exe -s http://127.0.0.1:39721/mcp/<随机令牌> ^
  -H "Content-Type: application/json" ^
  -H "Authorization: Bearer <随机令牌>" ^
  -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}"
```

## 纯文本模式

纯文本客户端可在 **设置 → MCP 桌面控制** 菜单底部勾选 **纯文本模式**（也可在 `%AppData%\DesktopTwin\settings.json` 把 `mcp.textOnly` 设为 `true`）。开关立即生效，无需重启 MCP 服务：

- `observe` 强制 `includeImage=never`，不附带截图；
- `act` 强制 `screenshotAfter=false`；
- `desktop_screenshot` 不调用代理，返回 `textOnly=true` 和说明；
- `desktop_status` / `desktop_doctor` 返回 `textOnly`，便于客户端确认。

该模式只影响图像，不影响 UIA、窗口和动作结果。

## 允许RDP截图

**设置 → MCP 桌面控制** 菜单底部的 **允许RDP截图**（`mcp.allowRdpScreenshot`）控制宿主侧 `Windows.Graphics.Capture` 路径，默认允许：

- 允许时，`desktop_screenshot` 的 `transport=rdp` 走主进程 RDP 控件窗口捕获；`transport=auto` 在代理截图失败或纯黑时也可回退到 RDP；
- 关闭时，显式 `transport=rdp` 返回 `rdp_screenshot_disabled`，不调用主进程捕获；`transport=auto` 只返回代理截图，不再回退 RDP；
- `desktop_status` / `desktop_doctor` 返回 `allowRdpScreenshot` 便于确认当前策略。

该路径可捕获子会话内可能被阻止截图的画面；关闭后仍可使用 `transport=agent` 的分身代理截图。三个开关只在已启用 MCP 桌面控制时显示。

## 关闭剪贴板同步

**设置 → MCP 桌面控制** 菜单底部的 **关闭剪贴板同步**（`mcp.disableClipboardSync`）默认启用，也只在已启用 MCP 时显示：

- 启用时，MCP 建立或重连 RDP 会尝试写入 `RedirectClipboard=false` 并读回确认；读回失败只记录日志并继续连接，登录后仍尽力结束子会话内的 `rdpclip`；
- 取消勾选后，开启 MCP 不再尝试隔离剪贴板。切换会立即尝试重连 RDP，恢复默认剪贴板重定向（`RedirectClipboard=true`）；
- 隔离与功能开关均为尽力而为：失败不回退设置，不阻断连接或 MCP 启动；当前没有分身会话或重连未启动时，设置将在下次连接生效。

## 工具

共 48 个工具。截图区域、鼠标坐标和窗口坐标默认都属于分身桌面坐标系；`desktop_act` 另支持按 `frameId` 的图像坐标换算，见下文。面向 Agent 的精简工作流说明见 [mcp-usage-skill.md](mcp-usage-skill.md)，MCP `initialize` 也会返回对应的 `instructions`。

### 高层闭环

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_observe` | 一次返回会话、前台窗口、焦点元素、选区文本、窗口列表、UIA 树和截图，返回 `snapshotId`、`frameId`（截图时）和坐标映射 | 可选 `observeProfile`、`windowId`、`includeScreenshot`、`includeImage`、`includeUia`、`includeWindows`、`includeFocus`、`includeDocumentText`、`documentTextMaxLength`、`annotate`、`keyframes`、`previousFrameId`、`diffFromSnapshotId`、`diffOnly`、`query`、`collapse`、`collapseThreshold`、`maxDepth`、`maxNodes`，以及截图参数 |
| `desktop_act` | 按顺序执行多个动作并验证是否生效 | `steps`；可选 `operationId`、`coordinateSpace`、`viewWidth`、`viewHeight`、`windowId`、`snapshotId`、`frameId`、`focusFirst`、`ensureForeground`、`ensureVisible`、`delivery`、`verify`、`evidence`、`detectWindows`、`settleMs`、`after`、`screenshotAfter` 和截图参数 |
| `desktop_wait_until` | 等待窗口、UIA 元素或进程条件 | `window`（`titleContains`/`className`/`processId`）、`element`（`name`/`automationId`/`className`/`controlType`，可用 `windowId`）、顶层 `processId` 至少一个；可选 `timeoutMs`、`intervalMs` |
| `desktop_status` | 汇总会话、代理可用性、桌面几何、后台操作、暂停状态和警告 | 可选 `operationId`（终端操作或带 `operationId` 的 `act`/`procedure_run` 回执） |
| `desktop_doctor` | 诊断版本、会话、代理、日志目录、截图/UIA 耗时和调用画像 | 无 |
| `desktop_automation_control` | 控制自动化状态：`pause` 暂停并释放所有按住输入，`resume` 恢复，`release_inputs` 仅释放按住输入不暂停；暂停期间状态变更工具返回 `paused` | `action`：`pause` / `resume` / `release_inputs` |
| `desktop_operation_cancel` | 取消运行中的 `desktop_act` / `desktop_procedure_run` 回执 | `operationId`；可选 `waitMs`（0–10000，默认 2000） |
| `desktop_batch` | 一次调用顺序执行最多 20 个白名单工具 | `steps`（`{tool, arguments}` 数组）、可选 `stopOnError`（默认 `true`） |

`desktop_observe` 是推荐入口：一次拿到会话尺寸、焦点、窗口、UIA 和截图。指定 `windowId` 且不给区域时，截图裁剪到窗口客户区，`coordinateSpace.window` 给出客户区、实际截图区域、`client=true` 和 `clipped`；用 `coordinateSpace.imageToScreenX/Y` 把图像坐标换算回屏幕坐标。指定 `windowId` 时还会返回 `popups`，列出该窗口拥有的可见弹窗；`desktop_act` 使用 `background` 且检测到这类弹窗时返回 `blocked_by_modal_dialog`。

`snapshotId` 缓存 5 分钟。`diffFromSnapshotId` 只返回新增/变化/删除的 UIA 元素（`uia.diff=true`，`uia.nodes` 省略）；基础快照过期时返回完整树并附 `warnings`，`diffOnly=false` 可同时返回完整树和增量。`query` 只保留名称、AutomationId、类名或控件类型包含该子串的元素及祖先，不能与 `diffFromSnapshotId` 同用；`collapse` 默认 `true`，同层同控件类型超过 `collapseThreshold`（默认 12）时折叠并在父节点写 `collapsed`；`includeImage=auto` 只在没有 `query`/`diff` 时附带截图。

`observeProfile` 提供三档预设，显式参数始终优先，返回结果带 `profile`：

| 档位 | UIA `maxDepth` / `maxNodes` | 折叠 | 图片默认 |
| --- | --- | --- | --- |
| `fast` | 4 / 120 | 默认 `true`，阈值 8 | 同默认 `auto` |
| `balanced` | 6 / 300 | 默认 `true`，阈值 12 | 同默认 `auto` |
| `thorough` | 12 / 2000 | 默认 `false` | 未显式指定时 `always` |

`includeImage=never` 或纯文本模式仍会禁用截图，不受 `thorough` 影响。

观察增强：

- `focusedElement` 来自焦点读取；若焦点文本控件有选区，顶层返回 `selectedText`（最多 512 字符，密码框不读取）；
- `includeDocumentText=true` 时向代理请求文档文本，UIA 树上返回 `documentText` 与 `documentTextTruncated`（`documentTextMaxLength` 1–100000，默认 4096）；代理版本过旧或找不到控件时附带 `document_text_unavailable` 警告；
- `annotate=true` 时用当前 UIA 节点边界在截图上绘制编号框，额外返回一张只读 `annotatedImage` 图像内容块和 `annotatedImage.labels` 映射（最多 64 个标签）；主图和主图坐标不变；
- `keyframes=true` 时与同一目标（同一 `windowId` 或同为目标屏幕）的上一帧拼接为左旧右新的 `comparison` 对比图；也可用 `previousFrameId` 显式指定上一帧。没有上一帧/帧过大/解码失败时附带 `keyframes_unavailable` 等警告，不生成对比图；
- 图片只额外增加内容块，不写入 `structuredContent`；纯文本模式仍会移除所有图片内容块。

截图成功后返回 `frameId` 和 `frameTtlMs`（5 分钟）。把 `frameId` 传给 `desktop_act` 时，窗口移动/缩放、分辨率变化或帧过期会返回 `frame_stale`/`frame_expired`；`clickable=false` 表示显式区域截图，或窗口完全在屏幕外时未裁剪（图像是整张桌面）。act 会把帧的窗口客户区几何随每个坐标动作发给代理，代理在投递前复核；多步 act 中途窗口移动也会返回 `frame_stale`，而不是点到旧坐标。每个坐标步骤前还会检查帧 TTL；帧记录了虚拟屏幕几何时一并复核。后台帧点击会把帧的屏幕坐标换算为窗口客户区坐标后再下发。

#### `desktop_act` 坐标空间

默认 `coordinateSpace="screen"`，`x`/`y`/拖拽坐标都是分身屏幕坐标，与原有行为一致。传入 `frameId` 时还可使用：

| `coordinateSpace` | 坐标含义 | 额外参数 |
| --- | --- | --- |
| `screen`（默认） | 分身桌面屏幕物理像素 | — |
| `image_pixels` | `frameId` 对应交付截图的像素坐标，`[0,width)` / `[0,height)` | 如果客户端/模型宿主又缩放了图片，可传 `viewWidth`、`viewHeight`（必须成对，1–16384），服务端按比例反算回源截图像素 |
| `image_fraction` | 交付截图宽高的归一化小数，`[0,1)` | — |
| `normalized_1000` | 交付截图宽高的 0–1000 闭区间归一化坐标 | — |

坐标空间可写在顶层，也可在单步覆盖；非 `screen` 空间必须同时提供 `frameId`。超出范围返回 `invalid_coordinates`，非数字或缺少配对参数返回 `invalid_arguments`；换算后的屏幕坐标仍会经过帧范围与窗口几何校验。步骤结果会带实际使用的 `coordinateSpace`。

#### `desktop_act` 幂等回执

`desktop_act` 和 `desktop_procedure_run` 可选 `operationId`（1–128 字符）：

- 相同 `operationId` + 相同请求体：不重复执行，返回在途或已完成的结果副本；
- 相同 `operationId` + 不同请求体：返回 `operation_conflict`；
- 回执结果带 `operationId` 与 `state`（`completed`/`failed`）；完成/失败记录保留约 10 分钟，最多 32 条已完成记录；
- `desktop_status {"operationId":"..."}` 可查询动作回执（`kind="action"`，含 `tool`、`state`、`result`、`failedStep`、`haltedAtStep`、`notSentFromStep` 等）；`desktop_status` 无参时额外返回 `actionOperations` 摘要；
- 取消仍保持原取消语义（请求取消会停止输入并释放已按键鼠），回执记为 `cancelled`。

多步失败除了原有 `failedStep` 外，还会返回：

- `haltedAtStep`：停止所在步骤索引（`focus` 前置聚焦失败时为 `"focus"`）；
- `notSentFromStep`：第一个确定没有收到任何输入的步骤索引；被拒绝/校验失败的步骤为当前索引，已发送后才判定失败（如严格校验不通过或代理执行失败）的为下一步索引；
- 步骤 `dispatch`：`sent`（已发送动作）、`not_sent`（前置断言失败、暂停、等待/坐标/帧校验拒绝或 `alreadySatisfied` 跳过）、`unknown`（代理执行失败无法确认是否发送）；顶层 `dispatch` 聚合为 `sent`/`not_sent`/`unknown`。

#### `desktop_act` 步骤

`desktop_act` 的 `steps` 动作（最多 20 步）：

| 动作 | 参数 |
| --- | --- |
| `move` | `x`、`y`；可选 `durationMs`（0–2000，默认 0 瞬移） |
| `click` | `x`、`y`，或 `elementId`；可选 `button`、`clicks`、`holdMs` |
| `type` | `text`；可选 `mode`、`intervalMs`、`elementId` |
| `key` | `key`；可选 `keyAction`（press/down/up）、`repeat`、`holdMs` |
| `hotkey` | `keys`；可选 `holdMs` |
| `scroll` | `x`、`y`、`delta`；可选 `horizontal` |
| `drag` | `fromX`、`fromY`、`toX`、`toY`；可选 `button`、`durationMs`、`steps`、`holdMs` |
| `mouse_button` | `actionName`：`down`/`up`；可选 `button` |
| `invoke` | `elementId`；支持内联条件 |
| `toggle` | `elementId`；调用 UIA `Toggle`，支持 `expect.toggleState` 与内联条件 |
| `set_value` | `elementId`、`text` |
| `focus` | `windowId`，或使用顶层 `windowId` |
| `wait` | `milliseconds`（0–10000），或 `window` / `element` 条件（见下） |

#### 步骤前置断言 `expect`

步骤可带 `expect` 对象（字段仅允许以下三类）：

- `expect.focused`：`automationId`、`name`、`nameContains`、`controlType`、`className`、`editable` 至少一项；动作发送前读取当前焦点元素并比较，不匹配返回 `focus_changed`，该步骤不发送输入；`editable` 采用代理根据 `ValuePattern.IsReadOnly` 返回的实际可编辑状态，无法确认可编辑性时不会通过可写断言；
- `expect.receiver`：`windowId`、`processId`、`titleContains`、`className` 至少一项；前台步骤比较当前前台窗口，后台步骤比较该步目标窗口（`windowId`/`targetWindowId`），带 `elementId` 的元素动作比较该元素实际所属窗口，不匹配返回 `focus_changed`；
- `expect.toggleState`：`on`/`off`/`indeterminate`，仅用于 `invoke`/`toggle` 且有 `elementId` 的步骤。读取元素 `desktop_uia_state`：实际状态等于预期时继续执行；实际状态是预期的相反 `on`/`off` 时认为动作已完成，返回 `alreadySatisfied=true`、`dispatch="not_sent"`、`effect="confirmed"` 且不调用 UIA 动作；读不到 `toggleState` 或状态为 `indeterminate` 时返回 `expect_failed`。

断言失败步骤的步骤条目为 `ok=false`、`effect="refused"`、`dispatch="not_sent"`，并附带 `expect` 与 `actual` 详情。

#### 步骤内等待与模态窗口交接

`wait` 步骤不提供 `window`/`element` 时保持原有 `milliseconds` 行为。提供条件时：

```json
{"action":"wait","window":{"titleContains":"另存为","ownerWindowId":100},"timeoutMs":5000,"intervalMs":150}
```

- `window` 条件支持 `windowId`、`ownerWindowId`、`processId`、`titleContains`、`className`，以及 `absent`（等待匹配窗口消失）；
- `element` 条件支持 `windowId`（省略时使用当前目标窗口）、`name`、`automationId`、`className`、`controlType`、`ancestor`、`valueContains`、`valueEquals`；值条件由代理在查找遍历中过滤，不受结构匹配数量上限影响（旧版代理会回退为宿主侧只检查前 10 个结构匹配）；
- 同时提供 `window` 和 `element` 时两者必须在同一轮询中同时满足；`timeoutMs` 100–30000（默认 5000），`intervalMs` 50–1000（默认 150）；超时返回 `wait_timeout` 并停止后续步骤；
- 匹配到的窗口若 `ownerWindowId` 等于当前目标窗口，自动把该模态窗口设为后续步骤的目标窗口（步骤结果写 `handoff.fromWindowId/toWindowId`）；设 `handoff=false` 可关闭；
- `window.absent=true` 且 `windowId` 等于当前目标窗口（此前由交接进入）时，关闭后自动恢复父目标窗口（步骤结果写 `restoredWindowId`/`closedWindowId`）；其余步骤随后使用恢复后的目标窗口。

#### 动作后检查 `after`

顶层 `after` 在所有步骤成功后等待/检查窗口条件：

```json
{"after":{"window":{"titleContains":"报告"},"requireChange":true,"waitMs":5000,"intervalMs":150}}
```

- `window` 支持 `titleContains`、`className`、`processId`、`windowId`、`ownerWindowId`；
- `waitMs` 0–30000（默认 0 表示立即检查一次），`intervalMs` 50–1000（默认 150）；
- `requireChange=true` 时记录动作前窗口基线，只有不在基线中的新匹配窗口才算满足；
- 成功时结果带 `after.satisfied=true`、`waitedMs` 与 `window`；超时返回 `after_failed`（保留已执行步骤）并带 `after.satisfied=false`。

#### `desktop_batch` 白名单批处理

- `steps` 为 1–20 个 `{tool, arguments}` 对象；`arguments` 省略时为空对象；
- 允许调用：`desktop_observe`、`desktop_screenshot`、`desktop_wait_until`、`desktop_window_list`、`desktop_window_focus`、`desktop_window_set`、`desktop_process_list`、`desktop_uia_find`、`desktop_uia_get`、`desktop_uia_invoke`、`desktop_uia_set_value`、`desktop_clipboard_read`、`desktop_clipboard_write`、`desktop_act`、鼠标/键盘工具；
- 不允许调用：`desktop_batch` 自身、终端、会话、浏览器、流程、提权/进程启停、暂停/恢复/取消/状态等控制工具；被拒绝的步骤返回 `batch_tool_not_allowed`；
- 返回 `{steps, ran, of, stopOnError}`：每个步骤带 `ok`、`result`（嵌套工具的 `structuredContent`），失败步骤额外带 `errorCode`/`error`；任一步失败时外层 `isError=true`，但仍返回已执行步骤；
- 嵌套 `observe`/`screenshot` 的图片块收集到外层 `content`；`stopOnError=false` 时继续执行后续步骤；
- 批处理仍受当前暂停状态约束（暂停时整体返回 `paused`），嵌套工具按各自完整参数校验执行，不会绕过提权审批（提权工具不在白名单中）。

#### 暂停、恢复与按住输入租约

- `desktop_keyboard_key` / `desktop_mouse_button` 的 `action="down"` 创建按住租约：
  - `leaseMs` 1000–120000，默认 10000；到期后代理的租约收割线程自动发送释放；
  - 续期：再次发送 `action="down"` 并传 `renew=true`、新的 `leaseMs`，不会重复按下；没有租约时返回 `input_not_held`；
  - `action="up"` 释放并清除租约；
  - 代理请求取消/超时会尝试释放全部按住输入。
- `desktop_automation_control`：
  - `action="release_inputs"`：立即释放所有按住租约，不改变暂停状态，返回 `{keys, buttons, count, errors?}`；
  - `action="pause"`：先在内存中设置暂停状态，再调用代理释放全部按住输入，返回 `{paused:true, alreadyPaused, released?}` 或 `warnings`；暂停期间除只读工具、会话管理、`desktop_automation_control`、`desktop_operation_cancel` 外的工具返回 `paused`；进行中的 `desktop_act` 会在下一步前停止并返回 `paused`；
  - `action="resume"`：清除暂停状态，返回 `{paused:false, resumed}`；不会重放或恢复已释放的按住输入，继续前请重新 `observe`；
  - 该工具不能放进 `desktop_batch`。
- 暂停状态仅存在于当前 MCP 服务进程的内存中，不写入设置；`desktop_status`/`desktop_doctor` 返回 `paused`。

#### 后台动作焦点违规

对 `delivery="background"` 的 `desktop_mouse_click` / `desktop_keyboard_type` / `desktop_uia_invoke`、以及 `desktop_uia_set_value` 和 `desktop_act` 的后台步骤，代理执行前后会读取前台窗口：

- 若前台窗口被意外改变，结果附带 `focusViolation=true`、`foregroundBefore`、`foregroundAfter`；
- 服务端尝试把原前台窗口拉回，并把结果写入 `focusRestored`（`true`/`false`）；
- `desktop_act` 对应的步骤条目也带这些字段；正常未抢焦点时不附加额外字段。

`delivery=background` 的坐标 `click` 会自动把步骤或顶层的 `windowId` 转发给代理，此时 `x`/`y` 按该窗口的客户区坐标解释；带 `elementId` 的后台点击不受影响。

`delivery` 只有 `background` 和 `foreground`，默认 `foreground`。只有显式传 `background` 才会尝试后台投递；失败时返回 `background_unavailable`，不会自动切前台。`background` 需要 `windowId` 或 `elementId`。UIA 元素操作（`uia_invoke`、`uia_set_value`、`type mode=uia`）不受 delivery 默认值影响。

失败时返回已完成步骤和 `failedStep`。每个成功步骤带 `effect`：

| effect | 含义 |
| --- | --- |
| `confirmed` | 读回值、焦点或前台窗口确实变化 |
| `partial` | 只完成了一部分（当前仅保留语义，常规动作不会返回） |
| `unverifiable` | 动作已发送，但没有观察到预期变化，或读不到验证状态 |
| `suspected_noop` | 有界状态和局部画面都没有变化，动作很可能没有生效 |
| `refused` | 没有发送任何输入（参数错误、遮挡、后台不支持、帧不匹配） |

失败步骤用 `ok=false` 和 `error` 表示，不再使用 `failed` 作为 effect。

成功步骤还带 `route`（实际投递路径）：`uia`、`postmessage`、`sendinput`、`clipboard` 或 `win32`（窗口激活）。`verify` 不为 `none` 时附带 `verification`：`status` 为 `satisfied`/`unsatisfied`/`unknown`，`checks` 列出本次用到的检查（`value_readback`、`focus_change`、`element_state`、`visual_diff`）。`effect` 描述动作事实，`verification` 描述后置条件。

`verify=auto` 时，`set_value` 和带 `elementId` 的 `type` 读回文本；带 `windowId` 的 `type` 比较焦点元素文本；`click` 比较前台窗口和焦点；`key`/`hotkey` 通常只能返回 `unverifiable`。`strict` 会把 `unverifiable`/`suspected_noop` 当失败并停止；`none` 关闭额外读取。

`focusFirst=true`（默认）先激活窗口；键盘步骤前确认目标窗口仍是前台。`ensureForeground=false` 且目标不是前台时返回 `focus_lost`。`settleMs` 轮询到连续两次采样一致。`ensureVisible=true` 会把屏幕外窗口移回可见区域。`snapshotId` 过期会报错，未给 `windowId` 时复用快照窗口。`screenshotAfter=true` 在序列结束后附带截图，支持 `format/quality/maxWidth/maxHeight/maxBytes/includeCursor/zoom/grid/transport/scale`。

`evidence=auto` 对 `click`/`invoke` 读回控件状态，必要时截局部图对比；`full` 对带元素或坐标的 `click`/`invoke`/`scroll` 等收集证据；`none` 关闭。返回 `evidence.element`（前后状态、`changed`、`verified`）和 `evidence.visual`（区域、前后哈希、`changed`、`changedRatio`）。变化时把 `unverifiable`/`suspected_noop` 提升为 `confirmed`；都不变时返回 `suspected_noop` 和 `unknownReason`。`delivery=background` 或 `verify=none` 时默认不收集。

`click`/`invoke`/`set_value`/`type` 可以不传 `elementId`，改用 `name`、`automationId`、`className`、`controlType` 加可选 `index`（0 起）现场查找；命中多个时返回 `resolvedElement`，越界返回 `element_index_out_of_range` 和 `candidates`。

`detectWindows` 默认 `true`（仅当 `evidence` 不是 `none`、有 `windowId` 且存在 click/invoke）：act 前记录窗口基线，动作成功后把同进程或 owner 指向目标的新窗口写入 `newWindowCandidates`。不需要时设 `false`。

目标窗口最小化且 `delivery=background` 时，click/type 仍会尝试，但结果带 `warning`；需要可靠结果时先 `desktop_window_focus` 或改用 `foreground`。

`desktop_wait_until` 每 `intervalMs` 轮询：`window` 查顶层窗口，`element` 用 UIA 并可用 `valueContains`/`valueEquals` 校验文本，`process` 用 `{ processId, absent }` 等进程出现/退出；多个条件必须同一次全部满足。命中返回 `matched` 和对应对象；超时返回 `wait_timeout`。

`desktop_status` 合并会话和代理信息，返回 `session`、`agentAvailable`、`agent`、`agentCompatible`、`requiredAgentApiVersion`、`textOnly`、`allowRdpScreenshot` 和后台操作摘要。`desktop_doctor` 额外返回 `version`、`agentApiVersion`、`logDirectory`、`metrics`（最近截图/UIA、最近 20 次调用、按工具的 `tools`/`totals` 统计），不修改状态。

工具结果同时写入 `content[type=text]` 和 `structuredContent`；错误结果至少包含 `code`、`message`、`retryable`，并可能带 `hint` 和安全的 `next_call`（例如重新 observe）。

常见可恢复错误：`background_unavailable`/`background_occluded`/`background_not_supported`（改前台或 UIA）、`click_obscured`/`drag_obscured`/`scroll_obscured`（先聚焦）、`blocked_by_modal_dialog`（先处理对话框）、`ambiguous_window_target`（用 processId 或更精确的窗口条件）、`focus_lost`（先 `desktop_window_focus`）、`window_offscreen`（先聚焦或 `ensureVisible`）、`element_not_found`/`snapshot_expired`/`frame_*`（重新 observe）、`wait_timeout`（放宽超时或检查条件）、`agent_unavailable`/`agent_timeout`/`uia_timeout`/`uia_busy`（`desktop_doctor` 检查代理）。

### 操作录制与回放

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_procedure_record_start` | 开始录制 | `name`；可选 `description`、`overwrite`、`captureText`、`redactPasswords` |
| `desktop_procedure_record_stop` | 停止并保存；`discard=true` 直接放弃录制 | 可选 `discard`（默认 `false`） |
| `desktop_procedure_list` | 列出流程 | 无 |
| `desktop_procedure_get` | 读取流程 JSON | `name` |
| `desktop_procedure_delete` | 删除流程及其 `.json.bak` 备份；普通删除按读取规则校验文件，`force=true` 可按文件名清理损坏文件 | `name`；可选 `force`（默认 `false`） |
| `desktop_procedure_run` | 执行流程 | `name`；可选 `operationId`、`parameters`、`dryRun`、`speed`、`stopOnUnverified`、`ensureVisible` |

`desktop_procedure_run` 支持与 `desktop_act` 相同的 `operationId` 幂等回执；回放失败时同样返回 `haltedAtStep` 与 `notSentFromStep`（明确未发送的失败步骤保留当前流程步骤，已发送或无法确认是否派发时才从下一步开始未发送）。

上一版备份：流程保存（`overwrite=true` 覆盖或录制保存覆盖）时，把当前可读取的上一版复制为同目录的 `<name>.json.bak`（即 `%AppData%\DesktopTwin\procedures\<name>.json.bak`），只保留最近一版；首次保存不生成备份，当前文件损坏时不会覆盖已有的 `.bak`。需要手动恢复时，关闭 MCP/停止录制后，把 `.json.bak` 复制覆盖回 `<name>.json` 即可。删除流程时会一并删除对应的 `.json.bak`。

录制范围：`desktop_process_launch`、`desktop_wait_until`、`desktop_window_focus`，以及 `desktop_act` 的 move/click/type/key/hotkey/scroll/drag/mouse_button/invoke/toggle/set_value/focus。低层鼠标/键盘、终端、会话、观察/截图不录制。同一次 `desktop_act` 调用录制的多个步骤共享分组 ID，回放时按原调用边界合并为一次 `desktop_act`：组内模态窗口交接持续有效，顶层 `after.requireChange` 基线在组首采集、组尾检查。act 步骤的 `expect` 断言会随步骤一起录制；接收窗口断言若指向当前动作目标会记录为相对目标（`windowId:"target"`），否则保存窗口锚点并在回放时重新绑定窗口/进程，不依赖录制时的数字句柄。顶层 `after` 挂在本次 `desktop_act` 的最后一个录制步骤上，回放时在对应步骤后传入；坐标动作在录制前已换算成分身屏幕坐标，回放不依赖原 `frameId`。

每个 act 步骤保存窗口锚点（标题/类名）和 UIA 元素锚点（automationId/name/className/controlType）；内联定位条件执行时解析出的元素也会保存为锚点，不保存临时 `elementId`。回放重新解析，找不到或不唯一时以 `procedure_resolve_failed` 停止。记录了标题但所有同类窗口标题都未匹配时也会失败，不会回退到唯一的同类窗口。

```text
desktop_procedure_record_start {"name":"notepad-smoke","overwrite":true}
desktop_process_launch {"target":"notepad.exe","waitForWindow":{"className":"Notepad"}}
desktop_act {"windowId":...,"steps":[
  {"action":"click","elementId":...},
  {"action":"type","elementId":...,"text":"hello {{name}}"}
]}
desktop_procedure_record_stop {}
desktop_procedure_run {"name":"notepad-smoke","parameters":{"name":"world"}}
```

- `captureText=full`（默认）明文记录文本，支持 `{{参数}}`；`redact` 记录为 `{{text}}`；
- 默认不判断密码；`redactPasswords=true` 时才读取 UIA `isPassword` 并记录 `{{password}}`；
- `dryRun=true` 只解析锚点，launch 之后才存在的窗口返回 `deferred=true`；
- `stopOnUnverified=true`（默认）遇到 `unverifiable`/`suspected_noop` 停止；
- 回放保留步骤的 `delivery`，后台操作仍不抢焦点；
- 保存时再次执行 `overwrite` 约束：`overwrite=false` 的录制期间若出现同名流程，停止时返回 `procedure_exists`（`canDiscard=true`），保留已有文件；保存失败返回 `procedure_save_failed`（`canDiscard=true`），可重试或传 `discard=true` 放弃录制；
- 删除流程默认执行与加载相同的校验；文件内容损坏或名称不一致时返回 `procedure_invalid`，传 `force=true` 可按文件名强制删除并带 `forced=true`；
- 保存到 `%AppData%\DesktopTwin\procedures\<name>.json`；名称限字母、数字、`_`、`-`，最多 64 字符；单文件 1 MiB、最多 200 步；`speed` 范围 0.5–2.0。

### 会话管理

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_session_start` | 按「启动并连接」流程启动分身 | 无 |
| `desktop_session_logoff` | 断开 RDP 并注销分身会话 | 无 |
| `desktop_session_disconnect` | 只断开 RDP，保留会话和程序 | 无 |
| `desktop_session_reconnect` | 重连已有分身会话 | 无 |
| `desktop_session_set_muted` | 静音/恢复分身声音（重连生效） | `muted` |
| `desktop_session_set_resolution` | 修改分身分辨率（重连生效） | `width`、`height` |
| `desktop_session_set_input_mode` | 切换观看/控制模式 | `mode`：`watch`/`control` |

`desktop_session_start` 与界面按钮共用启动项恢复、代理同步和首次告知；`reconnect` 不新建会话。修改静音或分辨率会触发 RDP 重连，`applying=true` 表示重连已开始，用 `desktop_status` 确认。

### 桌面与截图

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_screenshot` | 截整个桌面、指定区域或窗口客户区，支持放大和网格 | `windowId` 或 `left`/`top`/`width`/`height`；可选 `format`、`quality`、`maxWidth`、`maxHeight`、`maxBytes`、`includeCursor`、`zoom`、`grid`、`transport`、`scale` |

结果是 `image` 内容加文字元数据；区域必须完整落在虚拟屏幕内。`structuredContent` 包含 `frameId`、`frameTtlMs`、`clickable`、`coordinateSpace`（图像矩形、换算比例、捕获区域；窗口截图带客户区）。`clickable=false` 表示显式区域截图。

- `format`：`png`（默认）或 `jpeg`；`quality` 1–100，默认 80；
- `maxWidth`/`maxHeight`：只缩小不放大；缩小后返回 `screenWidth/Height`、`scaleX/Y`、`downscaled=true`；
- `maxBytes`：1 KiB–20 MiB；代理会先降 JPEG 质量再缩小尺寸，返回 `bytes`、`budgetMet`、`budgetScaled`；`rdp` 只能 `budgetMet=false` 并警告；
- `includeCursor`：叠加光标十字并返回 `cursor`；`rdp` 无法读取子会话光标；
- `zoom`：1–8 倍最近邻放大，返回 `zoom` 和 `scaleX/Y`（`scaleX=1/zoom`）；建议配合显式区域，缩放后总像素不超过 1600 万；`rdp` 不支持 `zoom/grid`；
- `grid`：每 10 个屏幕像素画红线，返回 `gridStep`、`gridStepScreen=10`；不要和 `maxWidth/maxHeight` 同用，否则会先缩小再放大。

`windowId` 且无区域时裁剪客户区；窗口部分在屏幕外只截可见部分，完全在屏幕外返回 `window_offscreen`，可先 `desktop_window_focus(ensureVisible=true)`。

`transport`：

| 值 | 行为 |
| --- | --- |
| `agent`（默认） | 子会话 GDI 截图，最快 |
| `rdp` | Windows.Graphics.Capture 捕获 RDP 控件窗口并裁剪 |
| `auto` | 先代理；仅 `scale=native` 时失败或纯黑才回退 RDP |

`scale`（仅 `rdp`）：`viewport`（默认）截当前可见画面，不改变窗口；`native` 临时调整控件到分身分辨率，返回 1:1 画面，成功后不主动回滚尺寸。

`rdp` 只截控件区域，不含宿主桌面其他窗口；遮挡/最小化/隐藏时 `viewport` 复用常驻 WGC 会话，不改变窗口状态；`native` 可能临时无激活显示并恢复可见性。受 `WDA_EXCLUDEFROMCAPTURE`/DRM 保护的表面仍可能黑屏。Windows Server 2016 请用 `agent`。

### 鼠标

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_mouse_move` | 移动指针 | `x`、`y`；可选 `windowId`、`activate`、`durationMs`（0–2000，默认 0 瞬移） |
| `desktop_mouse_click` | 移动并点击 | `x`、`y`；可选 `button`、`clicks`、`holdMs`、`delivery`、`windowId`、`activate` |
| `desktop_mouse_drag` | 按住拖拽 | `fromX`、`fromY`、`toX`、`toY`；可选 `button`、`durationMs`、`steps`、`holdMs`、`windowId`、`activate` |
| `desktop_mouse_scroll` | 在指定位置滚动 | `x`、`y`、`delta`；可选 `horizontal`、`windowId`、`activate` |
| `desktop_mouse_button` | 只按下/释放按钮；可按住租约 | `action`：`down`/`up`；可选 `button`、`leaseMs`（1000–120000，默认 10000）、`renew`（默认 `false`） |

按钮为 `left`/`right`/`middle`；点击 1–3 次，拖拽时长 0–10000ms。`durationMs>0` 的 move 按约 15ms 插值，会阻塞代理并触发路径 hover；默认 0 瞬移。跨调用拖拽用 `mouse_button` 先 down、再 move、最后 up。`action=down` 创建按住租约，`leaseMs` 到期后自动释放；`action=down` + `renew=true` 只续期不重复按下；`desktop_automation_control(action="release_inputs")` 可一次性释放所有按住输入。

带 `windowId` 时 `x/y` 按客户区坐标解释且必须落在客户区内；最小化会先恢复，`activate=true`（默认）先切前台；返回换算后的 `screenX/Y` 和 `windowId`。不带 `windowId` 时是绝对屏幕坐标。坐标点击/拖拽/滚动在按下前会做命中测试；该像素属于其他窗口时返回 `click_obscured`/`drag_obscured`/`scroll_obscured`，不发送输入。

### 键盘

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_keyboard_type` | 向焦点窗口或 UIA 元素输入文本 | `text`；可选 `mode`、`intervalMs`、`elementId`、`delivery`、`windowId`、`activate` |
| `desktop_keyboard_key` | 按下、松开或按住一个键；可按住租约 | `key`；可选 `action`、`repeat`、`holdMs`、`leaseMs`（1000–120000，默认 10000）、`renew`（默认 `false`）、`windowId`、`activate` |
| `desktop_keyboard_hotkey` | 发送组合键 | `keys`；可选 `holdMs`、`windowId`、`activate` |

`keyboard_key` 的 `action` 为 `press`（默认）/`down`/`up`，`repeat` 1–100；`press` 时 `repeat` 与 `holdMs` 的组合总时长上限 20 秒。热键最后一项是主键，不能是修饰键，例如 `["ctrl","shift","esc"]`、`["alt","f4"]`。`keyboard_type` 单次最多 100,000 字符。`action=down` 创建按住租约（`leaseMs` 到期自动释放）；`action=down` + `renew=true` 只续期不重复按下；`action=up` 单独释放，`desktop_automation_control(action="release_inputs")` 可释放全部按住输入。

`keyboard_type` 的 `mode`：

| 值 | 行为 |
| --- | --- |
| `auto`（默认） | 有 `elementId` 时先试 UIA `ValuePattern`，不支持再回退 Unicode SendInput；只读/失效错误不回退 |
| `uia` | 必须给 `elementId`，用 `ValuePattern` |
| `clipboard` | 写子会话剪贴板后 Ctrl+V，适合中文/IME/Electron；尽量恢复原文本 |
| `unicode` | 逐字符 Unicode SendInput |

带 `windowId` 时先恢复并默认激活窗口；`mode=uia` 直接写元素，不需要前台焦点。act 的 `type` 可直接给 `elementId`；顶层 `windowId` + `focusFirst=true` 只激活窗口，不会把最大化窗口退回普通尺寸。

`keyboard_type` 可选 `intervalMs`（0–5000，默认 0）：仅在前景 Unicode SendInput 路径（`mode=unicode`，或 `auto` 回退到 Unicode）逐字符发送时，在字符之间等待指定毫秒数；不增加随机抖动，最后一个字符后不等待。`uia`、`clipboard`、`delivery=background` 忽略该参数。所有字符间隔的总时长上限为 20 秒。`desktop_act` 的 `type` 步骤同样支持 `intervalMs`。

### 后台输入

`delivery=background` 不抢焦点：

- 点击：`desktop_uia_invoke(action=click)` 或 `desktop_mouse_click(windowId,...)`；
- 文本：`desktop_keyboard_type(elementId,...)` 或 `desktop_act type elementId`；
- 优先 UIA `ValuePattern`；没有时回退 `PostMessage`，只可靠支持 ASCII；
- 非 ASCII 且无 ValuePattern 返回 `background_not_supported`；
- 键/热键不支持后台；
- Chromium/Electron、WPF、Tk、GTK 的后台点击会返回 `background_unavailable`（PostMessage 会被静默丢弃）；Chromium/WPF/Tk 的后台文本同理，请改用 `foreground` 或 UIA；
- 后台点击通常只能 `unverifiable`，后台文本可回读为 `confirmed`/`unverifiable`；
- 最小化窗口仍会尝试，结果带 `warning`；文本通常可写入，点击可能无效；
- act 使用 `delivery=background` 时 `focusFirst` 默认关闭。

### 代理并发与取消

- 代理最多并发执行 16 个普通控制请求；只读查询（状态、窗口/进程列表、截图、UIA 等）不会因为另一个输入请求正在执行而排队。普通连接超过并发上限时返回 `input_busy`。
- 取消请求走独立监听的 `<control-pipe>.cancel` 管道，不受普通请求满载或慢请求帧读取影响；该管道仍执行相同的会话/权限校验与 HMAC 握手，只接受 `desktop_cancel_request`。
- 键鼠、剪贴板、窗口聚焦/关闭由单个 STA 输入 worker 串行执行；输入队列容量 16，满时返回 `input_busy`。
- 每个代理请求带 `deadlineMs`；超时返回 `input_timeout` 或 `operation_timeout`，宿主取消或超时会通过取消管道尽力发送 `desktop_cancel_request`（请求尚未开始写入时不发送），代理停止后续输入并释放已按下的键/鼠标按钮。取消可能先于原请求登记到达，代理会保留有界、30 秒过期的早期取消标记并在登记时原子消费。
- 代理每 2 秒刷新 `session-agent-control-heartbeat.txt`；如果控制线程或输入任务持续超过 45 秒没有进展，心跳停止刷新，宿主超过 60 秒判定控制通道卡死并重启代理（进程心跳正常也会重启）。

| 场景 | 后台 click | 后台 type | 建议 |
| --- | --- | --- | --- |
| Win32 标准控件（记事本等） | 可用 | 可用（含最小化） | 优先 UIA |
| Chromium/Electron 页面 | 不可靠 | PostMessage 通常无效 | `foreground` 或 CDP |
| 最小化窗口 | 可能无效，带 `warning` | 通常可写入，带 `warning` | 先 `desktop_window_focus` |
| 中文/Unicode 且无 ValuePattern | — | `background_not_supported` | 前台或 UIA |
| 管理员窗口 | UIPI 可能拒绝 | 同左 | `elevated=true` 或前台 |

鼠标/键盘只走子会话 `SessionAgent`，不支持 RDP 传输；`SessionAgent` 默认管理员权限，可操作同用户管理员窗口；代理降级为普通权限后，管理员窗口会被 UIPI 拦截。

### UI Automation

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_uia_find` | 按名称、AutomationId、类名或控件类型查找；`index` 选同名项；可用 `ancestor` 限定后代 | 至少一个条件或 `ancestor`；可选 `windowId`、`ancestor`（`name`/`automationId`/`className`/`controlType`）、`index`、`maxResults` |
| `desktop_uia_get` | 读取属性、边界、支持的模式；可同时读文本 | `elementId`；可选 `includeText`、`maxLength` |
| `desktop_uia_invoke` | 执行 Invoke/Select/Toggle/Expand/Collapse/Focus/Click | `elementId`；可选 `action`、`delivery` |
| `desktop_uia_set_value` | 通过 ValuePattern 写入文本 | `elementId`、`text` |

`windowId` 省略时用前台窗口。`uia_find` 和 `observe` 返回的 `elementId` 缓存 5 分钟；代理重启或窗口关闭后需重新读取。`desktop_uia_find` 返回 `ambiguous` 与 `candidateCount`，命中多个同名元素时可配合 `index`（0 起）选择；`desktop_act` 的 `click`/`invoke`/`toggle`/`set_value`/`type` 内联定位同样支持 `ancestor`。管理员代理可操作同用户管理员窗口；降级代理会被 UIPI 拦截并返回 `access_denied`。

### 终端

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_terminal_exec` | 在分身会话执行命令，返回合并输出和退出码；`async=true` 后台执行 | `command`；可选 `workingDirectory`、`timeoutMs`、`elevated`、`async` |
| `desktop_terminal_stop` | 取消后台终端操作 | `operationId`；可选 `waitMs`（默认 2000） |

命令通过临时计划任务在目标会话启动；`elevated=true` 使用最高可用令牌，默认需要授权窗口确认（除非开启「自动允许MCP提权」）。输出按 OEM 代码页解码，单次最多 200,000 字符；超时结束整棵进程树。`timedOut=true` 表示超时，`exitCode=-1` 表示没有有效退出码。

```text
desktop_terminal_exec {"command":"ping -n 60 127.0.0.1","async":true}
→ {"operationId":"op-...","state":"running"}
desktop_status {"operationId":"op-..."} → running/completed/failed/cancelled + output
desktop_terminal_stop {"operationId":"op-...","waitMs":2000}
```

- 同时最多 10 个后台终端操作；
- 完成后保留 10 分钟，最多 32 个；运行中的队首不会阻止后面已完成记录被清理；
- 停止 MCP 服务时会向运行中的后台终端操作发出取消请求；只取消请求，不等待进程树退出；
- `terminal_stop` 只取消 `async=true` 的操作，并请求结束进程树；返回 `cleanup=requested`/`pending`；
- 同步 `terminal_exec` 没有 operationId，不能从另一个请求停止；
- 应用退出时无法保证子会话命令已清理，重要任务请用较短 `timeoutMs` 并主动 `terminal_stop`。

### 浏览器调试

DesktopTwin 只启动、列出和关闭浏览器，不中转 CDP；客户端拿调试地址自行连接。

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_browser_launch` | 在分身会话启动 Edge/Chrome，等待调试端口并返回地址；`restart=true` 按 `browserId` 重启 | 可选 `browser`（`auto`/`edge`/`chrome`）、`executablePath`、`headless`（默认 `false`）、`url`、`urls`、`windowSize`、`profileDir`、`port`（默认 `0`）、`extraArguments`、`browserId`、`restart` |
| `desktop_browser_list` | 列出实例、状态、PID、端口、profile 和调试地址 | 无 |
| `desktop_browser_close` | 关闭浏览器；`force=false` 先正常关窗再结束进程树 | `browserId`；可选 `force`、`deleteProfile` |

返回示例：

```json
{
  "browserId": "br-99d5d996c504",
  "state": "running",
  "pid": 9740,
  "port": 58367,
  "httpBase": "http://127.0.0.1:58367",
  "versionUrl": "http://127.0.0.1:58367/json/version",
  "listUrl": "http://127.0.0.1:58367/json/list",
  "webSocketDebuggerUrl": "ws://127.0.0.1:58367/devtools/browser/...",
  "profileDir": "C:\\Users\\<用户>\\AppData\\Local\\DesktopTwin\\browser-profiles\\default-edge"
}
```

```text
desktop_browser_launch {"browser":"edge","url":"https://example.com"}
desktop_browser_list {}
desktop_browser_close {"browserId":"br-99d5d996c504","force":true}
```

- 启动参数：`--remote-debugging-port=0 --user-data-dir=<profile> --remote-allow-origins=* --no-first-run --no-default-browser-check`；`headless=false` 显示窗口；
- 等待 `DevToolsActivePort` 并校验 `/json/version`，最多 120 秒；超时或取消会尝试结束进程树并返回 `browser_start_failed`（带 `pid`、`cleanupSucceeded`）；清理失败时保留 `browserId` 的 `starting` 记录，可用 `browser_close` 重试；
- `port=0` 自动分配；固定端口被占用返回 `browser_port_in_use`；
- 默认 profile 为 `browser-profiles\default-<browser>`，可保留登录态；被运行中实例占用时回退到 `browser-profiles\<browserId>`；显式 `profileDir` 冲突返回 `browser_profile_in_use`；
- 最多 8 个运行实例，记录存 `%AppData%\DesktopTwin\browsers.json`；退出进程标记 `exited`；
- 状态保存/读取失败不会阻断启动或关闭，但响应带 `statePersisted=false` 和 `warnings`；读取失败时不会用空列表覆盖原文件，本次状态改写到 `browsers.json.recovery`；
- `restart=true` 会先校验 `browser`/`executablePath`/profile/端口等配置，再关闭现有实例；显式切换 `browser` 且未传 `executablePath` 时不会复用旧浏览器的可执行文件；
- `close` 在 `force=false` 时先关主窗口，3 秒后结束进程树；`deleteProfile=true` 在退出后删除目录；返回 `portReleased`、`profileDeleted`；
- `extraArguments` 不做白名单，与直接执行 `msedge.exe` 等价；`--user-data-dir`/`--remote-debugging-port` 建议只通过 `profileDir`/`port` 设置；
- **调试端口无认证**：本机任何进程都能控制该浏览器；用完及时 `desktop_browser_close`，不要转发到局域网；
- 返回的 `127.0.0.1` 要求客户端同机且能访问环回；网关转发的 MCP 客户端无法直接连接，需自行转发。HTTP 客户端应绕过系统代理。

### 窗口与进程

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_window_list` | 列出顶层窗口，返回 `bounds`、`clientBounds`、`ownerWindowId`、`appKind`、`controllable`、`backgroundDelivery`、`plan`、`cloaked`、`otherVirtualDesktop` | 可选 `includeHidden`、`includeUntitled` |
| `desktop_window_focus` | 聚焦窗口；最小化时还原，不把最大化窗口退回普通尺寸；`ensureVisible` 移回屏幕外窗口 | `windowId`；可选 `ensureVisible` |
| `desktop_window_set` | 不主动聚焦地管理窗口：还原/最小化/最大化/显示/不激活显示/隐藏/置顶/取消置顶/移动缩放 | `windowId`、`state`；`state=move_resize` 时还需 `x`、`y`、`width`、`height` |
| `desktop_window_close` | 发送 `WM_CLOSE` | `windowId` |
| `desktop_process_list` | 列出分身会话进程 | 可选 `includePath` |
| `desktop_process_launch` | 启动可执行程序，可等待窗口；非提权支持 profile 隔离与输出捕获 | `target`；可选 `arguments`、`workingDirectory`、`elevated`、`profileName`、`profileRedirectTemp`、`redirectUserProfile`、`allowExistingInstance`、`captureOutput`、`waitSeconds`、`waitForWindow`、`stabilityMs`、`waitTimeoutMs` |
| `desktop_process_kill` | 结束分身会话进程 | `processId`；可选 `elevated` |

`desktop_window_set` 的 `state` 取值：`normal`（最小化/最大化时还原）、`minimized`、`maximized`、`show`、`show_noactivate`、`hide`、`topmost`、`not_topmost`、`move_resize`。除 `move_resize` 外只改变对应状态，不调用 `SetForegroundWindow`；`show_noactivate`、置顶与移动缩放均带 `SWP_NOACTIVATE`/`SWP_NOZORDER`，不会主动抢焦点（`normal`/`minimized`/`maximized` 由系统 `ShowWindow` 处理，仍可能被系统激活）。`move_resize` 的 `x`/`y` 为屏幕坐标（-32768–32767），`width`/`height` 为 1–32767。结果返回 `windowId`、`state` 和当前 `bounds`。`desktop_window_set` 也允许放入 `desktop_batch`。

`desktop_window_close` 不会强制结束保存确认。`process_launch` 的 `waitForWindow` 支持 `titleContains`/`className`/`processId`；`stabilityMs>0` 时要求同一窗口几何持续该毫秒数，默认 0 匹配即返回。等待只接受本次启动 PID 的窗口；多个候选且都不属于它时返回 `ambiguous_window_target`；启动未返回 PID 且调用方未显式提供 `processId` 时返回 `window_target_unverified`，不会误认已存在的同名窗口。结果带 `window`、`waitElapsedMs`、`windowStable`；超时 `window_not_found` 但保留启动结果。窗口/进程操作都校验当前子会话，拒绝跨会话目标和后台代理自身。

`process_launch` 的隔离与输出捕获（仅 `elevated=false` 支持；提权启动传这些参数会返回 `invalid_arguments`）：

- `profileName`：1–64 个字母、数字、`.`、`_`、`-`（不能是 `.` 或 `..`），对应 `%LocalAppData%\DesktopTwin\profiles\<name>\` 下的独立目录；
  - 重定向 `APPDATA`、`LOCALAPPDATA`；
  - `profileRedirectTemp` 默认 `true`，同时把 `TEMP`/`TMP` 指向该 profile 的 `Temp`；
  - `redirectUserProfile` 默认 `false`，设为 `true` 时同时重定向 `USERPROFILE`；
  - 结果带 `profileName`、`profileDirectory`；
- `allowExistingInstance`：未指定时，带 `profileName` 且检测到同一可执行文件已在运行会返回 `application_conflict`；显式传 `true` 可跳过冲突检查；
- `captureOutput=true` + `waitSeconds`（1–45，默认 5）：重定向标准输出/错误并等待；结果包含 `stdout`、`stderr`、`exitCode`（超时为 `null`）、`timedOut`、`streamsComplete`、`outputTruncated`、`waitSeconds`、`processTreeJob`，每路最多保留约 200,000 字符并自动识别 UTF-8/UTF-16LE/本地代码页；超时后进程继续运行，只返回已捕获部分；
  - 通过受限令牌捕获路径启动时，进程会先挂起放入 Job Object 再恢复；`processTreeJob=true` 表示已加入作业，命令进程及其子进程全部退出后自动关闭作业句柄；代理退出时句柄由系统关闭，作业中尚未退出的命令/子进程树会被一并结束。作业创建或分配失败时仅 `processTreeJob=false`，不阻断启动；
- `waitForWindow` 可与 `captureOutput` 组合，但等待的是启动返回的进程 PID。

`window_list` 和 `observe.windows` 返回的选路径字段：

- `appKind`：`win32`、`wpf`、`chromium`、`tk`、`gtk`、`uwp`、`dialog` 或 `unknown`，按窗口类名判定；
- `controllable`：`yes`/`no`/`unknown`，相对当前代理的完整性级别判断。`no` 表示目标完整性更高，UIA 和输入会被 UIPI 拦截；`unknown` 表示读不到目标进程令牌；
- `backgroundDelivery`：`{ "click": "supported|unsupported|unknown", "text": "..." }`，与后台投递拒绝矩阵同源。`supported` 只表示未命中已知丢弃矩阵，不代表一定成功；`unsupported` 时直接用 `delivery=foreground` 或 UIA；
- `plan`：`{ preferred, click, text, advice }` 的推荐路径，例如 `uia_or_background`、`uia_or_foreground`、`screenshot_then_foreground`、`elevated_required`；
- `cloaked`：DWM cloaked 状态整数，读不到时为 `null`；
- `otherVirtualDesktop`：窗口是否位于其他虚拟桌面，读不到时为 `null`。

`elevated=false`（默认）走 `SessionAgent`，代理管理员时使用 linked limited token 结束普通进程，没有则用代理令牌；失败不回退主进程。`elevated=true` 由主进程执行：启动用临时计划任务以最高令牌运行，结束用主进程管理员令牌，默认需要授权。提权启动 10 秒内无法确认 PID 时返回 `processId=null` 和 `warning`，可用 `desktop_process_list` 查找。没有普通权限令牌时 `elevated=false` 实际仍以管理员执行，返回 `elevated=true` 和 `warning`。

### 剪贴板

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_clipboard_read` | 读取子会话 Unicode 文本 | 无 |
| `desktop_clipboard_write` | 替换子会话 Unicode 文本 | `text` |

只支持文本，不支持图片、文件列表等格式；写入最多 1,000,000 字符；读写固定在 STA 控制线程按顺序执行。

## 工作方式

```text
MCP 客户端
  │ POST http://127.0.0.1:<端口>/mcp/<随机令牌>
  ▼
DesktopTwin 主进程（环回、Host/Origin、路径令牌、可选 Bearer）
  ├─ 会话工具 / RDP 截图 / 管理员终端：主进程直接执行
  ▼
当前用户管理员专属命名管道（长度前缀 + JSON）
  ▼
RDP 子会话中的 SessionAgent（默认管理员）
  │ SendInput / UIA / Clipboard / Process API
  ▼
分身桌面
```

`SessionAgent` 只在子会话格式的会话中启动，在普通主会话会自行退出。管理员代理启动失败时改用普通权限并托盘通知；管理员管道只允许同用户高完整性客户端，降级代理保留当前用户 ACL。会话工具、`transport=rdp` 截图、`terminal_exec` 和 `elevated=true` 进程操作由主进程直接执行，因此代理未就绪时也能管理会话或执行终端。

## 安全模型

- **默认关闭**，必须由用户在 DesktopTwin 菜单显式启用。
- **仅 IPv4 环回**：监听 `127.0.0.1`，不监听 `0.0.0.0`、IPv6 或局域网。
- **随机路径令牌**：256 位随机令牌；不知道 URL 不能进入处理流程。
- **令牌独立存储**：`%LocalAppData%\DesktopTwin\Secrets\mcp-token.json`；目录/文件 ACL 为 `Administrators`/`SYSTEM` 完全控制、当前用户只读，不继承父目录权限；普通客户端可读令牌但不能改令牌或提权开关。
- **提权授权**：`terminal_exec`/`process_launch` 的 `elevated=true` 和 `process_kill` 的主进程管理员路径默认弹授权；可勾选“不再询问”或开启「自动允许MCP提权」。内置 Administrator 或关闭 UAC 时跳过授权并记录日志。
- **工具注解**：`tools/list` 返回 `readOnlyHint`、`destructiveHint`、`idempotentHint`、`openWorldHint`；客户端可据此确认。
- **精确 Bearer 校验**：带错认证头会被拒绝；不带认证头时仍依赖随机 URL 路径，便于只配 URL 的客户端。
- **Host / Origin 校验**：拒绝非环回主机名和外部网页来源，降低 DNS rebinding/跨站调用。
- **命名管道认证**：管理员代理管道 ACL 只给 `Administrators`/`SYSTEM`，要求同用户高完整性；每次连接还校验同会话，并用 32 字节随机挑战做 HMAC-SHA256；管道名含随机部分。
- **资源限制**：HTTP 请求体和主进程到分身的控制请求各最多 8 MiB，管道响应 64 MiB；HTTP 请求头 32 KiB；请求执行、认证前并发和管道读取有独立上限。
- **不暴露令牌**：状态栏只显示地址和端口，复制配置才写剪贴板。
- **浏览器调试端口无认证**：本机任何进程可控制；这些工具不限制参数，因为分身内本就能直接启动 `msedge.exe`。用完关闭浏览器。

这些措施保护 MCP 端点，但**不是安全沙盒**：MCP 和分身仍使用同一 Windows 账户、配置文件和文件权限；拿到令牌的受信客户端本来就能在分身里启动程序并访问同一用户文件。只把令牌交给可信客户端。

## 隔离边界

- **键鼠隔离**：注入只发生在子会话 `SessionAgent`，不调用主会话输入 API；MCP 启动时尝试进入观看模式。控制模式下 RDP ActiveX 可能把远程指针联动到本机光标，需要完全隔离时保持观看模式。
- **窗口/进程隔离**：列表、启动、聚焦、关闭和结束以子会话为上下文；进程额外按 `SessionId` 校验。
- **RDP 画面**：`agent` 在子会话截图；`rdp` 捕获 RDP 控件窗口并裁剪，不含宿主桌面其他窗口；`viewport` 不改变窗口状态，`native` 可能临时调整尺寸并恢复可见性。
- **剪贴板**：目标为子会话剪贴板。默认启用「关闭剪贴板同步」：启用 MCP 时尽力关闭 RDP 剪贴板重定向并尝试读回确认，已连接时补结束子会话内的 `rdpclip`；读回或结束失败只记日志，不阻断连接/重连，主/子剪贴板同步可能保留。取消勾选后开启 MCP 不再尝试隔离，切换时通过 RDP 重连尽力恢复主/子剪贴板同步。
- **尽力而为**：隔离与功能设置开关（剪贴板、外壳、启动项、观看模式、RDP 设置重连、MCP 启动时的代理同步等）失败时只记录日志，不回退已保存设置，也不阻断分身启动、重连或 MCP 监听。
- **可操作范围**：锁屏、安全桌面、UAC 安全提示和受保护窗口可能拒绝输入或截图，这是 Windows 机制。

## 排查

| 现象 | 处理 |
| --- | --- |
| 「MCP 控制未启用」 | 勾选 **启用 MCP 桌面控制** |
| 「MCP 服务未运行」 | 查看日志和端口冲突；重新勾选以重新监听 |
| 「等待分身桌面连接」 | 先连接分身；子会话必须存在且已登录 |
| 「正在启动分身代理」 | 等待几秒；仍不消失时重连分身或查看代理安装日志 |
| `agent_unavailable` | 子会话或控制管道未就绪；确认状态为「MCP 已就绪」 |
| `agent_version_mismatch` | 代理旧版本；重连会话或部署代理，确保 `agentApiVersion` ≥ `requiredAgentApiVersion` |
| `background_unavailable` / `background_not_supported` | 目标窗口类不支持后台投递，或该动作没有后台实现；改用 `delivery:"foreground"` 或 UIA 元素操作 |
| `background_occluded` / `click_obscured` / `drag_obscured` / `scroll_obscured` | 目标被遮挡；先 `desktop_window_focus`，或改用 `delivery:"background"` |
| `blocked_by_modal_dialog` | 目标窗口有模态对话框；先处理 `details.dialog` 指向的对话框 |
| `ambiguous_window_target` | 匹配到多个窗口；用 `processId` 或更精确的 `className`/`titleContains` |
| `frame_stale` | 帧对应的窗口已移动/缩放或关闭；重新 `desktop_observe` 或截图后再操作 |
| `input_busy` | 输入队列已满或前一个输入尚未完成；等待后重试 |
| `input_timeout` / `operation_timeout` | 输入或操作超过代理截止时间；重新 observe 后再决定是否重试 |
| `operation_conflict` | 同一个 `operationId`/`requestId` 被不同请求体复用；新请求请使用新的 id |
| `focus_changed` | `expect.focused`/`expect.receiver` 前置断言不匹配，该步骤未发送输入；按 `actual` 修正焦点或目标窗口 |
| `expect_failed` | 元素不支持 TogglePattern，或 `expect.toggleState` 遇到 indeterminate/不可读状态；重新 observe 或改用其他动作路径 |
| `after_failed` | 步骤已执行但 `after.window` 未在等待时间内满足；用 `desktop_window_list`/`desktop_observe` 检查窗口状态（`requireChange=true` 时旧窗口不算） |
| `paused` | MCP 自动化已暂停；人工接管完成后调用 `desktop_automation_control(action="resume")`，只读工具和会话管理在暂停期间仍可用 |
| `input_not_held` | 对没有按住租约的按键/鼠标按钮传了 `renew=true`；先 `action="down"` 创建租约再续期 |
| `application_conflict` | 带 `profileName` 启动时检测到同一可执行文件已在运行；关闭现有实例，或在接受实例合并风险后显式传 `allowExistingInstance=true` |
| `batch_tool_not_allowed` | `desktop_batch` 不含该工具；终端/会话/浏览器/流程/控制类工具需单独调用 |
| `operation_not_found` | `desktop_status`/`desktop_operation_cancel` 找不到对应 `operationId`，或回执已超过 10 分钟保留期 |
| `procedure_exists` | 流程已存在；开始录制或保存前用 `overwrite=true` 显式允许覆盖，或换一个名称 |
| `rdp_screenshot_disabled` | 未允许 RDP 截图；改用 `transport=agent`，或在「MCP 桌面控制」菜单开启 **允许RDP截图** |
| `procedure_save_failed` | 流程保存失败；检查磁盘/目录权限后重试，或 `desktop_procedure_record_stop(discard=true)` 放弃录制 |
| `window_offscreen` | 先 `desktop_window_focus(ensureVisible=true)` |
| `window_busy` / `window_timeout` | `desktop_window_set` 在独立任务执行但目标窗口 5 秒内未响应，或并发窗口操作已满；稍后重试或检查目标窗口是否无响应 |
| `invalid_coordinates` | 坐标超出虚拟屏幕；用 `desktop_status`/`observe` 获取边界 |
| 截图或输入失败 | 确认未锁屏、不是 UAC 安全桌面，目标未被更高完整性阻止 |
| 代理截图黑屏/空白 | 用 `transport:"rdp"`；需要原始像素加 `scale:"native"` |
| `nativeApplied=false` | 窗口无法调整到分身分辨率；结果仍是当前视口 |
| 遮挡/最小化时不想窗口到前台 | 用 `transport:"rdp", scale:"viewport"` |
| 结束管理员进程 `access_denied` | `elevated=false` 只走代理；改用 `elevated=true` |
| UIA/键鼠 `access_denied` | 目标完整性高于代理；查看托盘是否降级，必要时以管理员启动代理 |
| 提权启动 `processId=null` | 10 秒内未确认 PID；用 `desktop_process_list` 查找 |
| `elevated=false` 返回 `elevated=true` | 没有 linked limited token；结果 `warning` 会说明 |
| 无法读取 `mcp-token.json` | 确认当前用户有读取权限且 ACL 未被改写 |
| 提权一直弹窗 | 开启「自动允许MCP提权」或勾选“不再询问” |
| 终端 `timedOut=true` | 超过 `timeoutMs`，进程树已结束；提高超时或缩短命令 |
| 浏览器 `browser_not_found` | 用 `executablePath` 指定 Edge/Chrome |
| 浏览器 `browser_start_failed` | 120 秒内未等到端口；查看 `profileDir`，首次启动可能较慢 |
| 客户端连不上调试地址 | 必须同机、能访问环回并绕过系统代理；网关转发的客户端不能直连 |
| 客户端连不上 MCP | 确认支持 `type:"http"`、代理未拦截 `127.0.0.1`、令牌未截断 |
| 修改启用状态后工具失效 | 等待代理重启并恢复「MCP 已就绪」 |
| 控制模式下主桌面指针被联动 | RDP 控件行为；需要隔离时保持观看模式 |

## 开发测试

改动 `SessionAgent` 后，运行中的分身仍使用 `C:\ProgramData\DesktopTwin\Agent\DesktopTwin.Agent.exe` 的旧副本：

```powershell
# 以管理员身份运行；停止代理并覆盖 ProgramData 副本
.\scripts\deploy-agent.ps1 -StopApp -StartApp
```

然后 `desktop_session_logoff` → `desktop_session_start`，让新代理带控制管道启动。

真机冒烟（需要 DesktopTwin 运行且 MCP 已启用）：

```powershell
.\scripts\mcp-smoke.ps1
```

脚本检查工具体系、启动记事本、调用 `observe`/`act`、验证中文输入和截图；默认注销本次会话，`-KeepSession` 保留，`-SkipUiFlow` 跳过 UI。

CLI 调试：

```powershell
.\scripts\desktopctl.ps1 -List
.\scripts\desktopctl.ps1 -Tool desktop_observe -Arguments '{"format":"jpeg","maxWidth":1024}'
.\scripts\desktopctl.ps1 -Tool desktop_screenshot -Arguments '{"windowId":123,"format":"jpeg"}' -SaveImages C:\temp\shots
```

相关实现：`McpLoopbackServer.cs`、`McpProtocolHandler*.cs`、`McpToolCatalog.cs`、`McpHostController.cs`、`McpTokenStore.cs`、`ChildSessionTerminalRunner.cs`、`RdpWgcCapture.cs`、`SessionAgent*.cs`。
