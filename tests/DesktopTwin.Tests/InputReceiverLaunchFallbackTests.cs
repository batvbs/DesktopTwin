using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class InputReceiverLaunchFallbackTests
{
    [Fact]
    public void 管理员启动成功时不回退普通权限()
    {
        var attempts = new List<bool>();
        var warnings = 0;

        var result = ChildSessionProcessLauncher.LaunchInputReceiverWithFallback(
            runAsAdministrator => attempts.Add(runAsAdministrator),
            (_, _) => warnings++,
            CancellationToken.None);

        Assert.False(result.UsedLimitedFallback);
        Assert.Null(result.FallbackReason);
        Assert.Equal(new[] { true }, attempts);
        Assert.Equal(0, warnings);
    }

    [Fact]
    public void 管理员启动失败时回退普通权限并记录原因()
    {
        var attempts = new List<bool>();
        var warnings = new List<(string Message, Exception Error)>();
        var adminFailure = new COMException("administrator launch failed");

        var result = ChildSessionProcessLauncher.LaunchInputReceiverWithFallback(
            runAsAdministrator =>
            {
                attempts.Add(runAsAdministrator);
                if (runAsAdministrator) throw adminFailure;
            },
            (message, error) => warnings.Add((message, error)),
            CancellationToken.None);

        Assert.True(result.UsedLimitedFallback);
        Assert.Equal("administrator launch failed", result.FallbackReason);
        Assert.Equal(new[] { true, false }, attempts);
        var warning = Assert.Single(warnings);
        Assert.Contains("管理员权限", warning.Message);
        Assert.Same(adminFailure, warning.Error);
    }

    [Fact]
    public void 管理员和普通权限启动都失败时异常包含两边原因()
    {
        var attempts = new List<bool>();
        var warnings = 0;
        var limitedFailure = new COMException("limited launch failed");

        var exception = Assert.Throws<InvalidOperationException>(
            () => ChildSessionProcessLauncher.LaunchInputReceiverWithFallback(
                runAsAdministrator =>
                {
                    attempts.Add(runAsAdministrator);
                    if (runAsAdministrator) throw new IOException("administrator launch failed");
                    throw limitedFailure;
                },
                (_, _) => warnings++,
                CancellationToken.None));

        Assert.Equal(new[] { true, false }, attempts);
        Assert.Equal(1, warnings);
        Assert.Contains("administrator launch failed", exception.Message);
        Assert.Contains("limited launch failed", exception.Message);
        Assert.Same(limitedFailure, exception.InnerException);
    }

    [Fact]
    public void 会话身份变化不视为权限失败也不回退()
    {
        var attempts = new List<bool>();
        var warnings = 0;
        var mismatch = new SessionLaunchReceiptMismatchException("session identity changed");

        var exception = Assert.Throws<SessionLaunchReceiptMismatchException>(
            () => ChildSessionProcessLauncher.LaunchInputReceiverWithFallback(
                runAsAdministrator =>
                {
                    attempts.Add(runAsAdministrator);
                    throw mismatch;
                },
                (_, _) => warnings++,
                CancellationToken.None));

        Assert.Same(mismatch, exception);
        Assert.Equal(new[] { true }, attempts);
        Assert.Equal(0, warnings);
    }

    [Fact]
    public void 普通权限回退时会话身份变化原样抛出()
    {
        var attempts = new List<bool>();
        var warnings = 0;
        var mismatch = new SessionLaunchReceiptMismatchException("session identity changed during fallback");

        var exception = Assert.Throws<SessionLaunchReceiptMismatchException>(
            () => ChildSessionProcessLauncher.LaunchInputReceiverWithFallback(
                runAsAdministrator =>
                {
                    attempts.Add(runAsAdministrator);
                    if (runAsAdministrator) throw new IOException("administrator launch failed");
                    throw mismatch;
                },
                (_, _) => warnings++,
                CancellationToken.None));

        Assert.Same(mismatch, exception);
        Assert.Equal(new[] { true, false }, attempts);
        Assert.Equal(1, warnings);
    }

    [Fact]
    public void 管理员失败后已取消时不再回退普通权限()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = new List<bool>();
        var warnings = 0;

        Assert.Throws<OperationCanceledException>(
            () => ChildSessionProcessLauncher.LaunchInputReceiverWithFallback(
                runAsAdministrator =>
                {
                    attempts.Add(runAsAdministrator);
                    cancellation.Cancel();
                    throw new IOException("administrator launch failed");
                },
                (_, _) => warnings++,
                cancellation.Token));

        Assert.Equal(new[] { true }, attempts);
        Assert.Equal(1, warnings);
    }

    [Fact]
    public void 调用前已取消时不启动任何权限()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var attempts = 0;
        var warnings = 0;

        Assert.Throws<OperationCanceledException>(
            () => ChildSessionProcessLauncher.LaunchInputReceiverWithFallback(
                _ => attempts++,
                (_, _) => warnings++,
                cancellation.Token));

        Assert.Equal(0, attempts);
        Assert.Equal(0, warnings);
    }
}
