using System;

namespace DesktopTwin.Services;

internal sealed class SessionLaunchReceiptMismatchException(string evidence)
    : InvalidOperationException("启动回执与实际目标进程不匹配，未确认启动成功。" + evidence);
