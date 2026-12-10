# MCP 桌面控制

DesktopTwin 可以把「分身桌面」包装成一个本机 MCP 服务，让支持 Streamable HTTP 的 MCP 客户端截图并操作 RDP 子会话。

核心保证：MCP 不向主桌面发送任何鼠标或键盘输入。移动、点击、拖拽、滚轮、文本、按键和热键全部由运行在 RDP 子会话里的 `SessionAgent` 执行。MCP 启动时会尝试进入观看模式，避免内嵌 RDP 控件把分身里的远程指针位置联动回主会话光标；无法确认观看模式时只记录日志，不阻止 MCP 启动。之后仍可手动切回控制模式，但控制模式下的指针联动由 RDP 控件本身带来。

> 这里的「分身桌面」指 DesktopTwin 用 `WTSEnableChildSessions` 创建、再通过内置 RDP 控件连接的 Windows 子会话，不是同一个登录会话里的普通虚拟桌面。

## 启用

1. 启动 DesktopTwin，并先让分身会话连接成功。
2. 打开 **设置 → MCP 桌面控制**。
3. 勾选 **启用 MCP 桌面控制**。
4. 菜单下方会显示监听状态；显示「MCP 已就绪」后，点击 **复制 MCP 客户端配置**。
5. 把复制出的 JSON 粘贴到受信任的 MCP 客户端配置中，然后重启或刷新客户端。

MCP 默认关闭。端口默认是 `39721`；如果该端口已被占用，DesktopTwin 会自动使用系统分配的端口，复制出的配置里始终是实际地址。下次启动会优先复用已保存的端口。

如果只打开了 MCP、没有启用 UU 视角切换，DesktopTwin 仍会自动安装并在分身会话里启动 `SessionAgent`。MCP 监听本身可以先启动，但分身未连接或代理未就绪时，工具调用会返回 `agent_unavailable`。

## 客户端配置

「复制 MCP 客户端配置」生成的格式如下，地址、令牌和端口以实际复制结果为准：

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

不要把令牌写入公开仓库、截图或聊天记录。令牌等同于本机分身桌面的控制权限。

服务只接受发往 `127.0.0.1` 的 IPv4 环回请求，不是局域网或公网服务。端点接收 JSON-RPC 2.0 的 HTTP `POST`，支持：

- `initialize`
- `notifications/initialized`
- `ping`
- `tools/list`
- `tools/call`
- `resources/list`、`prompts/list`（返回空列表）

服务按请求—响应方式返回 JSON，不提供服务器主动推送的 SSE 事件流。若本机代理软件拦截了环回请求，请把 `127.0.0.1` 加入 `NO_PROXY`。

手动检查端点时可以在 `cmd.exe` 中执行（把两个占位符替换成配置中的值；PowerShell 需要把行尾的 `^` 换成反引号）：

```bat
curl.exe -s http://127.0.0.1:39721/mcp/<随机令牌> ^
  -H "Content-Type: application/json" ^
  -H "Authorization: Bearer <随机令牌>" ^
  -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}"
```

## 工具

共 47 个工具。截图区域、鼠标坐标和窗口坐标都属于分身桌面的坐标系。

