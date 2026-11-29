# BetterGI 诊断与修复基线

本项目的 Windows 诊断与修复范围以 BetterGI 原版为上限。本次对照固定于提交 `bd2848064a6c3a62159ae4599309da7720b5b4f9`，避免上游更新后无法复核依据。

来源：

- [环境检查与检查项清单](https://github.com/babalae/better-genshin-impact/blob/bd2848064a6c3a62159ae4599309da7720b5b4f9/BetterGenshinImpact/Service/ChildSession/ChildSessionEnvironmentCheck.cs)
- [修复动作分发与修复前校验](https://github.com/babalae/better-genshin-impact/blob/bd2848064a6c3a62159ae4599309da7720b5b4f9/BetterGenshinImpact/Service/ChildSession/ChildSessionEnvironmentFixer.cs)
- [直接连接、按需诊断的会话流程](https://github.com/babalae/better-genshin-impact/blob/bd2848064a6c3a62159ae4599309da7720b5b4f9/BetterGenshinImpact/Service/ChildSession/ChildSessionService.cs)
- [Windows 10 或更新的 64 位系统要求](https://github.com/babalae/better-genshin-impact/blob/bd2848064a6c3a62159ae4599309da7720b5b4f9/README.md)

## 保留的范围

| 检查 ID | 用途与动作 |
| --- | --- |
| `child-session-api-missing` | 检查系统 Child Session 接口；缺失时提示，不提供修复 |
| `termservice-disabled` | 检查服务被禁用；用户可改为手动并启动 |
| `termservice-stopped` | 检查服务停止；用户可启动服务 |
| `rdp-disabled` | 检查 RDP 开关；用户可修复本机值，组织策略不自动覆盖 |
| `hello-only` | 全部检查项中只展示原始配置，不判故障、不修复 |
| `rdp-wrapper` | 检查第三方 ServiceDll；用户可恢复原生配置 |
| `termservice-dll-type` | 检查 ServiceDll 值与类型；用户可修复 |
| `termservice-key-broken` | 检查服务映像、账户与依赖；用户可恢复对应字段 |
| `rdp-tool-persistence` | 提示疑似计划任务与 Run 项，扫描不完整仍保留提示 |
| `termsrv-dll-tampered` | 校验系统文件；确认损坏或文件缺失后可请求修复 |

原版也有备份还原、单文件 SFC 与完整 SFC 后备修复，因此本次保留这条能力。修复前与原版一样重新校验；文件已正常或现有文件无法验证时，不修改服务或系统文件。运行修复命令不等于修复成功，仍需复核。

本项目延续已有边界：关键词命中的持久化项只供人工核查，不自动删除；普通打开面板不启动 SFC，显式“重新检测”才请求校验。这些约束保留在原版诊断范围内，没有引入新的系统修复种类。

## 删除的扩充

- 启动环境预检、预检结果缓存、阻塞判定与额外继续确认；连接直接使用系统 Child Session 接口。
- 启动时自动拉起 TermService，以及连接失败后自动弹诊断面板；需要处理时从菜单主动打开诊断。
- 根据家庭版名称增加兼容性提示。
- 把 Hello 注册表值为 2 当成故障，以及关闭 Hello 的注册表修复。
- 根据一般连接错误猜测凭据问题，并在诊断中引导设置自动登录。
- RDP-Tcp 安全参数检查与重设。
- 独立的“持久化扫描不完整”检查 ID；信息并入原版持久化条目，零命中也不会被写成扫描成功。

对齐的是桌面分身的 Windows 诊断与修复范围，不表示复制 BetterGI 的游戏任务功能，也不表示每个 Windows SKU、补丁和策略组合都已验证。现有 .NET 10 运行时要求见主 README。

## 回归约束

`BGI001` 发布门禁核对十个检查 ID、Hello 只读、已删除条目不能修复系统、扫描不完整仍可见，以及修复前的新证据守卫。`LIFE002` 保留连接合并、取消与过期启动拒绝；预检发布流程及其旧测试随实现一起删除。测试使用替身，不改真实服务、注册表或系统文件。
