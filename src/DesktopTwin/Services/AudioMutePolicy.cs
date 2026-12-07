namespace DesktopTwin.Services;

/// <summary>
/// 当前这次静音切换应该走哪条路径。
/// </summary>
internal enum AudioMuteAction
{
    /// <summary>保存设置并走原来的重连流程（或下次连接生效）。</summary>
    UseReconnectFlow,

    /// <summary>用 WASAPI 静音/恢复本机音频会话，不重连。</summary>
    ApplyThroughSession,

    /// <summary>本次连接本来就没有音频流，静音无需再做任何事。</summary>
    AlreadySilent
}

internal static class AudioMutePolicy
{
    /// <summary>
    /// 只有“当前连接确实开着音频重定向”时，WASAPI 才有意义。
    /// 静音模式建立/重连的连接，服务器不发音频，恢复必须重连。
    /// </summary>
    internal static AudioMuteAction Decide(
        bool connected,
        bool? audioRedirectionDisabledForCurrentConnection,
        bool muted)
    {
        if (!connected)
        {
            return AudioMuteAction.UseReconnectFlow;
        }

        // 读回不一致/读不到：当前连接到底有没有音频流是未知的。
        // 不能直接返回 AlreadySilent（会误报已静音），也不应直接重连：
        // 先尝试 WASAPI，只有找不到当前进程音频会话时才回退重连。
        if (audioRedirectionDisabledForCurrentConnection is null)
        {
            return AudioMuteAction.ApplyThroughSession;
        }

        if (audioRedirectionDisabledForCurrentConnection == false)
        {
            return AudioMuteAction.ApplyThroughSession;
        }

        return muted ? AudioMuteAction.AlreadySilent : AudioMuteAction.UseReconnectFlow;
    }
}