### 高层闭环

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_observe` | 一次返回会话信息、前台窗口、焦点元素、窗口列表、UIA 树和截图，并返回 `snapshotId`、`frameId` 和坐标映射 | 可选 `windowId`、`includeScreenshot`、`includeImage`、`includeUia`、`includeWindows`、`includeFocus`、`diffFromSnapshotId`、`diffOnly`、`query`、`collapse`、`collapseThreshold`、`maxDepth`、`maxNodes`，以及截图参数 |
| `desktop_act` | 在分身桌面按顺序执行多个动作，并验证是否生效 | `steps`；可选 `windowId`、`snapshotId`、`frameId`、`focusFirst`、`ensureForeground`、`verify`、`evidence`、`settleMs`、`screenshotAfter` 和截图参数 |
| `desktop_wait_until` | 等待窗口、UIA 元素或进程出现 | `window`（`titleContains`/`className`/`processId`）、`element`（`name`/`automationId`/`className`/`controlType`，可用 `windowId` 限定窗口）、顶层 `processId` 至少一个；可选 `timeoutMs`、`intervalMs` |
| `desktop_status` | 汇总会话状态、代理是否可用、桌面几何、后台操作和警告 | 可选 `operationId` |
| `desktop_doctor` | 诊断版本、会话、代理、日志目录、最近截图/UIA 耗时和最近工具调用 | 无 |

`desktop_observe` 是推荐的入口：一次调用同时拿到会话尺寸、前台焦点、窗口、UIA 元素和截图，减少客户端连续调用多个工具。`foregroundWindowId` 和 `focusedElement` 用来说明当前输入会进入哪个窗口/控件。指定 `windowId` 且没有给 `left/top/width/height` 时，截图会裁剪到该窗口的**客户区**（与 `windowId` 输入坐标一致），`coordinateSpace.window` 给出客户区 `left/top/width/height`、实际截图区域 `imageLeft/imageTop/imageWidth/imageHeight`、`client=true` 和是否被屏幕边界裁剪的 `clipped`；窗口超出虚拟屏幕时只截可见部分。截图被 `maxWidth/maxHeight` 缩小后，用 `coordinateSpace.imageToScreenX/Y` 把图像坐标换算回屏幕坐标。

`snapshotId` 默认缓存 5 分钟。带 `diffFromSnapshotId` 时只返回新增/变化/删除的 UIA 元素：`uia.diff=true`，`uiaDiff.added/changed/removed` 给出增量，`uia.nodes` 省略；基础快照过期或不在缓存时返回完整 `uia` 并附带 `warnings`。`diffOnly=false` 可同时返回完整树和增量。

`query` 只保留名称、AutomationId、类名或控件类型包含该子串的元素及其祖先，`uia.matched` 给出命中数；`query` 与 `diffFromSnapshotId` 不能同时使用。`collapse` 默认 `true`，同层同控件类型超过 `collapseThreshold`（默认 12）时只保留前若干个，并在父节点写 `collapsed:[{controlType,total,kept}]`，`uia.collapsedSiblings` 给出被折叠数量；需要完整树时传 `collapse:false`。`includeImage=auto` 只在没有 `query`/`diffFromSnapshotId` 时附带截图，`always`/`never` 可显式控制。

截图成功后返回 `frameId` 和 `frameTtlMs`（默认 5 分钟）。`frameId` 绑定截图时的窗口客户区和桌面几何；把它传给 `desktop_act` 时，如果窗口移动/缩放、分辨率变化或帧过期，会返回 `frame_expired`/`frame_stale`，而不是继续用旧坐标。`clickable=false` 表示这是显式区域截图，图像坐标只覆盖该区域。

`desktop_act` 的 `steps` 每项是带 `action` 的对象：

| 动作 | 参数 |
| --- | --- |
| `click` | `x`、`y`，或 `elementId`；可选 `button`、`clicks`、`holdMs` |
| `type` | `text`；可选 `mode`、`elementId` |
| `key` | `key`；可选 `keyAction`（press/down/up）、`repeat`、`holdMs` |
| `hotkey` | `keys`；可选 `holdMs` |
| `scroll` | `x`、`y`、`delta`；可选 `horizontal` |
| `drag` | `fromX`、`fromY`、`toX`、`toY`；可选 `button`、`durationMs`、`steps`、`holdMs` |
| `mouse_button` | `actionName`：`down`/`up`；可选 `button` |
| `invoke` | `elementId`；可选 `action` |
| `set_value` | `elementId`、`text` |
| `focus` | `windowId`，或使用顶层的 `windowId` |
| `wait` | `milliseconds`（0–10000） |

失败时返回已经完成的步骤和 `failedStep`，不会继续执行后续动作。每个成功步骤带 `effect`：

| effect | 含义 |
| --- | --- |
| `verified` | 读回值、焦点或前台窗口确实发生变化 |
| `unverified` | 动作已发送，但没有观察到预期变化，或读不到用于验证的状态 |
| `dispatched` | 已发送且无法通用验证；不要把它当成“已经确认生效” |
| `unknown` | 动作已发送，但目标状态和局部画面都没有变化；结果可能发生在采样范围之外 |
| `failed` | 代理明确报错（步骤失败时使用） |

`verify` 默认 `auto`：

- `set_value` 和带 `elementId` 的 `type` 会读回元素文本比对；
- 带 `windowId` 的 `type` 会比较动作前后的焦点元素文本；
- `click` 比较前台窗口和焦点元素是否变化；
- `key`/`hotkey` 只能确认前台窗口没有丢失，通常返回 `dispatched`；
- `strict` 模式下 `unverified`/`unknown` 会作为失败并停止后续步骤；
- `none` 关闭额外读取，只返回 `dispatched`/`completed`。

带 `windowId` 且 `focusFirst=true`（默认）时，先激活窗口；每个键盘步骤前还会确认目标窗口仍是前台。`ensureForeground=false` 且目标窗口不是前台时返回 `focus_lost`，不会把文本打进当前焦点窗口。`settleMs` 会轮询前台窗口、焦点元素和文本，连续两次采样一致才继续验证（最多等待指定毫秒数）。`ensureVisible=true` 会在聚焦前把完全或部分在屏幕外的窗口移回可见区域；窗口比桌面还大时改为最大化。带 `snapshotId` 时会校验快照是否过期，并在未给 `windowId` 时复用快照记录的窗口。`screenshotAfter=true` 会在动作序列结束后附带截图，并支持与 `desktop_screenshot` 相同的 `format/quality/maxWidth/maxHeight/includeCursor` 参数。

`evidence` 默认 `auto`：只对 `click`/`invoke` 读回目标控件状态，必要时再截一张局部图对比；`full` 对所有带元素或坐标的动作收集证据；`none` 关闭。返回 `evidence.element`（前后状态、`changed`、`verified`）和 `evidence.visual`（区域、前后哈希、`changed`、`changedRatio`）。目标状态或局部画面发生变化时会把 `dispatched`/`unverified` 提升为 `verified`；都没有变化时返回 `unknown` 并给出 `unknownReason`。`delivery=background` 或 `verify=none` 时默认不收集证据。

`click`/`invoke`/`set_value`/`type` 还可以不传 `elementId`，改用 `name`、`automationId`、`className`、`controlType` 加可选 `index`（0 起）现场查找；命中多个时返回 `resolvedElement`，越界返回 `element_index_out_of_range` 和 `candidates`。`desktop_uia_find` 本身也支持 `index`，并在返回中带 `selected`/`candidateCount`。

`detectWindows` 默认 `true`：act 开始前记录窗口基线，click/invoke 成功后枚举同进程或 `ownerWindowId` 指向目标窗口的新窗口，写到该步骤的 `newWindowCandidates`（`windowId`/`title`/`className`/`processId`/`ownerWindowId`）。不需要时设 `false`，可少一次窗口枚举。

目标窗口已最小化且 `delivery=background` 时，click/type 仍会尝试，但结果里会带 `warning` 提示可能不生效；需要可靠结果时先 `desktop_window_focus` 或改用 `delivery=foreground`。

`desktop_wait_until` 每 `intervalMs` 轮询一次：`window` 查顶层窗口，`element` 用 UIA 查找并可用 `valueContains`/`valueEquals` 校验元素文本，`process` 用 `{ processId, absent }` 等待进程出现或退出；同时给多个条件时必须同一次轮询全部满足。命中后返回 `matched` 数组以及 `window`/`element`/`process` 和 `elapsedMs`；进程退出时返回 `processAbsent=true` 和 `processId`。超时返回 `wait_timeout`。它用来替代客户端自己 `sleep` 后反复轮询。

`desktop_status` 把会话状态和代理信息合并成一次返回：`session` 来自主进程，`agentAvailable` 和 `agent` 来自分身代理，并给出 `agentCompatible` 和 `requiredAgentApiVersion`。调用返回 `agent_unavailable`、`agent_version_mismatch`、连接异常或截图为空时，先查 `desktop_status`，再决定启动、重连还是重试。

`desktop_doctor` 在同样内容上增加 `version`、`agentApiVersion`、`logDirectory` 和 `metrics`：`lastScreenshot`（宽高、格式、字节数、耗时）、`lastUia`（节点数、是否截断、耗时）、最近 20 次工具调用，以及 `tools`/`totals`（按工具统计调用次数、失败、超时、平均/最慢耗时）。它不会修改任何状态。

工具返回的 JSON 会同时写入 `content[type=text]` 和 `structuredContent`；错误结果的 `structuredContent` 至少包含 `code`、`message` 和 `retryable`。只解析文本的客户端仍可照常工作。

### 操作录制与回放

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_procedure_record_start` | 开始录制 | `name`；可选 `description`、`overwrite`、`captureText`、`redactPasswords` |
| `desktop_procedure_record_stop` | 停止并保存 | 无 |
| `desktop_procedure_list` | 列出流程 | 无 |
| `desktop_procedure_get` | 读取流程 JSON | `name` |
| `desktop_procedure_delete` | 删除流程 | `name` |
| `desktop_procedure_run` | 执行流程 | `name`；可选 `parameters`、`dryRun`、`speed`、`stopOnUnverified`、`ensureVisible` |

