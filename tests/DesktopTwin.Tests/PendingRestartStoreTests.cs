using System;
using System.IO;
using DesktopTwin.Services;

namespace DesktopTwin.Tests;

/// <summary>
/// 多项修复连续执行时的待重启状态机。
///
/// 这是很常见的现场：服务键、ServiceDll、RDP 策略可能同时有问题，
/// 连续修完后只应保留第一次修改前的回滚基线。
/// </summary>
public sealed class PendingRestartStoreTests
{
    [Fact]
    public void 多项修复只保留最早的基线()
    {
        WithStore((store, root) =>
        {
            var marker = Path.Combine(root, "pending-restart.flag");
            var candidate = Path.Combine(root, "pending-restart.candidate");

            File.WriteAllText(candidate, "first");
            store.PromoteCandidate();
            Assert.Equal("first", File.ReadAllText(marker));
            Assert.False(File.Exists(candidate));

            // 第二次修复：候选已经被第一次的修改污染，不能覆盖正式标记。
            File.WriteAllText(candidate, "second");
            store.PromoteCandidate();
            Assert.Equal("first", File.ReadAllText(marker));
            Assert.False(File.Exists(candidate));

            // 第二次修复失败也不能清掉第一次的待重启状态。
            store.HandleFailure(wroteAnything: true);
            Assert.Equal("first", File.ReadAllText(marker));

            store.Clear();
            Assert.False(store.HasPending);
        });
    }

    [Fact]
    public void 首次修复部分写入失败时保留待生效状态()
    {
        WithStore((store, root) =>
        {
            var marker = Path.Combine(root, "pending-restart.flag");
            var candidate = Path.Combine(root, "pending-restart.candidate");

            File.WriteAllText(candidate, "partial");
            store.HandleFailure(wroteAnything: true);

            Assert.True(store.HasPending);
            Assert.Equal("partial", File.ReadAllText(marker));
            Assert.False(File.Exists(candidate));
        });
    }

    [Fact]
    public void 什么都没写入时失败不留下待生效状态()
    {
        WithStore((store, root) =>
        {
            var candidate = Path.Combine(root, "pending-restart.candidate");
            File.WriteAllText(candidate, "none");

            store.HandleFailure(wroteAnything: false);

            Assert.False(store.HasPending);
            Assert.False(File.Exists(candidate));
        });
    }

    private static void WithStore(Action<PendingRestartStore, string> action)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "desktoptwin-pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            action(new PendingRestartStore(root), root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
