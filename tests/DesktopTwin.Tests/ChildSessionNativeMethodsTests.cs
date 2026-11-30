using System.ComponentModel;
using DesktopTwin.Interop;

namespace DesktopTwin.Tests;

public sealed class ChildSessionNativeMethodsTests
{
    [Fact]
    public void ChildSessionQueryDistinguishesMissingSessionFromFailure()
    {
        Assert.Equal((uint?)17, ChildSessionNativeMethods.ResolveChildSessionId(true, 17, 0));
        Assert.Null(ChildSessionNativeMethods.ResolveChildSessionId(true, uint.MaxValue, 0));
        Assert.Null(ChildSessionNativeMethods.ResolveChildSessionId(false, 0, 1168));
        Assert.Equal(5, Assert.Throws<Win32Exception>(() =>
            ChildSessionNativeMethods.ResolveChildSessionId(false, 0, 5)).NativeErrorCode);
    }
}
