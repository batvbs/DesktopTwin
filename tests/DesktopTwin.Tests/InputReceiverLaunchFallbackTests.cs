using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

public sealed class InputReceiverLaunchFallbackTests
{
    [Fact]
    public async Task 管理员启动成功时不回退普通权限()
    {
        using var admin = new RelativeInputSession();
        var attempts = new List<bool>();
        var warnings = 0;

        var result = await RelativeInputSession.ConnectWithPrivilegeFallbackAsync(
            (runAsAdministrator, _) =>
            {
                attempts.Add(runAsAdministrator);
                return Task.FromResult(admin);
            },
            CancellationToken.None,
            (_, _) => warnings++);

        Assert.Same(admin, result);
        Assert.Null(result.LimitedFallbackReason);
        Assert.Equal(new[] { true }, attempts);
        Assert.Equal(0, warnings);
    }

    [Fact]
    public async Task 管理员启动或握手失败时回退普通权限并记录原因()
    {
        using var limited = new RelativeInputSession();
        var attempts = new List<bool>();
        var warnings = new List<(string Message, Exception Error)>();
        var adminFailure = new IOException("administrator launch or handshake failed");

        var result = await RelativeInputSession.ConnectWithPrivilegeFallbackAsync(
            (runAsAdministrator, _) =>
            {
                attempts.Add(runAsAdministrator);
                if (runAsAdministrator) throw adminFailure;
                return Task.FromResult(limited);
            },
            CancellationToken.None,
            (message, error) => warnings.Add((message, error)));

        Assert.Same(limited, result);
        Assert.Equal("administrator launch or handshake failed", result.LimitedFallbackReason);
        Assert.Equal(new[] { true, false }, attempts);
        var warning = Assert.Single(warnings);
        Assert.Contains("管理员权限", warning.Message);
        Assert.Same(adminFailure, warning.Error);
    }

    [Fact]
    public async Task 管理员启动预算超时视为尝试失败并回退普通权限()
    {
        using var limited = new RelativeInputSession();
        var attempts = new List<bool>();

        var result = await RelativeInputSession.ConnectWithPrivilegeFallbackAsync(
            (runAsAdministrator, _) =>
            {
                attempts.Add(runAsAdministrator);
                if (runAsAdministrator) throw new OperationCanceledException("startup budget expired");
                return Task.FromResult(limited);
            },
            CancellationToken.None,
            (_, _) => { });

        Assert.Same(limited, result);
        Assert.Equal("启动或握手超时", result.LimitedFallbackReason);
        Assert.Equal(new[] { true, false }, attempts);
    }

    [Fact]
    public async Task 管理员和普通权限都失败时异常包含两边原因()
    {
        var attempts = new List<bool>();
        var warnings = 0;
        var limitedFailure = new COMException("limited launch or handshake failed");

        var exception = await Assert.ThrowsAsync<InputReceiverLaunchFallbackException>(
            () => RelativeInputSession.ConnectWithPrivilegeFallbackAsync(
                (runAsAdministrator, _) =>
                {
                    attempts.Add(runAsAdministrator);
                    if (runAsAdministrator) throw new IOException("administrator launch or handshake failed");
                    throw limitedFailure;
                },
                CancellationToken.None,
                (_, _) => warnings++));

        Assert.Equal(new[] { true, false }, attempts);
        Assert.Equal(1, warnings);
        Assert.Contains("administrator launch or handshake failed", exception.Message);
        Assert.Contains("limited launch or handshake failed", exception.Message);
        Assert.Same(limitedFailure, exception.InnerException);
    }

    [Fact]
    public async Task 会话身份变化不视为权限失败也不回退()
    {
        var attempts = new List<bool>();
        var warnings = 0;
        var mismatch = new SessionLaunchReceiptMismatchException("session identity changed");

        var exception = await Assert.ThrowsAsync<SessionLaunchReceiptMismatchException>(
            () => RelativeInputSession.ConnectWithPrivilegeFallbackAsync(
                (runAsAdministrator, _) =>
                {
                    attempts.Add(runAsAdministrator);
                    throw mismatch;
                },
                CancellationToken.None,
                (_, _) => warnings++));

        Assert.Same(mismatch, exception);
        Assert.Equal(new[] { true }, attempts);
        Assert.Equal(0, warnings);
    }

    [Fact]
    public async Task 普通权限回退时会话身份变化原样抛出()
    {
        var attempts = new List<bool>();
        var warnings = 0;
        var mismatch = new SessionLaunchReceiptMismatchException("session identity changed during fallback");

        var exception = await Assert.ThrowsAsync<SessionLaunchReceiptMismatchException>(
            () => RelativeInputSession.ConnectWithPrivilegeFallbackAsync(
                (runAsAdministrator, _) =>
                {
                    attempts.Add(runAsAdministrator);
                    if (runAsAdministrator) throw new IOException("administrator launch failed");
                    throw mismatch;
                },
                CancellationToken.None,
                (_, _) => warnings++));

        Assert.Same(mismatch, exception);
        Assert.Equal(new[] { true, false }, attempts);
        Assert.Equal(1, warnings);
    }

    [Fact]
    public async Task 调用方取消后不再回退普通权限()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = new List<bool>();
        var warnings = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RelativeInputSession.ConnectWithPrivilegeFallbackAsync(
                (runAsAdministrator, _) =>
                {
                    attempts.Add(runAsAdministrator);
                    cancellation.Cancel();
                    throw new IOException("administrator launch failed");
                },
                cancellation.Token,
                (_, _) => warnings++));

        Assert.Equal(new[] { true }, attempts);
        Assert.Equal(1, warnings);
    }

    [Fact]
    public async Task 调用前已取消时不启动任何权限()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var attempts = 0;
        var warnings = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RelativeInputSession.ConnectWithPrivilegeFallbackAsync(
                (_, _) =>
                {
                    attempts++;
                    return Task.FromResult(new RelativeInputSession());
                },
                cancellation.Token,
                (_, _) => warnings++));

        Assert.Equal(0, attempts);
        Assert.Equal(0, warnings);
    }
}
