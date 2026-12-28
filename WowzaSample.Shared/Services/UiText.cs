namespace WowzaSample.Services;

/// <summary>
/// R4 i18n: tiny code-first dictionary — no resource assemblies (a demo does
/// not need satellite packaging), the CLIENT strings only (hub-provided
/// decline/reason strings stay English, documented). The resolved language
/// arrives via window.appConfig.lang (server: Ui:Language, else Accept-Language)
/// and is set once by Home before anything renders strings.
/// </summary>
public static class UiText
{
    public const string DefaultLang = "en";

    /// <summary>Process default; the server seeds it from Ui:Language at startup,
    /// the WASM client re-sets it per browser from appConfig.lang.</summary>
    public static string Lang { get; set; } = DefaultLang;

    public static bool IsChinese => Lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    /// <summary>Translate a key (falls back to English, then to the key itself).</summary>
    public static string T(string key)
        => (IsChinese && Zh.TryGetValue(key, out var zh) ? zh : null)
         ?? (En.TryGetValue(key, out var en) ? en : key);

    /// <summary>Translate + format ({0} placeholders; null args render empty).</summary>
    public static string F(string key, params object?[] args)
        => string.Format(T(key), args);

    /// <summary>Resolve "auto"/raw Accept-Language to a supported tag.</summary>
    public static string Normalize(string? requested, string? acceptLanguage = null)
    {
        if (!string.IsNullOrWhiteSpace(requested) && !requested.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return requested.Trim().ToLowerInvariant().StartsWith("zh") ? "zh" : "en";
        }

        return acceptLanguage is not null && acceptLanguage.Contains("zh", StringComparison.OrdinalIgnoreCase)
            ? "zh"
            : "en";
    }

    private static readonly Dictionary<string, string> En = new(StringComparer.Ordinal)
    {
        ["status_disconnected"] = "Disconnected",
        ["status_idle"] = "Idle",
        ["status_calling"] = "Calling {0}...",
        ["status_incall"] = "In Call",
        ["transport_init"] = "Initializing…",
        ["connecting_mic"] = "Requesting microphone access…",
        ["connecting_signaling"] = "Connecting to signaling server…",
        ["connected_as"] = "Connected as {0}",
        ["mic_ready"] = "Microphone ready: {0}",
        ["mic_unavailable"] = "Microphone unavailable: {0}",
        ["connect_failed"] = "Failed to connect: {0}",
        ["reconnected"] = "Reconnected to signaling server!",
        ["connection_lost"] = "Connection lost. Reconnecting…",
        ["disconnected"] = "Disconnected from signaling server.",
        ["left_lobby"] = "Left the lobby.",
        ["server_updating"] = "Server is updating — reconnecting…",
        ["no_answer"] = "{0} did not answer.",
        ["incoming_timeout"] = "Incoming call from {0} timed out — auto-declined.",
        ["peer_lost"] = "Lost {0} ({1}).",
        ["call_lost"] = "Call to {0} was lost ({1}).",
        ["wowza_start"] = "Publishing to Wowza (WHIP).",
        ["wowza_stop"] = "Stopped publishing to Wowza.",
        ["wowza_dropped"] = "Wowza publish was interrupted (media path failed).",
        ["share_start"] = "Sharing your screen with everyone in the call.",
        ["share_stop"] = "Stopped sharing your screen.",
        ["share_denied"] = "Screen share was cancelled or denied.",
        ["chat_no_channel"] = "No chat channel is open for this call yet — message not sent.",
        ["ui_call_status"] = "Call Status:",
        ["ui_mute"] = "Mute",
        ["ui_unmute"] = "Unmute",
        ["ui_hangup"] = "Hang Up",
        ["ui_wowza"] = "Publish to Wowza",
        ["ui_wowza_stop"] = "Stop Wowza Publish",
        ["ui_share"] = "Share Screen",
        ["ui_share_stop"] = "Stop Sharing",
        ["ui_leave"] = "Leave Lobby",
        ["ui_room"] = "Room",
        ["ui_online_users"] = "Room {0} — Online Users",
        ["ui_no_others"] = "No other users online",
        ["ui_waiting"] = "Waiting for connection…",
        ["ui_me"] = "Me",
        ["ui_incall"] = "In Call",
        ["ui_available"] = "Available",
        ["ui_call_aria"] = "Call {0}",
        ["ui_recent"] = "Recent Calls",
        ["ui_chat_history"] = "Chat History",
        ["ui_this_browser"] = "(this browser)",
        ["ui_more_users"] = "+{0} more users (dial them from a quieter room)",
        ["ui_chat"] = "Chat",
        ["ui_e2ee"] = "End-to-end encrypted (unauthenticated ECDH - demo grade)",
        ["ui_typing"] = "is typing…",
        ["ui_chat_placeholder"] = "Type a message…",
        ["ui_send"] = "Send",
        ["ui_dismiss"] = "Dismiss notification",
        ["ui_webrtc"] = "WebRTC:",
        ["ui_webrtc_up"] = "Connected",
        ["ui_webrtc_pending"] = "Connecting…",
        ["ui_measuring"] = "measuring…",
        ["ui_loss"] = "loss",
        ["ui_jitter"] = "jitter",
        ["ui_conn_type"] = "Connection Type",
        ["ui_audio"] = "Audio",
        ["dlg_welcome"] = "Welcome to WebRTC Audio Caller",
        ["dlg_enter_name"] = "Please enter your name to join:",
        ["dlg_your_name"] = "Your name",
        ["dlg_join"] = "Join",
        ["dlg_incoming"] = "Incoming Call",
        ["dlg_calling_you"] = "is calling you…",
        ["dlg_accept"] = "Accept",
        ["dlg_decline"] = "Decline",
    };