录制范围（v1）：

- `desktop_process_launch`
- `desktop_wait_until`
- `desktop_window_focus`
- `desktop_act` 的 click/type/key/hotkey/scroll/drag/mouse_button/invoke/set_value/focus
- 低层鼠标/键盘、终端、会话、观察/截图工具不录制

每个 act 步骤会保存窗口锚点（标题/类名）和 UIA 元素锚点（automationId/name/className/controlType）。回放时重新查找当前窗口和元素；找不到或不唯一会以 `procedure_resolve_failed` 停止，不会猜测。

示例：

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

说明：

- 默认 `captureText=full`，明文记录文本，支持 `{{参数}}` 占位符；
- `captureText=redact` 会记录为 `{{text}}`；
- 默认不判断密码字段；只有 `redactPasswords=true` 时才读取 UIA `isPassword`，命中时记录为 `{{password}}`；
- `dryRun=true` 只解析窗口/元素；如果窗口要由前面的 `launch` 创建，后续步骤返回 `deferred=true`；
- `stopOnUnverified=true`（默认）遇到 `effect=unverified` 或 `unknown` 会停止；
- 回放保留每个步骤录制时的 `delivery`，后台操作仍不抢焦点；
- 流程保存到 `%AppData%\DesktopTwin\procedures\<name>.json`，名称只允许字母、数字、`_`、`-`，最多 64 字符；
- 单文件最大 1 MiB，最多 200 步。

### 会话管理

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_session_status` | 查询连接状态、会话号、会话是否存在、静音、分辨率、观看/控制模式 | 无 |
| `desktop_session_start` | 按「启动并连接」的完整流程启动分身 | 无 |
| `desktop_session_logoff` | 断开 RDP 并注销分身会话 | 无 |
| `desktop_session_disconnect` | 只断开 RDP，保留分身会话和其中的程序 | 无 |
| `desktop_session_reconnect` | 重连已经存在的分身会话 | 无 |
| `desktop_session_set_muted` | 静音或恢复分身声音（通过重连生效） | `muted` |
| `desktop_session_set_resolution` | 修改分身分辨率（通过重连生效） | `width`、`height` |
| `desktop_session_set_input_mode` | 切换观看/控制模式 | `mode`：`watch` 或 `control` |

`desktop_session_start` 与界面按钮共用启动项恢复、代理同步和首次告知流程；`desktop_session_reconnect` 只重连已有会话，不会新建会话。修改静音或分辨率会触发 RDP 重连，返回结果里的 `applying=true` 表示重连已经开始，随后可用 `desktop_session_status` 确认。

### 桌面与截图

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_screenshot` | 截取整个分身桌面、指定区域或某个窗口的客户区，返回 PNG 或 JPEG；支持区域放大和网格 | `windowId` 或 `left`/`top`/`width`/`height`；可选 `format`、`quality`、`maxWidth`、`maxHeight`、`maxBytes`、`includeCursor`、`zoom`、`grid`、`transport`、`scale` |

`desktop_screenshot` 的 MCP 结果是 `image` 内容，同时附带宽高和截图元数据的文字说明。区域必须完整落在分身虚拟屏幕内。返回的 `structuredContent` 包含 `frameId`、`frameTtlMs`、`clickable` 和 `coordinateSpace`（图像矩形、坐标换算比例、捕获区域；窗口截图还带窗口客户区）。`clickable=false` 表示这是显式区域截图，图像坐标只覆盖该区域，不代表整窗可点击。

截图格式和尺寸：

- `format`：`png`（默认，适合精确文字）或 `jpeg`；
- `quality`：JPEG 质量 1–100，默认 80；`1280×720` 的 JPEG 通常只有几十 KB；
- `maxWidth`/`maxHeight`：只缩小不放大，保持比例；缩小后返回 `screenWidth`、`screenHeight`、`scaleX`、`scaleY` 和 `downscaled=true`；
- `maxBytes`：图片字节预算（1 KiB–20 MiB）。代理截图会自动先降 JPEG 质量、再缩小尺寸来满足预算，并返回 `bytes`、`budgetMet`、`budgetScaled`；`transport=rdp` 只能返回 `budgetMet=false` 和警告，需要更小图片时请降低 `maxWidth/maxHeight` 或改用代理截图。
- `includeCursor`：在截图上叠加光标十字标记，并返回 `cursor` 坐标；`transport=rdp` 无法读取子会话光标，会附带 `warning`。
- `zoom`：1–8 倍最近邻放大，适合小按钮、自绘界面和坐标校准；放大后返回 `zoom`、`screenWidth`、`screenHeight`、`scaleX/scaleY`，`scaleX = 屏幕像素 / 图像像素 = 1/zoom`。建议配合显式区域使用，缩放后总像素不得超过 1600 万；`transport=rdp` 不支持 `zoom/grid`，会返回 `invalid_arguments`。
- `grid`：每 10 个**屏幕像素**画一条红色网格线，返回 `gridStep`（图像像素步长）和 `gridStepScreen=10`；和 `zoom` 一起用时网格间距会随放大倍数调整。`maxWidth/maxHeight` 会先缩小再放大，可能让网格和文字变糊，精确放大时不要同时设置。

给 `windowId` 且没有给区域时，截图裁剪到窗口客户区；窗口部分在屏幕外时只截可见部分，完全在屏幕外时返回 `window_offscreen`，可先用 `desktop_window_focus(ensureVisible=true)` 移回屏幕。

`transport`：

| 值 | 行为 |
| --- | --- |
| `agent`（默认） | 分身端 GDI 截图，速度最快 |
| `rdp` | Windows.Graphics.Capture 捕获 RDP 控件所在顶层窗口，再裁剪控件区域 |
| `auto` | 先代理；只有 `scale=native` 时，失败或整图纯黑才回退 RDP |

