using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using DesktopTwin.Input;
using DesktopTwin.Interop;

namespace DesktopTwin.Tests;

[Collection(WindowsDesktopTestGroup.Name)]
public sealed class RdpCaptureGestureTests
{
    [Fact]
    public void OrdinaryMouseDeliversPressDragAndReleaseToTheOriginalWindow() => RunOnSta(CheckObserver);

    [Fact]
    public void MessageFilterObservesNestedRdpMouseWindowsBeforeNativePreprocessing() => RunOnSta(CheckNestedFilter);

    [Fact]
    public void SwitchingToRelativeMotionDuringDragLeavesTheNativeButtonReleaseIntact() => RunOnSta(() =>
    {
        var window = new MouseWindow();
        window.CreateHandle(new System.Windows.Forms.CreateParams { Parent = (nint)(-3) });
        try
        {
            var relayed = new List<InputPacket>();
            using var capture = new RelativeMouseCapture(packet => { relayed.Add(packet); return true; }, (_, _, _) => { });
            capture.Observe(window.Handle, window.Handle);
            Dispatch(window.Handle, 0x204, 2, 0);

            Assert.True(capture.HasLegacyButtons);
            Assert.True(capture.TryHandleRelativeMouse(System.Windows.Forms.Message.Create(window.Handle, 0x200, 2, 0)));
            var rightUp = System.Windows.Forms.Message.Create(window.Handle, 0x205, 0, 0);
            Assert.False(capture.TryHandleRelativeMouse(rightUp));
            SendMessage(window.Handle, rightUp.Msg, rightUp.WParam, rightUp.LParam);
            Assert.Equal(new[] { 0x204, 0x205 }, window.MouseMessages.Select(message => message.Item1));
            Assert.Empty(relayed);
            Assert.False(capture.HasLegacyButtons);

            Assert.True(capture.TryHandleRelativeMouse(System.Windows.Forms.Message.Create(window.Handle, 0x201, 1, 0)));
            Assert.True(capture.TryHandleRelativeMouse(System.Windows.Forms.Message.Create(window.Handle, 0x202, 0, 0)));
            Assert.Equal(new[] { new InputPacket(InputOperation.Button, 1, 1), new InputPacket(InputOperation.Button, 1, 0) }, relayed);
        }
        finally { window.DestroyHandle(); }
    });

    [Fact]
    public void 未进入捕获前直接点击由输入窗口WndProc观察而不依赖WinForms消息过滤器() => RunOnSta(() =>
    {
        var window = new MouseWindow();
        window.CreateHandle(new System.Windows.Forms.CreateParams { Parent = (nint)(-3) });
        try
        {
            var observed = new List<int>();
            using var capture = new RelativeMouseCapture(
                _ => false,
                (message, _, _) => observed.Add(message));
            capture.Observe(window.Handle, window.Handle);
            Assert.Equal(window.Handle, capture.Handle);
            Assert.False(capture.Active);

            // SendMessage 不经过 Application.FilterMessage；WPF 中鼠标消息也不会
            // 进入 WinForms 过滤器。点击观察必须由 WndProc 子类化本身完成。
            SendMessage(window.Handle, 0x201, 1, 0);
            SendMessage(window.Handle, 0x202, 0, 0);

            Assert.Equal(new[] { 0x201 }, observed);
            Assert.False(capture.HasLegacyButtons);
            Assert.Equal(new[] { 0x201, 0x202 }, window.MouseMessages.Select(item => item.Item1));
        }
        finally
        {
            window.DestroyHandle();
        }
    });

    [Fact]
    public void 切换输入窗口后新窗口在未捕获时也能观察点击() => RunOnSta(() =>
    {
        var first = new MouseWindow();
        var second = new MouseWindow();
        first.CreateHandle(new System.Windows.Forms.CreateParams { Parent = (nint)(-3) });
        try
        {
            second.CreateHandle(new System.Windows.Forms.CreateParams { Parent = (nint)(-3) });
            try
            {
                var observed = new List<int>();
                using var capture = new RelativeMouseCapture(
                    _ => false,
                    (message, _, _) => observed.Add(message));
                capture.Observe(first.Handle, first.Handle);
                capture.Observe(second.Handle, second.Handle);
                Assert.Equal(second.Handle, capture.Handle);

                SendMessage(first.Handle, 0x201, 1, 0);
                SendMessage(second.Handle, 0x201, 1, 0);

                Assert.Equal(new[] { 0x201 }, observed);
                Assert.Single(first.MouseMessages);
                Assert.Single(second.MouseMessages);

                capture.Detach();
                Assert.Equal(0, capture.Handle);
            }
            finally { second.DestroyHandle(); }
        }
        finally { first.DestroyHandle(); }
    });

    [Fact]
    public void RejectedRelativeClickFallsThroughToTheNativeWindow() => RunOnSta(() =>
    {
        var released = false;
        using var capture = new RelativeMouseCapture(_ => false, (_, _, _) => { }, () => released = true);
        Assert.False(capture.TryHandleRelativeMouse(System.Windows.Forms.Message.Create(0, 0x201, 1, 0)));
        Assert.True(released);
        Assert.True(capture.HasLegacyButtons);
        Assert.False(capture.TryHandleRelativeMouse(System.Windows.Forms.Message.Create(0, 0x202, 0, 0)));
        Assert.False(capture.HasLegacyButtons);
    });