    private static readonly Dictionary<string, string> Zh = new(StringComparer.Ordinal)
    {
        ["status_disconnected"] = "已断开",
        ["status_idle"] = "空闲中",
        ["status_calling"] = "正在呼叫 {0}…",
        ["status_incall"] = "通话中",
        ["transport_init"] = "初始化中…",
        ["connecting_mic"] = "正在请求麦克风权限…",
        ["connecting_signaling"] = "正在连接信令服务器…",
        ["connected_as"] = "已连接：{0}",
        ["mic_ready"] = "麦克风就绪：{0}",
        ["mic_unavailable"] = "麦克风不可用：{0}",
        ["connect_failed"] = "连接失败：{0}",
        ["reconnected"] = "已重新连接信令服务器！",
        ["connection_lost"] = "连接丢失，正在重连…",
        ["disconnected"] = "已与信令服务器断开。",
        ["left_lobby"] = "已离开大厅。",
        ["server_updating"] = "服务器正在更新 — 自动重连中…",
        ["no_answer"] = "{0} 未接听。",
        ["incoming_timeout"] = "来自 {0} 的来电已超时 — 自动拒接。",
        ["peer_lost"] = "与 {0} 的连接中断（{1}）。",
        ["call_lost"] = "与 {0} 的通话中断（{1}）。",
        ["wowza_start"] = "正在推流到 Wowza（WHIP）。",
        ["wowza_stop"] = "已停止 Wowza 推流。",
        ["wowza_dropped"] = "Wowza 推流中断（媒体链路故障）。",
        ["share_start"] = "正在向会议全员共享屏幕。",
        ["share_stop"] = "已停止屏幕共享。",
        ["share_denied"] = "屏幕共享已取消或被拒绝。",
        ["chat_no_channel"] = "本通话的聊天通道尚未就绪 — 消息未发送。",
        ["ui_call_status"] = "通话状态：",
        ["ui_mute"] = "静音",
        ["ui_unmute"] = "取消静音",
        ["ui_hangup"] = "挂断",
        ["ui_wowza"] = "推流到 Wowza",
        ["ui_wowza_stop"] = "停止 Wowza 推流",
        ["ui_share"] = "共享屏幕",
        ["ui_share_stop"] = "停止共享",
        ["ui_leave"] = "离开大厅",
        ["ui_room"] = "房间",
        ["ui_online_users"] = "房间 {0} — 在线用户",
        ["ui_no_others"] = "暂无其他用户在线",
        ["ui_waiting"] = "等待连接…",
        ["ui_me"] = "我",
        ["ui_incall"] = "通话中",
        ["ui_available"] = "空闲",
        ["ui_call_aria"] = "呼叫 {0}",
        ["ui_recent"] = "最近通话",
        ["ui_chat_history"] = "聊天记录",
        ["ui_this_browser"] = "（本浏览器）",
        ["ui_more_users"] = "另有 {0} 名用户（换个空闲房间拨打）",
        ["ui_chat"] = "聊天",
        ["ui_e2ee"] = "端到端加密（未认证 ECDH，演示级）",
        ["ui_typing"] = "正在输入…",
        ["ui_chat_placeholder"] = "输入消息…",
        ["ui_send"] = "发送",
        ["ui_dismiss"] = "关闭通知",
        ["ui_webrtc"] = "WebRTC：",
        ["ui_webrtc_up"] = "已连接",
        ["ui_webrtc_pending"] = "连接中…",
        ["ui_measuring"] = "测量中…",
        ["ui_loss"] = "丢包",
        ["ui_jitter"] = "抖动",
        ["ui_conn_type"] = "连接类型",
        ["ui_audio"] = "音频",
        ["dlg_welcome"] = "欢迎使用 WebRTC 语音呼叫",
        ["dlg_enter_name"] = "请输入你的名字以加入：",
        ["dlg_your_name"] = "你的名字",
        ["dlg_join"] = "加入",
        ["dlg_incoming"] = "来电",
        ["dlg_calling_you"] = "正在呼叫你…",
        ["dlg_accept"] = "接听",
        ["dlg_decline"] = "拒接",
    };
}