> Windows Server：核心 MCP 工具和 `transport=agent` 可用；`transport=rdp` 依赖 Windows.Graphics.Capture，需要 Windows Server 2019 或更高版本。Server 2016 请使用 `transport=agent`。

`scale`（仅 `rdp` 有效）：

| 值 | 行为 |
| --- | --- |
| `viewport`（默认） | 截当前可见画面，不改变窗口 |
| `native` | 临时把控件调整到分身分辨率，返回 1:1 画面；成功后不主动回滚窗口尺寸 |

区域坐标会根据显示模式映射：自适应缩放时按比例换算；1:1 显示时桌面像素与控件像素一一对应。1:1 且窗口小于桌面时，全桌面请求只返回当前可见视口并附带 `warning`，超出可见视口的区域会返回错误。

`rdp` 截图只截 RDP 控件区域，不包含宿主桌面其他窗口。实测：

- 窗口大于屏幕、部分在屏幕外时，WGC 仍能拿到完整顶层窗口表面，`native` 可以得到完整 1:1 画面；
- 登录成功后会预热一个常驻 WGC 会话；窗口被其他窗口遮挡、最小化或隐藏时，`viewport` 截图复用该会话，**不会把窗口拉到前台**，也不会改变最小化/隐藏状态；
- `native` 需要重新建立 1:1 尺寸，窗口最小化/隐藏时会临时无激活显示/还原，结束后恢复可见性状态；可见但被遮挡时不需要拉到前台；
- 如果第一次截图时窗口已经不可见且没有预热会话，仍需要临时显示一次；
- Windows.Graphics.Capture 不能直接捕获子窗口，所以实现捕获的是主窗口再裁剪；
- 受 `WDA_EXCLUDEFROMCAPTURE`/DRM 保护的表面仍可能黑屏，这是系统级限制，不是截图通道能绕过的。

### 鼠标

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_mouse_move` | 移动分身桌面的鼠标指针 | `x`、`y`；可选 `windowId`、`activate` |
| `desktop_mouse_click` | 移动到坐标并点击 | `x`、`y`；可选 `button`、`clicks`、`holdMs`、`delivery`、`windowId`、`activate` |
| `desktop_mouse_drag` | 按住按钮从一点拖到另一点 | `fromX`、`fromY`、`toX`、`toY`；可选 `button`、`durationMs`、`steps`、`holdMs`、`windowId`、`activate` |
| `desktop_mouse_scroll` | 在指定位置滚动 | `x`、`y`、`delta`；可选 `horizontal`、`windowId`、`activate` |
| `desktop_mouse_button` | 只按下或释放鼠标按钮，不移动指针 | `action`：`down`/`up`；可选 `button` |

鼠标按钮为 `left`、`right` 或 `middle`。点击次数为 1–3 次，拖拽时长为 0–10000 毫秒；`holdMs` 控制按下到释放之间的停留，`steps` 控制拖拽插值步数。需要跨多次调用拖拽时，用 `desktop_mouse_button` 先 `down`、再移动、最后 `up`。

所有鼠标工具支持可选的 `windowId` 和 `activate`：

- 带 `windowId` 时，`x`/`y`（拖拽是 `fromX/fromY/toX/toY`）按该窗口**客户区坐标**解释，必须落在客户区内；
- 最小化窗口会先恢复；`activate=true`（默认）会先切换到前台，`activate=false` 只换算坐标、不改变焦点；
- 返回结果包含换算后的 `screenX`/`screenY`（拖拽为 `fromScreenX/fromScreenY/toScreenX/toScreenY`）和 `windowId`；
- 不带 `windowId` 时仍是分身桌面的绝对屏幕坐标。

### 键盘

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_keyboard_type` | 向分身桌面当前焦点窗口或 UIA 元素输入文本 | `text`；可选 `mode`、`elementId`、`delivery`、`windowId`、`activate` |
| `desktop_keyboard_key` | 按下、松开或持续按住一个键 | `key`；可选 `action`、`repeat`、`holdMs`、`windowId`、`activate` |
| `desktop_keyboard_hotkey` | 发送组合键 | `keys`；可选 `holdMs`、`windowId`、`activate` |

`desktop_keyboard_key` 的 `action` 为 `press`（默认）、`down` 或 `up`，`repeat` 为 1–100 次，`holdMs` 控制按下到释放的停留。热键示例：`["ctrl", "shift", "esc"]`、`["alt", "f4"]`；最后一项是主键，不能是修饰键。`desktop_keyboard_type` 单次最多 100,000 个字符。

`desktop_keyboard_type` 的输入方式：

| `mode` | 行为 |
| --- | --- |
| `auto`（默认） | 给了 `elementId` 时先尝试 UIA `ValuePattern`；元素不支持时回退到 Unicode SendInput。只读、失效等错误不会回退 |
| `uia` | 必须给 `elementId`，用 `ValuePattern` 写入 |
| `clipboard` | 写入子会话剪贴板后发送 `Ctrl+V`，适合中文/IME、Electron 和部分浏览器输入；会尽量恢复原剪贴板文本 |
| `unicode` | 逐字符 Unicode SendInput，与旧行为一致 |

键盘工具也支持可选 `windowId` 和 `activate`：带 `windowId` 时先恢复并（默认）激活该窗口，再发送文本或按键；`mode=uia` 直接写元素，不需要前台焦点。`desktop_act` 的 `click` 支持 `x`/`y`（绝对屏幕坐标）或 `elementId`；`type` 可直接给 `elementId`。带顶层 `windowId` 且 `focusFirst=true`（默认）时只激活窗口，不会把最大化窗口退回普通尺寸。

### 后台输入

`delivery=background` 用于不抢焦点操作：

- 点击：`desktop_uia_invoke(action=click)` 或 `desktop_mouse_click(windowId, ...)`；
- 文本：`desktop_keyboard_type(elementId, ...)` 或 `desktop_act type elementId`；
- 背景输入优先 UIA `ValuePattern`；没有 ValuePattern 时回退 `PostMessage`，但只可靠支持 ASCII；
- 非 ASCII 文本且元素没有 ValuePattern 时返回 `background_not_supported`，避免写入乱码；请改用前台输入或支持 ValuePattern 的元素；
- 键和热键暂不支持 `background`；
- 后台点击不改变焦点，通常只能标记 `dispatched`；后台文本可通过 UIA 回读验证为 `verified`/`unverified`；
- 目标窗口已最小化时，后台 click/type 仍会尝试，但结果会带 `warning`；实测文本通常仍能写入（ValuePattern/PostMessage），点击可能无效；
- `desktop_act` 使用 `delivery=background` 时 `focusFirst` 默认自动关闭。

