# 输入通道 CPU 对照

探针引用指定的生产 DLL，并启动该 DLL 内嵌的真实 Framework 接收端。它只交换自己的心跳和没有持有输入的 ReleasePointer 控制包，不创建 RDP 子会话，也不调用 SendInput。宿主包含睡眠驱动、续租与状态请求成本；接收端单独采样。

先在两个干净检出中构建 Release，保存各自 `src/DesktopTwin/bin/Release/net11.0-windows/DesktopTwin.dll`。在 Windows x64／固定 SDK 上运行：

```powershell
./build/probes/InputCpu/Compare.ps1 -BaselineAssemblyPath <基线DLL> -CandidateAssemblyPath <候选DLL> -BaselineCommit <基线提交> -CandidateCommit <候选提交> -OutputDirectory artifacts/input-cpu
```

脚本先禁用分层编译，按基线→候选→候选→基线启动独立进程，每进程测空闲、250 ms 被动查询、32 ms 续租活动心跳、20 ms 四个释放控制包加一次状态请求。每场景 3 个约 5 秒窗口。再恢复默认分层编译，按 10 秒活动场景预热后，对候选与基线各测 3 个活动窗口。每进程先预热 1000 次已确认查询、每场景 2 秒，再撤权静置 20 秒，排除启动预算；场景之间撤权静置 1.6 秒。

原始 JSON 记录两端全部线程的 CPU 时间／周期、实际请求与回复数、托管完成数、挂起原生操作数、宿主跨线程分配、JIT、PID 和程序集 SHA-256。原生操作通过窗口边界读取复用源版本归因，不进入生产热路径。ThreadPool 完成数不包含 Windows 原生等待回调，不能解释成内核唤醒或节电比例。格式化与序列化放在所有采样窗口之后。

心跳名义间隔均为 50 ms；修复粗粒度时钟后实际回复数可能增加，须同时比较每窗口及每回复成本。机器上的 CPU 时间存在量化，CPU 周期不能直接换算焦耳，勿用测量值作为 CI 阈值。
