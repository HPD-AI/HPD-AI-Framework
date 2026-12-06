using System.ComponentModel.DataAnnotations;

namespace HPD.Agent.Bots.Slack;

/// <summary>
/// Configuration for <see cref="SlackBot"/>.
/// Bind via <c>builder.Services.Configure&lt;SlackBotConfig&gt;(config.GetSection("Slack"))</c>.
/// </summary>
/// <remarks>
/// Who answers is set by the inherited <see cref="BotChannelConfig.Binding"/> (or
/// <see cref="BotChannelConfig.Route"/>); with neither, the runtime's default agent answers. Each Slack thread is one
/// conversation, keyed <c>slack</c> / <c>{team}:{channel}:{thread_ts}</c>.
/// </remarks>
public class SlackBotConfig : BotChannelConfig
{
    /// <summary>
    /// Slack signing secret used to verify inbound webhook signatures.
    /// Found in your Slack App dashboard → Basic Information → App Credentials.
    /// </summary>
    [Required]
    public string SigningSecret
    {
        get;
        set => field = value?.Trim()
            ?? throw new ArgumentNullException(nameof(value));
    } = string.Empty;

    /// <summary>
    /// Bot User OAuth Token (xoxb-...).
    /// For multi-workspace deployments, leave empty and resolve per-request
    /// via <c>ISecretResolver</c> under the key <c>"slack:BotToken:{teamId}"</c>.
    /// </summary>
    [Required]
    public string BotToken
    {
        get;
        set => field = value?.Trim()
            ?? throw new ArgumentNullException(nameof(value));
    } = string.Empty;

    /// <summary>
    /// Bot user ID (U_xxx). If omitted, fetched via <c>auth.test</c> on first request
    /// and cached for the process lifetime. Used to suppress echo loops on self-messages.
    /// </summary>
    public string? BotUserId { get; set; }

    /// <summary>
    /// The largest file shared in a message that is downloaded and given to the agent. A larger file is named in the
    /// message's text instead. Default: 20 MB.
    /// </summary>
    public long MaxAttachmentBytes { get; set; } = 20 * 1024 * 1024;

    /// <summary>
    /// Use Slack's native <c>chat.startStream</c> / <c>chat.appendStream</c> / <c>chat.stopStream</c>
    /// API in assistant threads (a thread of a direct message with the app), streaming to the user whose message
    /// started the turn. Other conversations post a placeholder and edit it, regardless of this setting.
    /// Requires the Assistants feature flag and <c>assistants:write</c> OAuth scope.
    /// Default: false — PostAndEdit works everywhere with no feature flag.
    /// </summary>
    public bool UseNativeStreaming { get; set; } = false;

    /// <summary>
    /// App-level token (xapp-...) with <c>connections:write</c> scope.
    /// When set, <c>SlackSocketModeService</c> is registered as a BackgroundService and
    /// events are delivered over a persistent outbound WebSocket — no public URL required.
    /// When null (default), HTTP Events API mode is used (<c>MapSlackWebhook()</c> required).
    /// </summary>
    public string? AppToken { get; set; }
}
