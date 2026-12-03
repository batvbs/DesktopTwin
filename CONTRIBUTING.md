# 参与开发

## 构建与检查

在 Windows 上安装 `global.json` 指定的 .NET SDK。项目使用 WPF、WinForms 和系统 RDP ActiveX；固定版本的 SDK 编译器使用 Windows .NET Framework 程序集生成独立代理。代理按各自源文件增量编译，启用确定性输出；仍以 Framework 运行，不增加运行时部署依赖。实际运行应用要求管理员权限，纯单元测试不因此获得操作真实会话的授权。

```powershell
dotnet restore DesktopTwin.sln --locked-mode
dotnet build DesktopTwin.sln -c Release -warnaserror
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-xaml.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File build/verify-invariants.ps1
dotnet test DesktopTwin.sln -c Release --no-build
pwsh -NoProfile -File build/verify-companion-build.ps1
```

上述检查包括编译、XAML 绑定/资源、常量单一来源、测试及代理增量/确定性输出。工作流定义在 `.github/workflows/build.yml`；其他 fork 需要自行检查 Actions 是否启用，没有运行记录不能写成 CI 通过。

CI 另有 Debug 测试、recommended 静态分析、复杂度、架构依赖及核心覆盖率门禁。完整复现命令、规则例外与剩余架构债务见 [质量门禁](docs/quality-gates.md)。普通测试成功不代表覆盖率门禁也已通过。

在 Windows 11 24H2 或更新且支持相对鼠标的机器上，还可运行独立原生控件冒烟检查：

```powershell
dotnet run --project tests/DesktopTwin.NativeSmoke/DesktopTwin.NativeSmoke.csproj -c Release
```

该检查创建自己的未连接控件，写入旧的原生相对模式后调用生产重设路径，确认两项属性均回到绝对模式，不创建、连接或注销子会话。它独立于解决方案单元测试，不是跨 Windows 版本兼容性检查，也不能证明游戏输入正常。

## 合并与发布

`main` 要求通过 PR 合并、通过 `build` 与 `release-gate` 检查、保持分支与目标分支同步并解决审查对话；禁止强制推送和删除，管理员也遵守规则。不要求额外审批人数，仓库维护者可合并通过检查的 PR。

Dependabot 每天检查 NuGet、GitHub Actions 和 .NET SDK，SDK 新版本不等待冷却期。安装 Renovate 后，它也会检查 NuGet 并沿项目引用关系更新受影响项目的锁文件；完成切换后可移除 Dependabot 的 NuGet 配置，避免重复 PR。依赖 PR（包括主版本更新）在上述分支保护条件满足后自动合并；失败的检查需要修复，不能绕过。自动合并要求仓库设置启用 auto-merge。单文件分析器 `Microsoft.NET.ILLink.Tasks` 显式锁定并由 NuGet 更新，以免 SDK 自动升级时其隐式版本造成锁定还原失败。Linux 上允许还原 Windows 目标框架；实际 Windows 构建始终编译和嵌入代理。

每修复一项架构问题，在 `build/release-gates.json` 登记对应的必需测试；删除、跳过或缺少这些测试都会阻断打包和发行。规则不得通过新增豁免绕过；确需修改契约时在 PR 中说明行为变化与替代证据。

发布前在 PR 中更新 `DesktopTwin.csproj` 的 `Version`、CHANGELOG 与 `build/release-notes/v<版本>.md`。合并并确认检查通过后，将对应的 `v<版本>` 标签推送到该合并提交。标签工作流会核对版本，构建、测试并生成两个 Windows x64 程序和包含各自 SHA-256 的 README；附件上传完成后公开 Release。不要重建或覆盖历史发行附件，历史迁移保留原文件并注明来源。

## 代码与文档

- C# 使用 UTF-8 无 BOM、可空引用类型；优先显式判空，不用 `!` 掩盖生产代码的问题。
- 私有字段 `_camelCase`，公共成员 `PascalCase`。
- 默认不添加代码注释，优先用命名、类型、断言和测试表达行为。仅为许可证、工具指令或代码无法表达的外部协议约束保留最短必要说明。
- 不保留空注释、实现优劣评价、正确性结论或排障经历；审查和故障判断以当前代码及可复现证据为准。
- XAML 只读状态显式使用 `Mode=OneWay`；翻译文字经 `Locale` / `loc:Loc`。
- 文件扫描及外部服务 COM 移到后台；RDP 控件操作仍须在宿主 UI 线程。超时返回不代表底层操作已停止。
- 新增开关前说明它解决的已证实需求，优先删除重复流程和自动回退；不要让用户替实现管理猜测中的兼容风险。

修改行为时同步更新 README、架构和排查说明。文档中的版本、耗时与性能数字必须来自当前代码或可复现测量，明确两者的区别。历史 CHANGELOG 和发行说明保留当时上下文。

## 验证范围

连接、注销、跨会话启动或图形配置的 PR 应分别列出自动测试和实际 Windows 验证，不能用属性替身测试证明真实渲染正常。

人工验证应覆盖：启动/设置重连期间注销，连续连接请求，窗口隐藏/退出，以及普通权限目标程序启动。注销会结束分身程序；执行前确认测试会话里没有需要保留的工作。

性能验证使用 [固定比较条件](docs/performance.md)，同时记录源码提交、真实进程和测量范围。没有测量时不宣称降低了多少 CPU、内存或延迟。

## 提交与反馈

一个 PR 说明一个可审查的问题、最终行为和验证结果。涉及 `Interop` 或任务计划程序时给出接口依据及尚未验证的边界。

反馈入口为 [crazysmile-PhD/DesktopTwin](https://github.com/crazysmile-PhD/DesktopTwin/issues)。附上复现步骤、时间、Windows 构建号、程序提交/版本及对应日志；不能先假定失败都来自用户系统。

项目采用 GPL-3.0。引入第三方代码时核对许可证并更新 `THIRD-PARTY-NOTICES.md`。
