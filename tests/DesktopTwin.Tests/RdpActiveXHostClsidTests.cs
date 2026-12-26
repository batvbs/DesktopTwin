using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DesktopTwin.Interop;

namespace DesktopTwin.Tests;

public sealed class RdpActiveXHostClsidTests
{
    private static readonly string[] Candidates =
    [
        RdpActiveXHost.RdpClientClsidVersion11,
        RdpActiveXHost.RdpClientClsidVersion10,
    ];

    [Fact]
    public void 主候选可创建时直接使用且不告警()
    {
        var probed = new List<string>();
        var warnings = new List<string>();

        var resolved = RdpActiveXHost.ResolveRdpClientClsid(
            Candidates,
            clsid =>
            {
                probed.Add(clsid);
                return null;
            },
            warnings.Add);

        Assert.Equal(RdpActiveXHost.RdpClientClsidVersion11, resolved);
        Assert.Equal([RdpActiveXHost.RdpClientClsidVersion11], probed);
        Assert.Empty(warnings);
    }

    [Fact]
    public void 主候选ClassFactory不可用时回退到version10并记录原因()
    {
        var probed = new List<string>();
        var warnings = new List<string>();

        var resolved = RdpActiveXHost.ResolveRdpClientClsid(
            Candidates,
            clsid =>
            {
                probed.Add(clsid);
                return clsid == RdpActiveXHost.RdpClientClsidVersion11
                    ? new COMException(
                        "ClassFactory cannot supply requested class",
                        unchecked((int)0x80040111))
                    : null;
            },
            warnings.Add);

        Assert.Equal(RdpActiveXHost.RdpClientClsidVersion10, resolved);
        Assert.Equal(Candidates, probed);
        var warning = Assert.Single(warnings);
        Assert.Contains(RdpActiveXHost.RdpClientClsidVersion11, warning);
        Assert.Contains(RdpActiveXHost.RdpClientClsidVersion10, warning);
        Assert.Contains("80040111", warning);
    }

    [Fact]
    public void 所有候选都不可用时抛出包含各候选失败的异常()
    {
        var warnings = new List<string>();
        var attempts = 0;

        var exception = Assert.Throws<InvalidOperationException>(
            () => RdpActiveXHost.ResolveRdpClientClsid(
                Candidates,
                clsid =>
                {
                    attempts++;
                    return new COMException(
                        clsid == RdpActiveXHost.RdpClientClsidVersion11
                            ? "version 11 unavailable"
                            : "version 10 unavailable",
                        unchecked((int)0x80040154));
                },
                warnings.Add));

        Assert.Equal(2, attempts);
        Assert.Contains(RdpActiveXHost.RdpClientClsidVersion11, exception.Message);
        Assert.Contains(RdpActiveXHost.RdpClientClsidVersion10, exception.Message);
        Assert.Contains("80040154", exception.Message);
        Assert.Contains(RdpActiveXHost.RdpClientClsidVersion11, Assert.Single(warnings));
    }

    [Fact]
    public void 空候选列表直接报错()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => RdpActiveXHost.ResolveRdpClientClsid(
                [],
                _ => null,
                _ => { }));

        Assert.Contains("候选列表为空", exception.Message);
    }
}
