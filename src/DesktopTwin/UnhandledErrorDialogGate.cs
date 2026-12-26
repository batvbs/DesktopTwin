using System;
using System.Collections.Generic;

namespace DesktopTwin;

/// <summary>
/// 限制界面线程未处理异常的错误提示框：同一时间只允许显示一个提示框，
/// 且同一错误最多提示 <see cref="MaxPromptsPerError"/> 次。
///
/// MessageBox.Show 会启动嵌套消息循环，嵌套期间再次触发的异常会重入
/// DispatcherUnhandledException；不加限制时会不断弹窗盖住第一条错误。
/// </summary>
internal sealed class UnhandledErrorDialogGate
{
    internal const int MaxPromptsPerError = 3;

    private readonly Dictionary<string, int> _promptCounts = new(StringComparer.Ordinal);
    private bool _dialogOpen;

    internal bool TryBeginPrompt(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_dialogOpen)
        {
            return false;
        }

        var root = exception.GetBaseException();
        var signature = $"{root.GetType().FullName}|{root.HResult}|{root.Message}";
        _promptCounts.TryGetValue(signature, out var count);
        if (count >= MaxPromptsPerError)
        {
            return false;
        }

        _promptCounts[signature] = count + 1;
        _dialogOpen = true;
        return true;
    }

    internal void EndPrompt() => _dialogOpen = false;
}