后台输入的实际兼容性（来自真机验证，供选择策略）：

| 场景 | 后台 click | 后台 type | 建议 |
| --- | --- | --- | --- |
| Win32 标准控件（记事本等） | 可用 | 可用（含最小化，ValuePattern/ASCII PostMessage） | 优先 UIA |
| Chromium/Electron 页面 | 不可靠 | PostMessage 通常无效，ValuePattern 视控件 | 用 `foreground` 或 CDP |
| 最小化窗口 | 可能无效，返回 `warning` | 通常可写入，返回 `warning` | 需要可靠结果先 `desktop_window_focus` |
| 中文/Unicode 且无 ValuePattern | — | 返回 `background_not_supported` | 前台输入或 UIA |
| 管理员窗口 | UIPI 可能拒绝 | 同左 | `elevated=true` 或前台 |

鼠标和键盘工具只走子会话内的 `SessionAgent`，不支持 RDP 传输：

- 支持完整 Unicode；
- 不受宿主窗口缩放、滚动条、遮挡、最小化或隐藏影响；
- `SessionAgent` 默认以当前用户的管理员令牌运行，可以向同一用户的管理员窗口发送输入；
- 如果代理启动失败并降级为普通权限，管理员窗口的输入仍会被 UIPI 拦截，主界面会提示一次。

### UI Automation

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_uia_tree` | 读取窗口的 UIA 树 | 可选 `windowId`、`maxDepth`、`maxNodes` |
| `desktop_uia_find` | 按名称、AutomationId、类名或控件类型查找元素；可用 `index`（0 起）选同名项 | 至少一个条件；可选 `windowId`、`index`、`maxResults` |
| `desktop_uia_get` | 读取元素属性、屏幕区域和支持的模式 | `elementId` |
| `desktop_uia_invoke` | 执行 Invoke/Select/Toggle/Expand/Collapse/Focus/Click | `elementId`；可选 `action`、`delivery` |
| `desktop_uia_set_value` | 通过 ValuePattern 写入文本 | `elementId`、`text` |
| `desktop_uia_get_text` | 通过 TextPattern/ValuePattern/名称读取文本 | `elementId`；可选 `maxLength` |

`windowId` 省略时使用分身桌面的前台窗口。`desktop_uia_tree` 和 `desktop_uia_find` 返回的 `elementId` 在代理进程内缓存 5 分钟；代理重启或窗口关闭后需要重新读取。`SessionAgent` 以管理员权限运行时可以读取和操作同一用户的管理员窗口；代理降级为普通权限后，管理员窗口的 UIA 和输入会被 UIPI 拦截并返回 `access_denied`。

### 终端

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_terminal_exec` | 在分身会话里执行命令并返回合并输出和退出码；`async=true` 时后台执行 | `command`；可选 `workingDirectory`、`timeoutMs`、`elevated`、`async` |
| `desktop_terminal_stop` | 取消后台终端操作 | `operationId`；可选 `waitMs`（默认 2000） |

命令通过临时计划任务在目标会话中启动；`elevated=true` 使用最高可用令牌，因此即使分身端代理是普通权限也能执行管理员命令。`elevated=true` 默认需要用户在桌面授权窗口中确认，除非在 MCP 菜单中开启「自动允许MCP提权」；内置 Administrator 或关闭 UAC 时没有普通权限令牌，会直接放行并记录日志。输出按 OEM 代码页解码，单次最多返回 200,000 个字符；超时后会结束整棵进程树。`timedOut=true` 表示命令被超时终止，`exitCode=-1` 表示没有拿到有效退出码。命令是真正的终端执行能力，只应把 MCP 令牌交给可信客户端。

后台执行：

```text
desktop_terminal_exec {"command":"ping -n 60 127.0.0.1","async":true}
→ {"operationId":"op-...","state":"running"}
desktop_status {"operationId":"op-..."}   → running/completed/failed/cancelled + output
desktop_terminal_stop {"operationId":"op-...","waitMs":2000}
```

- 同时最多 **10 个**后台终端操作；
- 完成后保留 10 分钟，最多保留 32 个；
- `desktop_terminal_stop` 只取消 `async=true` 启动的终端操作，并请求结束进程树；返回 `cleanup=requested` 或 `pending`，不声称清理已确认；
- 同步 `desktop_terminal_exec` 没有 operationId，不能从另一个请求停止；
- 应用退出时无法保证子会话命令已清理，重要任务请使用较短 `timeoutMs` 并主动 `desktop_terminal_stop`。

### 浏览器调试

