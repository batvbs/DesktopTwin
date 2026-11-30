using System;
using System.IO;
using System.Text.Json;

namespace DesktopTwin.Services;

/// <summary>
/// 「已写配置、待重启生效」的现场保存。
///
/// 关键约束：多项修复连续执行时，只保留**第一次**修改前的备份基线。
/// 否则第二次修复会把「包含第一次修改」的状态当成回滚基线，
/// 重启失败时第一次修改会残留，回滚等于没回滚。
/// </summary>
internal sealed class PendingRestartStore
{
    private readonly string _markerPath;
    private readonly string _candidatePath;

    internal PendingRestartStore(string root)
    {
        _markerPath = Path.Combine(root, "pending-restart.flag");
        _candidatePath = Path.Combine(root, "pending-restart.candidate");
    }

    internal bool HasPending => File.Exists(_markerPath);

    /// <summary>
    /// 把本次修复的候选基线提升为正式标记；已有正式标记时保留最早的基线。
    /// </summary>
    internal void PromoteCandidate()
    {
        try
        {
            if (HasPending)
            {
                DiscardCandidate();
                return;
            }

            if (File.Exists(_candidatePath))
            {
                File.Move(_candidatePath, _markerPath, overwrite: true);
                return;
            }

            // 备份失败时仍然标记待重启；回滚只能退到任务开始时导出的快照。
            File.WriteAllText(
                _markerPath,
                JsonSerializer.Serialize(new PendingRestartState(
                    DateTime.Now.ToString("o"),
                    null,
                    null,
                    null)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("写入待重启标记失败。", exception);
        }
    }

    internal void DiscardCandidate()
    {
        try
        {
            File.Delete(_candidatePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("删除待重启候选文件失败。", exception);
        }
    }

    /// <summary>
    /// 单项修复失败时的收尾。
    ///
    /// - 已有更早的待重启基线：保留它，只丢弃本次候选；
    /// - 本次已经写入了部分值：提升候选，保留回滚能力和待生效提示；
    /// - 什么都没写：丢弃候选即可。
    /// </summary>
    internal void HandleFailure(bool wroteAnything)
    {
        if (HasPending)
        {
            DiscardCandidate();
            return;
        }

        if (wroteAnything)
        {
            PromoteCandidate();
            return;
        }

        DiscardCandidate();
    }

    internal void Clear()
    {
        try
        {
            File.Delete(_markerPath);
            File.Delete(_candidatePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("删除待重启标记失败。", exception);
        }
    }
}
