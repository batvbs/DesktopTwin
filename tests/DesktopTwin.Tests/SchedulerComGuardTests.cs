using System;
using DesktopTwin.Services;
using Microsoft.Win32;

namespace DesktopTwin.Tests;

public sealed class SchedulerComGuardTests
{
    [Fact]
    public void TaskSchedulerClsid_MatchesSystemRegistration()
    {
        using var localMachine = RegistryKey.OpenBaseKey(
            RegistryHive.LocalMachine,
            RegistryView.Registry64);

        var key = localMachine.OpenSubKey(
            ChildSessionProcessLauncher.UserClassesPrefix + @"\Schedule.Service\CLSID");
        if (key is null)
        {
            Assert.Fail(
                @"读不到 HKLM\" + ChildSessionProcessLauncher.UserClassesPrefix
                + @"\Schedule.Service\CLSID，无法验证 CLSID 常量。");
            return;
        }

        using (key)
        {
            var actual = key.GetValue(null) as string;
            Assert.False(
                string.IsNullOrWhiteSpace(actual),
                @"HKLM\" + ChildSessionProcessLauncher.UserClassesPrefix
                + @"\Schedule.Service\CLSID 的默认值（CLSID）为空。");

            Assert.Equal(
                ChildSessionProcessLauncher.TaskSchedulerClsid,
                actual,
                ignoreCase: true);
        }
    }

    [Fact]
    public void UserClassesPrefix_PointsAtExistingUserHiveLocation()
    {
        using var prefix = Registry.CurrentUser.OpenSubKey(
            ChildSessionProcessLauncher.UserClassesPrefix);

        Assert.NotNull(prefix);

        using var clsid = Registry.CurrentUser.OpenSubKey(
            ChildSessionProcessLauncher.UserClassesPrefix + @"\CLSID");

        if (clsid is not null)
        {
            Assert.EndsWith(
                @"\" + ChildSessionProcessLauncher.UserClassesPrefix + @"\CLSID",
                clsid.Name,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ThrowIfOverridePresent_NoOverride_DoesNotThrow()
    {
        ChildSessionProcessLauncher.ThrowIfOverridePresent(
            clsidOverride: false,
            progIdOverride: false);
    }

    [Fact]
    public void ThrowIfOverridePresent_ClsidOverride_ThrowsAndNamesClsidKey()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ChildSessionProcessLauncher.ThrowIfOverridePresent(
                clsidOverride: true,
                progIdOverride: false));

        Assert.Contains(ChildSessionProcessLauncher.TaskSchedulerClsid, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CLSID", exception.Message, StringComparison.Ordinal);

        Assert.DoesNotContain(
            ChildSessionProcessLauncher.UserClassesPrefix + @"\Schedule.Service",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ThrowIfOverridePresent_ProgIdOverride_ThrowsAndNamesProgIdKey()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ChildSessionProcessLauncher.ThrowIfOverridePresent(
                clsidOverride: false,
                progIdOverride: true));

        Assert.Contains("Schedule.Service", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            ChildSessionProcessLauncher.TaskSchedulerClsid,
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ThrowIfOverridePresent_BothOverrides_ReportsClsidKeyFirst()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ChildSessionProcessLauncher.ThrowIfOverridePresent(
                clsidOverride: true,
                progIdOverride: true));

        Assert.Contains(ChildSessionProcessLauncher.TaskSchedulerClsid, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            ChildSessionProcessLauncher.UserClassesPrefix + @"\Schedule.Service",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void EnvironmentProbe_CurrentUserHasNoSchedulerComOverride()
    {
        try
        {
            ChildSessionProcessLauncher.EnsureNoUserClassOverride();
        }
        catch (InvalidOperationException exception)
        {
            Assert.Fail(
                "当前用户的 HKCU 下存在任务计划程序的 COM 注册覆盖，或该键无法读取。"
                + Environment.NewLine
                + "请检查以下两个键是否存在："
                + Environment.NewLine
                + @"  HKCU\" + ChildSessionProcessLauncher.UserClassesPrefix
                + @"\CLSID\" + ChildSessionProcessLauncher.TaskSchedulerClsid
                + Environment.NewLine
                + @"  HKCU\" + ChildSessionProcessLauncher.UserClassesPrefix + @"\Schedule.Service"
                + Environment.NewLine
                + "原始信息：" + exception.Message);
        }
    }
}