DesktopTwin 只负责启动、列出和关闭浏览器，不实现 CDP 中转。启动后把调试地址交给客户端，由客户端自己用 HTTP/WebSocket 连接 Chrome DevTools Protocol。

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_browser_launch` | 在分身会话里启动 Edge/Chrome，等待调试端口就绪并返回地址；`restart=true` 时按 `browserId` 关闭后重启 | 可选 `browser`（`auto`/`edge`/`chrome`）、`executablePath`、`headless`（默认 `false`）、`url`、`urls`、`windowSize`、`profileDir`、`port`（默认 `0`）、`extraArguments`、`browserId`、`restart` |
| `desktop_browser_list` | 列出 DesktopTwin 管理的浏览器及状态、PID、端口、profile 和调试地址 | 无 |
| `desktop_browser_close` | 关闭浏览器；`force=false` 先尝试正常关窗，再结束进程树 | `browserId`；可选 `force`、`deleteProfile` |

启动成功后返回：

```json
{
  "browserId": "br-99d5d996c504",
  "browser": "edge",
  "state": "running",
  "pid": 9740,
  "port": 58367,
  "headless": true,
  "version": "Edg/158.0.4370.61",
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

- 启动使用 `--remote-debugging-port=0 --user-data-dir=<profile>`，同时附加 `--remote-allow-origins=*`、`--no-first-run`、`--no-default-browser-check`；`headless=false` 时带窗口，需要隐藏时显式传 `true`。
- 启动后等待 `DevToolsActivePort` 并请求 `/json/version` 校验，最多 120 秒。新建 profile 或浏览器更新后首次启动通常需要二三十秒，分身会话负载高时可能更久；超时返回 `browser_start_failed` 并结束进程树，同时返回 profile 路径。
- 默认 `port=0` 让浏览器自动分配端口；固定端口已被占用返回 `browser_port_in_use`。
- 默认 profile 是 `%LocalAppData%\DesktopTwin\browser-profiles\default-<browser>`，可以保留登录状态；该 profile 已被运行中的实例占用时，新实例自动改用 `browser-profiles\<browserId>`。显式传入的 `profileDir` 冲突时返回 `browser_profile_in_use`。
- 同时最多管理 **8 个**运行中的实例。实例记录保存在 `%AppData%\DesktopTwin\browsers.json`，应用重启后 `desktop_browser_list` 仍能列出上次启动的浏览器；进程已退出的实例标记为 `exited`，`desktop_browser_close` 可以继续清理记录和 profile。
- `desktop_browser_close` 在 `force=false` 时先向主窗口发送关闭消息，3 秒后仍未退出就结束整棵进程树；`deleteProfile=true` 在进程退出后删除 profile 目录。返回 `portReleased` 和 `profileDeleted`，不会假称删除成功。
- `browser=auto` 依次查找 Edge 和 Chrome 的默认安装路径；也可以用 `executablePath` 指定。
- `extraArguments` 不做白名单，与用户直接在分身里执行 `msedge.exe` 等价；`--user-data-dir` 和 `--remote-debugging-port` 建议只通过 `profileDir`、`port` 参数设置。
- **调试端口没有认证**：本机任何进程都能控制该浏览器。只在本机使用，用完及时 `desktop_browser_close`，不要把端口转发到局域网；能调用这些工具的 MCP 客户端等同于拥有浏览器控制权。
- 返回的 `127.0.0.1` 地址要求客户端与 DesktopTwin 在同一台机器上并能访问环回地址。如果客户端只通过网关转发 MCP 请求，它无法直接连接这个端口，需要在客户端侧做转发或改用同机运行。HTTP 客户端访问环回地址时应绕过系统代理；DesktopTwin 自身的启动校验已禁用代理。

### 窗口与进程

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_window_list` | 列出分身会话的顶层窗口，返回 `bounds`（窗口矩形）、`clientBounds`（客户区）和 `ownerWindowId` | 可选 `includeHidden`、`includeUntitled` |
| `desktop_window_focus` | 聚焦窗口；只有最小化时才还原，不会把最大化窗口退回普通尺寸；`ensureVisible` 可把屏幕外窗口移回可见区域 | `windowId`；可选 `ensureVisible` |
| `desktop_window_close` | 向窗口发送 `WM_CLOSE` | `windowId` |
| `desktop_process_list` | 列出分身会话内的进程 | 可选 `includePath` |
| `desktop_process_launch` | 在分身会话内直接启动可执行程序，可等待窗口出现 | `target`（exe 路径）；可选 `arguments`、`workingDirectory`、`elevated`、`waitForWindow`、`stabilityMs`、`waitTimeoutMs` |
| `desktop_process_kill` | 结束分身会话内的进程 | `processId`；可选 `elevated` |

窗口完成后应用可能弹出保存确认，`desktop_window_close` 不会强制结束它。`desktop_process_launch` 可传 `waitForWindow`（`titleContains`/`className`/`processId`）和 `waitTimeoutMs`，启动成功后等待窗口出现；只有显式传 `stabilityMs>0` 时才要求同一窗口几何持续该毫秒数，默认 0 表示匹配到即返回。结果中附带 `window`、`waitElapsedMs` 和 `windowStable`；超时返回 `window_not_found` 并保留启动结果。窗口与进程操作都会校验目标位于当前子会话；窗口还必须属于当前会话的顶层窗口，启动程序不会经过 Explorer/DDE，文档和 URL 请先在分身内用对应应用打开。进程列表按当前子会话的 session ID 过滤；结束进程时也会再次校验 session ID，并且拒绝结束后台代理自身。

进程操作的权限由 `elevated` 控制：

- `elevated=false`（默认）：走子会话内的 `SessionAgent`。代理以管理员权限运行时，会取当前用户令牌的 linked limited token 结束普通权限进程；没有 limited token 时使用代理自身令牌。结束失败直接返回失败，不会回过头申请主进程管理员授权。
- `elevated=true`：始终由主进程执行。启动通过临时计划任务在分身会话里以最高令牌运行目标程序，结束直接使用主进程管理员令牌；默认需要用户在授权窗口中确认，除非开启「自动允许MCP提权」。内置 Administrator 或关闭 UAC 时没有普通权限令牌，直接放行并记录日志。
- 提权启动会尽力返回 `processId`：主进程在启动前后枚举同会话、同路径的进程并轮询新增 PID；10 秒内无法确认时返回 `processId=null` 和 `warning`，可再用 `desktop_process_list` 查找。
- 如果当前账户没有可用的普通权限令牌（内置 Administrator 或关闭 UAC），`elevated=false` 实际仍以管理员权限执行；返回 `elevated=true` 并附 `warning`，不会假装已经降权。
- 仍然拒绝结束 `DesktopTwin.Agent.exe` 自身和宿主进程。

### 剪贴板

| 工具 | 作用 | 主要参数 |
| --- | --- | --- |
| `desktop_clipboard_read` | 读取分身会话剪贴板中的 Unicode 文本 | 无 |
| `desktop_clipboard_write` | 用 Unicode 文本替换分身会话剪贴板 | `text` |

只支持文本，不读取或写入图片、文件列表和其他剪贴板格式。写入文本最多 1,000,000 个字符；剪贴板读写固定在同一条 STA 控制线程上按顺序执行。

## 工作方式

```text
MCP 客户端
  │  POST http://127.0.0.1:<端口>/mcp/<随机令牌>
  ▼
DesktopTwin 主进程
  │  环回、Host/Origin、路径令牌、可选 Bearer 校验
  ├─ 会话工具 / RDP 截图 / 管理员终端：直接在主进程执行
  ▼
当前用户管理员专属命名管道
  │  4 字节长度 + JSON 请求帧
  ▼
RDP 子会话中的 SessionAgent（默认管理员权限）
  │  子会话桌面上的 SendInput / UIA / Clipboard / Process API
  ▼
分身桌面
```

`SessionAgent` 只在名称符合子会话格式的会话中启动；在普通主会话里运行时它会自行退出。鼠标坐标、截图、窗口枚举、UIA、键鼠和普通权限进程操作都在子会话的进程与桌面环境中完成。管理员权限启动失败时，主程序会改用普通权限重新拉起代理，并通过托盘通知说明降级影响；管理员权限代理的管道只允许同一用户的高完整性客户端，降级代理则保留当前用户 ACL。会话工具、`transport=rdp` 截图、`desktop_terminal_exec` 和 `elevated=true` 的进程操作由主进程直接执行，因此分身代理未就绪时也能启动/管理会话或执行终端命令。

## 安全模型

- **默认关闭**，必须由用户在 DesktopTwin 菜单中显式启用。
- **仅 IPv4 环回**：监听地址是 `127.0.0.1`，不监听 `0.0.0.0`、IPv6 或局域网地址。
- **随机路径令牌**：每次需要生成时使用 256 位随机令牌；不知道 URL 就不能进入 MCP 处理流程。
- **令牌独立存储**：令牌和「自动允许MCP提权」开关保存在 `%LocalAppData%\DesktopTwin\Secrets\mcp-token.json`；目录和文件 ACL 授予 `Administrators`/`SYSTEM` 完全控制、当前用户只读，不继承父目录权限。普通权限客户端可以读取令牌，但不能修改令牌或提权开关。
- **提权授权**：`desktop_terminal_exec`/`desktop_process_launch` 的 `elevated=true`，以及 `desktop_process_kill` 的主进程管理员路径，默认弹出授权窗口；用户可在窗口中勾选“不再询问”并持久化开关，或在 MCP 菜单中开启「自动允许MCP提权」。内置 Administrator 或关闭 UAC 时没有普通权限令牌，跳过授权并记录日志；无法确认是否存在降权边界时按需要授权处理。其他会话工具不代表本机提权能力，不触发该授权窗口。
- **工具注解**：`tools/list` 为每个工具返回 `readOnlyHint`、`destructiveHint`、`idempotentHint` 和 `openWorldHint`。只读工具（截图、观察、查询、等待）可安全重试；终端、结束进程、注销和关闭窗口标记为破坏性，终端和启动程序标记为开放世界，客户端可据此弹确认。
- **精确 Bearer 校验**：配置会附带 `Authorization: Bearer <令牌>`。请求带了错误的认证头会被拒绝；不带认证头时仍由随机 URL 路径承担主要认证，便于只配置 URL 的客户端使用。
- **Host / Origin 校验**：拒绝非环回主机名和外部网页来源，降低 DNS rebinding 与浏览器跨站调用风险。
- **命名管道认证**：管理员权限代理的管道 ACL 只授予 `Administrators` 和 `SYSTEM`，并要求客户端进程是同一用户的高完整性令牌；降级代理保留当前用户 ACL。每次连接还要通过内核报告的同会话校验和 32 字节随机挑战的 HMAC-SHA256 应答，管道名本身也包含随机部分。
- **资源限制**：HTTP 请求体与主进程到分身的控制请求各最多 8 MiB，管道响应最多 64 MiB；HTTP 请求头最多 32 KiB，请求执行、认证前并发和管道读取也有独立上限，超限请求会被拒绝或断开。
- **不暴露令牌**：状态栏只显示监听地址和端口，「复制 MCP 客户端配置」才会把令牌写入剪贴板。
- **浏览器调试端口**：`desktop_browser_launch` 打开的调试端口没有认证，本机任何进程都能控制该浏览器。这些工具不额外限制参数，因为分身内本来就能直接启动 `msedge.exe --remote-debugging-port=...`；请只把 MCP 令牌交给可信客户端，并在用完后 `desktop_browser_close`。

这些措施保护 MCP 端点，但**不是安全沙盒**。MCP 客户端和分身会话仍与主桌面使用同一个 Windows 账户、用户配置文件和文件权限；获得令牌的受信任客户端本来就能在分身里启动程序并访问同一用户的文件。只把令牌配置给可信客户端。

## 隔离边界

- **键鼠隔离**：键鼠注入只发生在子会话的 `SessionAgent` 进程中，不会调用主会话的输入 API，也不要求 RDP 窗口在前台。MCP 启动时会尝试进入观看模式；无法确认时只记录日志。之后可以手动切回控制模式，但 RDP ActiveX 在控制模式下可能把远程指针位置联动到本机光标，需要完全隔离时请保持观看模式。
- **远程指针联动**：RDP ActiveX 在控制模式下可能把远程指针移动映射到本机光标，即使输入源来自子会话。观看模式会禁用 RDP 输入窗口；这是 MCP 键鼠隔离的推荐状态。
- **窗口和进程隔离**：列表、启动、聚焦、关闭与结束操作以子会话为运行上下文；进程操作额外按 `SessionId` 校验。
- **RDP 画面**：`transport=agent` 在子会话内截图；`transport=rdp` 用 Windows.Graphics.Capture 捕获 RDP 控件所在顶层窗口并裁剪控件区域，不包含宿主桌面其他窗口。`viewport` 会复用常驻 WGC 会话，遮挡/最小化/隐藏时不改变窗口状态；`scale=native` 需要调整窗口尺寸，窗口不可见时会临时无激活显示，结束后恢复可见性状态。
- **剪贴板**：读写目标为子会话剪贴板。启用 MCP 时，DesktopTwin 会在建立 RDP 连接时强制关闭剪贴板重定向并读回确认；如果 MCP 是在已连接会话上启用，程序会尝试结束子会话里的 `rdpclip.exe`。这一步是**尽力而为**：结束失败只记录日志，MCP 仍会运行，主/子剪贴板同步也可能保留；此时剪贴板工具、甚至控制模式下的 `Ctrl+V` 仍可能间接访问主桌面剪贴板。需要严格隔离时，请在启用 MCP 后重新连接一次，让连接阶段关闭重定向。关闭 MCP 后剪贴板同步要等下次连接/登录才会恢复。
- **可操作范围**：分身锁屏、安全桌面、UAC 安全提示或受保护窗口可能拒绝输入或无法截图，这是 Windows 的桌面安全机制。

## 排查

| 现象 | 处理 |
| --- | --- |
| 菜单显示「MCP 控制未启用」 | 勾选 **启用 MCP 桌面控制** |
| 显示「MCP 服务未运行」 | 查看 DesktopTwin 日志和端口冲突；重新勾选一次以重新监听 |
| 显示「等待分身桌面连接」 | 先连接分身会话；MCP 监听不需要窗口位于前台，但子会话必须存在且已登录 |
| 显示「正在启动分身代理」 | 等待几秒；仍不消失时重新连接分身，或检查日志中 `SessionAgent` 的安装与启动错误 |
| 工具返回 `agent_unavailable` | 子会话或控制管道尚未就绪，确认分身已连接且状态变为「MCP 已就绪」 |
| 工具返回 `agent_version_mismatch` | 分身代理是旧版本；重新连接会话或重新安装/部署代理，确保 `agentApiVersion` 不低于 `requiredAgentApiVersion` |
| 工具返回 `window_offscreen` | 窗口客户区完全在屏幕外；先调用 `desktop_window_focus` 并传 `ensureVisible=true` |
| 工具返回 `invalid_coordinates` | 坐标超出分身桌面虚拟屏幕；先调用 `desktop_status` 或 `desktop_observe` 获取边界 |
| 工具返回截图或输入失败 | 确认分身没有锁屏、不是 UAC 安全桌面，且目标窗口没有以更高完整性级别阻止注入 |
| 代理截图是黑屏/空白 | 使用 `desktop_screenshot` 的 `transport:"rdp"`；需要原始像素时加 `scale:"native"` |
| `scale:"native"` 返回 `nativeApplied=false` | 窗口无法调整到分身分辨率；结果仍是当前视口，检查日志或改用 `viewport` |
| 遮挡/最小化/隐藏时不想窗口跳到前台 | 使用 `transport:"rdp", scale:"viewport"`；会复用常驻 WGC 会话，不改变窗口层级和可见性 |
| 结束管理员进程返回 `access_denied` | `elevated=false` 只走代理；改用 `elevated=true` 由主进程结束 |
| UIA 或键鼠返回 `access_denied` | 目标窗口的完整性级别高于代理；查看托盘是否提示代理已降级，必要时重新以管理员权限启动代理 |
| 收到「分身端代理降级运行」通知 | 管理员权限启动失败，代理已改用普通权限；管理员窗口的 UIA/键鼠不可用，`elevated=true` 的启动/结束仍由主进程处理 |
| 提权启动返回 `processId=null` | 计划任务已拉起进程，但 10 秒内未能确认新增 PID；用 `desktop_process_list` 查找目标进程 |
| `elevated=false` 返回 `elevated=true` | 当前账户没有 linked limited token（内置 Administrator 或关闭 UAC），实际使用了管理员令牌；结果中的 `warning` 会说明 |
| 无法读取 `mcp-token.json` | 令牌文件位于 `%LocalAppData%\DesktopTwin\Secrets\mcp-token.json`；确认当前用户对该文件有读取权限，且 ACL 未被其他安全软件改写 |
| MCP 提权操作一直弹窗 | 在 MCP 菜单中开启「自动允许MCP提权」，或在授权窗口勾选“不再询问”；内置 Administrator/关闭 UAC 时本就不会弹窗 |
| 终端返回 `timedOut=true` | 命令超过 `timeoutMs`，进程树已被强制结束；可提高超时或缩短命令 |
| 浏览器返回 `browser_not_found` | 未找到 Edge/Chrome 默认安装路径；用 `executablePath` 指定可执行文件 |
| 浏览器返回 `browser_start_failed` | 120 秒内没有等到 `DevToolsActivePort` 或 `/json/version`；查看返回的 `profileDir`，新建 profile 首次启动可能较慢，重试一次通常更快 |
| 客户端连不上返回的调试地址 | 调试端口只监听 `127.0.0.1`；客户端必须与 DesktopTwin 同机并绕过系统代理，网关转发的 MCP 客户端无法直接访问 |
| 客户端连不上但地址正确 | 检查客户端是否支持 `type: "http"`；确认没有代理拦截 `127.0.0.1`；确认地址中的令牌没有被截断 |
| 修改启用状态后工具失效 | DesktopTwin 会同步并可能重启 `SessionAgent`；等待状态恢复为「MCP 已就绪」后重试 |
| 切回控制模式后主桌面指针被联动 | 这是 RDP 控件在控制模式下的行为，MCP 注入仍在子会话内；需要完全隔离时请保持观看模式 |

相关实现见：

- `src/DesktopTwin/Services/McpLoopbackServer.cs`
- `src/DesktopTwin/Services/McpProtocolHandler.cs`
- `src/DesktopTwin/Services/McpProtocolHandler.Browser.cs`
- `src/DesktopTwin/Services/McpToolCatalog.cs`
- `src/DesktopTwin/Services/McpHostController.cs`
- `src/DesktopTwin/Services/McpTokenStore.cs`
- `src/DesktopTwin/Services/ChildSessionTerminalRunner.cs`
- `src/DesktopTwin/Interop/RdpWgcCapture.cs`
- `src/SessionAgent/SessionAgentControlServer.cs`
- `src/SessionAgent/SessionAgentUia.cs`
- `src/SessionAgent/SessionAgentDesktopNative.cs`

## 开发测试

改动 `SessionAgent` 后，运行中的桌面分身仍在使用 `C:\ProgramData\DesktopTwin\Agent\DesktopTwin.Agent.exe` 的旧副本。测试新代理前需要：

```powershell
# 以管理员身份运行；会停止代理并覆盖 ProgramData 副本
.\scripts\deploy-agent.ps1 -StopApp -StartApp
```

然后通过 MCP 注销并重新启动分身（`desktop_session_logoff` → `desktop_session_start`），让新代理带控制管道启动。

真机冒烟：

```powershell
# 需要 DesktopTwin 正在运行、MCP 已启用
.\scripts\mcp-smoke.ps1
```

脚本会检查工具体系、启动记事本、调用 `desktop_observe`/`desktop_act`、验证中文输入和截图，并在结束时清理进程。默认会注销本次脚本启动的分身会话；调试时加 `-KeepSession` 保留，跳过 UI 流程加 `-SkipUiFlow`。

CLI 调试：

```powershell
# 列出工具和注解
.\scripts\desktopctl.ps1 -List

# 调用任意工具，JSON 参数直接传
.\scripts\desktopctl.ps1 -Tool desktop_observe -Arguments '{"format":"jpeg","maxWidth":1024}'

# 把结果图片保存到目录
.\scripts\desktopctl.ps1 -Tool desktop_screenshot -Arguments '{"windowId":123,"format":"jpeg"}' -SaveImages C:\temp\shots
```
