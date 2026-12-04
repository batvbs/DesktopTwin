using System.IO;
using DesktopTwin.Input;

namespace DesktopTwin.Tests;

public sealed class RelativeInputTests
{
    [Fact]
    public void ShortReleaseChordAndClickAreRememberedBetweenTimerSamples()
    {
        var gesture = new CaptureReleaseGesture();
        gesture.ObserveMessage(0x100, 0x11, false);
        gesture.ObserveMessage(0x104, 0x12, true);
        gesture.ObserveMessage(0x105, 0x12, false);
        gesture.ObserveMessage(0x101, 0x11, false);
        gesture.ObserveModifiers(false, false);
        Assert.True(gesture.Released);
        gesture.ObserveMessage(0x201, 1, false);
        gesture.ObserveMessage(0x202, 0, false);
        gesture.ObserveModifiers(false, false);
        Assert.False(gesture.Released);
    }

    [Fact]
    public void AltMenuClickKeepsManualReleaseAndFocusLossClearsStaleModifiers()
    {
        var gesture = new CaptureReleaseGesture();
        gesture.ObserveModifiers(true, true);
        gesture.ObserveMessage(0x201, 1, true);
        Assert.True(gesture.Released);
        gesture.ObserveMessage(0x104, 0x12, true);
        gesture.ObserveMessage(0x201, 1, false);
        Assert.True(gesture.Released);
        gesture.ClearModifiers();
        Assert.True(gesture.Released);
        gesture.ObserveMessage(0x203, 1, false);
        Assert.False(gesture.Released);
    }

    [Fact]
    public void ReleaseGestureAcceptsEitherModifierOrderAndLeftOrRightKeys()
    {
        foreach (var alt in new[] { 0x12, 0xA4, 0xA5 })
        foreach (var control in new[] { 0x11, 0xA2, 0xA3 })
        {
            var gesture = new CaptureReleaseGesture();
            gesture.ObserveMessage(0x104, alt, true);
            gesture.ObserveModifiers(false, false);
            gesture.ObserveMessage(0x100, control, false);
            Assert.True(gesture.Released);
            gesture.ClearModifiers();
            gesture.ObserveMessage(0x201, 1, false);
            Assert.False(gesture.Released);
            gesture.ObserveMessage(0x100, 0x41, false);
            gesture.ObserveMessage(0x101, 0x41, false);
            Assert.False(gesture.Released);
        }
    }

    [Fact]
    public void RawRelativeMotionIsUnscaledAndAbsoluteDevicesRebaseOnDeviceOrDisplayChange()
    {
        var mouse = new RawMouseDeltas();
        Assert.Equal((17, -9), mouse.Read(1, 0, 17, -9, 1920, 1080));
        Assert.Equal((0, 0), mouse.Read(1, 1, 0, 0, 1920, 1080));
        Assert.Equal((1919, 1079), mouse.Read(1, 1, 65535, 65535, 1920, 1080));
        Assert.Equal((0, 0), mouse.Read(2, 1, 0, 0, 1920, 1080));
        Assert.Equal((0, 0), mouse.Read(2, 3, 65535, 65535, 3840, 1080));
        Assert.Equal((0, 0), mouse.Read(2, 3, -1, 0, 3840, 1080));
        Assert.Equal((0, 0), mouse.Read(2, 3, 32768, 0, 3840, 1080));
        mouse.Reset();
        Assert.Equal((0, 0), mouse.Read(2, 3, 65535, 0, 3840, 1080));
    }

    [Theory]
    [InlineData(0, 1080, 0, 0)]
    [InlineData(1920, 0, 0, 0)]
    [InlineData(1920, 1080, -1, 0)]
    [InlineData(1920, 1080, 65536, 0)]
    [InlineData(1920, 1080, 0, -1)]
    [InlineData(1920, 1080, 0, 65536)]
    public void InvalidAbsoluteMotionClearsThePreviousPosition(int width, int height, int x, int y)
    {
        var mouse = new RawMouseDeltas();
        Assert.Equal((0, 0), mouse.Read(1, 1, 0, 0, 1920, 1080));
        Assert.Equal((0, 0), mouse.Read(1, 1, x, y, width, height));
        Assert.Equal((0, 0), mouse.Read(1, 1, 65535, 65535, 1920, 1080));
        Assert.Equal((-1919, -1079), mouse.Read(1, 1, 0, 0, 1920, 1080));
    }

    [Theory]
    [InlineData(2, 1, 1920, 1080)]
    [InlineData(1, 1, 3840, 1080)]
    [InlineData(1, 1, 1920, 2160)]
    [InlineData(1, 3, 1920, 1080)]
    public void AbsoluteMotionRebasesWhenOneDeviceOrDisplayPropertyChanges(int device, ushort flags, int width, int height)
    {
        var mouse = new RawMouseDeltas();
        Assert.Equal((0, 0), mouse.Read(1, 1, 0, 0, 1920, 1080));
        Assert.Equal((0, 0), mouse.Read(device, flags, 65535, 65535, width, height));
        Assert.Equal((1 - width, 1 - height), mouse.Read(device, flags, 0, 0, width, height));
    }
}
