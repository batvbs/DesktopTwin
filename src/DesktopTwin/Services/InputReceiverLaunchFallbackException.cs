using System;

namespace DesktopTwin.Services;

/// <summary>
/// 输入接收端先后以管理员权限和普通权限启动都失败。
/// 消息同时保留两次失败原因；通知应使用本异常自身的 Message 而不是内层异常。
/// </summary>
internal sealed class InputReceiverLaunchFallbackException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);