    [Fact]
    public void RegisteredMouseSizeQueryIsNotTreatedAsFailure()
    {
        // GetRegisteredRawInputDevices(NULL, ...) 返回 UINT_MAX + 122 是正常的
        // 数量查询结果；如果按失败处理，整个游戏鼠标捕获都无法启动。
        _ = RawMouseNative.RegisteredMouse();
    }

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "Native gesture observation did not finish.");
        failure?.Throw();
    }

    private static void CheckNestedFilter()
    {
        var root = new System.Windows.Forms.NativeWindow();
        var child = new System.Windows.Forms.NativeWindow();
        root.CreateHandle(new System.Windows.Forms.CreateParams { Parent = (nint)(-3) });
        try
        {
            child.CreateHandle(new System.Windows.Forms.CreateParams { Parent = root.Handle, Style = 0x40000000 });
            try
            {
                var clicks = 0;
                using var capture = new RelativeMouseCapture(_ => false, (_, _, _) => clicks++);
                capture.Observe(root.Handle, root.Handle);
                var message = System.Windows.Forms.Message.Create(child.Handle, 0x201, 1, 0);
                Assert.False(System.Windows.Forms.Application.FilterMessage(ref message));
                Assert.Equal(1, clicks);
                Assert.True(capture.HasLegacyButtons);
                var rightDown = System.Windows.Forms.Message.Create(child.Handle, 0x204, 2, 0);
                System.Windows.Forms.Application.FilterMessage(ref rightDown);
                var leftUp = System.Windows.Forms.Message.Create(child.Handle, 0x202, 0, 0);
                System.Windows.Forms.Application.FilterMessage(ref leftUp);
                Assert.True(capture.HasLegacyButtons);
                var rightUp = System.Windows.Forms.Message.Create(child.Handle, 0x205, 0, 0);
                System.Windows.Forms.Application.FilterMessage(ref rightUp);
                Assert.False(capture.HasLegacyButtons);
                Assert.Equal(2, clicks); // 左键和右键的拖动都能在按下时捕获。
                var outside = System.Windows.Forms.Message.Create(0, 0x201, 1, 0);
                Assert.False(System.Windows.Forms.Application.FilterMessage(ref outside));
                Assert.Equal(2, clicks);
                capture.Stop();
                Assert.False(System.Windows.Forms.Application.FilterMessage(ref message));
                Assert.Equal(3, clicks);
                Assert.True(capture.HasLegacyButtons);
                capture.Detach();
                Assert.False(capture.HasLegacyButtons);
                Assert.False(System.Windows.Forms.Application.FilterMessage(ref message));
                Assert.Equal(3, clicks);
            }
            finally { child.DestroyHandle(); }
        }
        finally { root.DestroyHandle(); }
    }

    private static void CheckObserver()
    {
        var first = new MouseWindow();
        var second = new MouseWindow();
        first.CreateHandle(new System.Windows.Forms.CreateParams { Parent = (nint)(-3) });
        try
        {
            second.CreateHandle(new System.Windows.Forms.CreateParams { Parent = (nint)(-3) });
            try
            {
                var observed = new List<int>();
                using var capture = new RelativeMouseCapture(_ => throw new InvalidOperationException("Unexpected injection"),
                    (message, _, _) => observed.Add(message));
                capture.Observe(first.Handle, first.Handle);
                Assert.Equal(first.Handle, capture.Handle);
                Assert.False(capture.Active);
                Dispatch(first.Handle, 0x201, 1, 0x006400c8);
                Dispatch(first.Handle, 0x200, 1, 0x006500c9);
                Dispatch(first.Handle, 0x202, 0, 0x006500c9);
                SendMessage(first.Handle, 0x204, 2, 0x006600ca);
                SendMessage(first.Handle, 0x205, 0, 0x006600ca);
                Assert.Equal(
                    new (int, nint, nint)[] { (0x201, 1, 0x006400c8), (0x200, 1, 0x006500c9),
                        (0x202, 0, 0x006500c9), (0x204, 2, 0x006600ca), (0x205, 0, 0x006600ca) },
                    first.MouseMessages);
                Assert.Equal(new[] { 0x201, 0x204 }, observed);
                Assert.False(capture.HasLegacyButtons);

                capture.Observe(second.Handle, second.Handle);
                Dispatch(first.Handle, 0x201, 1, 0);
                Dispatch(second.Handle, 0x104, 0x12, 0);
                Assert.Equal(new[] { 0x201, 0x204, 0x104 }, observed);

                capture.Detach();
                Dispatch(second.Handle, 0x201, 1, 0);
                Assert.Equal(3, observed.Count);
                Assert.Single(second.MouseMessages);
            }
            finally { second.DestroyHandle(); }
        }
        finally { first.DestroyHandle(); }
    }

    private static void Dispatch(nint window, int id, nint wParam, nint lParam)
    {
        var message = System.Windows.Forms.Message.Create(window, id, wParam, lParam);
        Assert.False(System.Windows.Forms.Application.FilterMessage(ref message));
        SendMessage(message.HWnd, message.Msg, message.WParam, message.LParam);
    }

    private sealed class MouseWindow : System.Windows.Forms.NativeWindow
    {
        internal List<(int, nint, nint)> MouseMessages { get; } = [];

        protected override void WndProc(ref System.Windows.Forms.Message message)
        {
            if (message.Msg is >= 0x200 and <= 0x20E)
                MouseMessages.Add((message.Msg, message.WParam, message.LParam));
            base.WndProc(ref message);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
}
