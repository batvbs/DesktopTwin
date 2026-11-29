# 输入撤权的 TLA+ 检查

`InputRevocationBarrier.tla` 对应 `RelativeInputSession.SetForegroundLease`、`InputPacketQueue`、`RelativeInputPump` 与接收端 `InputLease.Apply`。旧实现只记录授权截止时间：撤权后立即续租可让后台只看见最终的已授权状态，清掉排队的释放事件后，远端仍持有旧按钮。

修复把清队列与推进撤权代次放在同一短锁内。后台必须等待未授权心跳的完整回复，才确认发送前捕获的代次并处理新输入。若等待回复时再次撤权，新的释放义务继续保留。到期后重新续租也产生义务；普通活动续租不重置输入。代次仅在主端使用，没有修改线缆协议。

## 模型与边界

模型分别表示授权快照、版本检查、出队、写入前检查、远端接收与完整回复，因此 UI 可在每个交换步骤之间改变授权。覆盖立即重新授权、过期续租、等待释放回复时再次撤权与已出队的旧包。单个逻辑输入代表一个键或按钮，另有移动与释放事件。

- `FreshInputFollowsReset`：新代次输入送到接收端前，已发送该代次要求的释放。
- `NoStaleHeldWhenReady`：后台准备处理已确认代次输入时，远端没有旧代次持键。
- `AcknowledgedResetWasSent`：后台不能确认尚未发送释放的代次。
- `RevokedInputEventuallyReleased`：公平推进后台及成功 IO 时，旧代次持键最终释放。

配置限定最多两次撤权与两个排队事件，遍历这个有限模型的所有可达状态。`fixed` 同时检查安全性与活性；`before` 要求发现旧实现的反例；`ack-mutation` 故意把回复时的最新代次错误当作已确认值，要求产生反例，防止验证遗漏等待期间的撤权。

这是手工抽取的协议模型，没有建立 C# 到 TLA+ 的形式精化证明。模型不模拟 OS 调度时长、原生注入失败、管道中断、真实游戏兼容性或通知实现；等待抽象为后台继续推进。已进入 IO 的旧包无法撤回，模型要求它之后的释放先于新代次输入。测试使用真实命名管道和生产收发逻辑，输入注入以记录动作替代；不创建或注销实际子会话。

## 运行

需要 Java 11+ 与官方 `tla2tools.jar`。本次使用 TLC 2.19（2024-08-08），JAR SHA-256 为 `936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88`。获取与命令行说明见 [官方工具文档](https://github.com/tlaplus/tlaplus/blob/master/USE.md)。

在仓库根目录运行：

```powershell
pwsh -NoProfile -File build/verify-input-revocation.ps1 -TlaToolsJar C:\tools\tla2tools.jar
dotnet test tests/DesktopTwin.Tests/DesktopTwin.Tests.csproj -c Release --filter "FullyQualifiedName~RelativeInputRevocationTests|FullyQualifiedName~RelativeInputPumpTests|FullyQualifiedName~InputHotPathTests"
```

脚本要求旧版和错误确认变体返回 TLC 不变量违反代码 12、修复配置返回 0；解析错误、工具失败或修复反例均视为失败。完整日志与元数据保存在 `artifacts/tla-revocation`。C# 回归名称登记在发布门禁 `INPUT013`，CI 会拒绝缺少、跳过或失败的回归；TLC 脚本需单独运行。

## 本机验证结果

2026-11-29 在 Windows 11、固定 SDK 10.0.404 上验证，修正基于 `e4303bf34e9a4d7e75aa01b47209b176b13f3951`。下表及日志是本机执行结果，GitHub CI 以 PR 检查为准。

| 配置 | 结果 | 相异状态 | 生成状态 | 完整输出 |
| --- | --- | ---: | ---: | --- |
| `before` | `FreshInputFollowsReset` 反例，退出码 12 | 3,471（提前停止） | 8,327 | [旧设计反例](evidence/tlc-before.txt) |
| `ack-mutation` | `AcknowledgedResetWasSent` 反例，退出码 12 | 573（提前停止） | 1,292 | [错误确认反例](evidence/tlc-ack-mutation.txt) |
| `fixed` | 安全性与活性通过，退出码 0 | 50,752 | 123,225 | [修复后完整输出](evidence/tlc-fixed.txt) |

修复模型完整状态图深度 46，搜索队列归零；公平推进后台与成功 IO 的前提及有限边界如上。没有把有限模型结果等同于完整 C# 正确性证明。

Debug、Release 各 354 项测试通过、零跳过，包含七个新增回归案例；结果见 [Debug 输出](evidence/tests-debug.txt) 与 [Release 输出](evidence/tests-release.txt)。五个新增真实管道案例先在旧产品码执行，四个失败、一个普通续租案例通过。核心覆盖率与全部发布门禁通过，`InputPacketQueue` 和 `RelativeInputPump`（含异步状态机）行／分支覆盖率均为 100%。原生冒烟项目参与编译，实际子会话与游戏输入未执行。

保存的执行输出仅将本机仓库绝对路径与系统临时目录替换为 `<repo>`、`<temp>`，保留测试统计、TLC 状态、反例和时间戳。
