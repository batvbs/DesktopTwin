using System;

namespace DesktopTwin.Services;

/// <summary>
/// 启动确认阶段发现目标进程/会话/镜像与请求不一致。
/// </summary>
internal sealed class SessionLaunchReceiptMismatchException(string message) : Exception(message);
