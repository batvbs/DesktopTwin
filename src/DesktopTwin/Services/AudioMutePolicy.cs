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

        // 读回不一致/读不到：当前连接到底有没有音频流是未知的。此时不能
        // 返回 AlreadySilent，否则用户会看到“已静音”但本机仍在播放。
        if (audioRedirectionDisabledForCurrentConnection is null)
        {
            return AudioMuteAction.UseReconnectFlow;
        }

        if (audioRedirectionDisabledForCurrentConnection == false)
        {
            return AudioMuteAction.ApplyThroughSession;
        }

        return muted ? AudioMuteAction.AlreadySilent : AudioMuteAction.UseReconnectFlow;
    }
}
