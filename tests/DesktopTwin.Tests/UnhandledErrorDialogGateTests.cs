using System;
using System.Runtime.InteropServices;

namespace DesktopTwin.Tests;

public sealed class UnhandledErrorDialogGateTests
{
    [Fact]
    public void 提示框显示期间重入会被拒绝()
    {
        var gate = new UnhandledErrorDialogGate();
        var error = new InvalidOperationException("dispatcher suspended");

        Assert.True(gate.TryBeginPrompt(error));
        Assert.False(gate.TryBeginPrompt(error));
        gate.EndPrompt();
        Assert.True(gate.TryBeginPrompt(error));
        gate.EndPrompt();
    }

    [Fact]
    public void 同一错误最多提示三次()
    {
        var gate = new UnhandledErrorDialogGate();
        var error = new InvalidOperationException("same error");

        for (var count = 0; count < UnhandledErrorDialogGate.MaxPromptsPerError; count++)
        {
            Assert.True(gate.TryBeginPrompt(error));
            gate.EndPrompt();
        }

        Assert.False(gate.TryBeginPrompt(error));
    }

    [Fact]
    public void 不同错误分别计数()
    {
        var gate = new UnhandledErrorDialogGate();
        var first = new InvalidOperationException("first");
        var second = new InvalidOperationException("second");

        for (var count = 0; count < UnhandledErrorDialogGate.MaxPromptsPerError; count++)
        {
            Assert.True(gate.TryBeginPrompt(first));
            gate.EndPrompt();
        }

        Assert.False(gate.TryBeginPrompt(first));
        Assert.True(gate.TryBeginPrompt(second));
        gate.EndPrompt();
    }

    [Fact]
    public void 按最内层异常识别同一错误()
    {
        var gate = new UnhandledErrorDialogGate();
        var root = new COMException("root", unchecked((int)0x80040111));

        for (var count = 0; count < UnhandledErrorDialogGate.MaxPromptsPerError; count++)
        {
            var wrapped = new InvalidOperationException("outer", root);
            Assert.True(gate.TryBeginPrompt(wrapped));
            gate.EndPrompt();
        }

        Assert.False(gate.TryBeginPrompt(root));
    }
}
