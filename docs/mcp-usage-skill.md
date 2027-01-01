# DesktopTwin MCP 使用 Skill

> 可复制给支持 MCP 的编码 Agent，作为工具选择和工作流指南。工具名以实际 `tools/list` 为准。

## 核心工作流

1. **先观察**：调用 `desktop_observe`。一次拿到会话几何、窗口列表、焦点元素、`selectedText`、UIA 树和截图；需要时再开 `includeDocumentText`、`annotate`、`keyframes`。不确定要多大范围时用 `observeProfile:"fast|balanced|thorough"` 控制 UIA 深度/节点数和默认截图策略，显式参数优先。
2. **按窗口选路径**：查看 `windows[].plan`、`appKind`、`controllable`、`backgroundDelivery`。
   - `controllable="no"`：先检查代理是否降级，不要盲试 UIA/输入；
   - Chromium/Electron：优先 UIA，失败用 `delivery:"foreground"`；
   - 游戏/自绘窗口：截图 + 坐标操作，必要时前台；
   - 优先级：UIA 语义操作 > 后台投递 > 前台输入。
3. **动作绑定帧**：把 `observe`/`screenshot` 返回的 `frameId` 传给 `desktop_act`，避免窗口移动后点到旧坐标。截图被二次缩放时传 `coordinateSpace:"image_pixels"` + `viewWidth/viewHeight`，或使用 `image_fraction` / `normalized_1000`。
4. **复杂序列用一次 `desktop_act`**：
   - 输入前需要确认焦点/接收窗口：用步骤 `expect.focused` 或 `expect.receiver`；
   - 等对话框：在 `steps` 里放 `wait` 步骤（`window` / `element` 条件），属于当前目标的模态窗口会自动交接，关闭后可恢复父目标；
   - 步骤后需要确认新窗口/新状态：用顶层 `after`（`window` + `requireChange` + `waitMs`）；
   - 需要重复/长任务：给 `desktop_act` 或 `desktop_procedure_run` 传 `operationId`；重试时复用同一个 `operationId` 和相同请求体即可取回结果，不要换新 id 重复执行。
5. **失败先看回执**：失败结果带 `stepResults`、`failedStep`、`haltedAtStep`、`notSentFromStep`、`dispatch`。`notSentFromStep` 起的步骤没有收到输入；先观察当前状态再决定是否重试，不要盲目重放。

## 批量与组合

- 需要组合多个读/动作工具时使用 `desktop_batch`（最多 20 步），它只允许白名单中的观察、UIA、鼠标键盘、`desktop_act`、等待、剪贴板等工具；不能嵌套 batch，也不能调用终端、会话、浏览器、流程、提权或控制工具。
- 默认 `stopOnError=true`，失败后停止并返回已执行步骤；把图片收集在外层响应。

## 输入安全

- 跨调用按住键/鼠标时：`desktop_keyboard_key` / `desktop_mouse_button` 用 `action:"down"`，设置 `leaseMs`（1000–120000，默认 10000）；到期自动释放。
- 续期：再次传 `action:"down"` + `renew:true` + `leaseMs`，不会重复按下。
- 释放：`action:"up"` 单独释放；`desktop_automation_control` 传 `action:"release_inputs"` 释放全部按住输入（不暂停）。
- 人工接管前调用 `desktop_automation_control` 传 `action:"pause"`：它会释放所有按住输入并拒绝新的自动化动作；完成后传 `action:"resume"` 恢复。暂停期间只读工具和会话管理可用；该工具不能放进 `desktop_batch`。
- 后台动作如果意外改变了前台窗口，会返回 `focusViolation`、`foregroundBefore/After` 和 `focusRestored`；不要假设后台操作绝不抢焦点。

## 进程与命令

- 普通启动用 `desktop_process_launch`（`elevated=false`）：可传 `profileName` 隔离 `APPDATA/LOCALAPPDATA/TEMP`，`captureOutput=true` + `waitSeconds` 收集短命令输出；仅当返回结果中 `processTreeJob=true` 时，才表示该受限令牌捕获路径已用 Job Object 兜底子进程树（代理退出时结束），`false` 时没有该保障。
- 提权工具（`elevated=true`）默认需要授权，且不支持 profile/capture 选项。
- 不需要聚焦的窗口管理（最小化、最大化、不激活显示、置顶、移动缩放）用 `desktop_window_set`，不要用 `desktop_window_focus` 抢焦点。
- 流程录制支持 act 的 `expect` 与顶层 `after`；覆盖保存会自动把上一版保留为同目录 `<name>.json.bak`（只保留最近一版），需要时手动把 `.bak` 复制覆盖回 `.json` 恢复。
- 需要在分身内执行 shell 命令用 `desktop_terminal_exec`；不要在 `desktop_batch` 中调用它。

## 建议

- 不要每一步都重新截图；用 `desktop_wait_until` / `desktop_act` 的 `wait`/`after` 代替 sleep 和轮询。
- 更新/移动窗口后重新 observe；旧 `frameId`/`snapshotId` 过期会返回明确错误。
- 先读 `desktop_doctor`/`desktop_status` 再排查代理不可用、版本不匹配、暂停或会话状态。
- 大文本优先 `uia_set_value`/`clipboard`；键盘快捷键前确认前台窗口与焦点。
