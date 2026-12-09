using System.ComponentModel.DataAnnotations;

namespace HPD.Agent.Bots.Discord;

/// <summary>
/// Configuration for <see cref="DiscordBot"/>.
/// </summary>
/// <remarks>
/// Who answers is set by the inherited <see cref="BotChannelConfig.Binding"/> (or
/// <see cref="BotChannelConfig.Route"/>); with neither, the runtime's default agent answers. Each thread, direct
/// message, or channel used through slash commands is one conversation, keyed <c>discord</c> /
/// <c>{guild}:{channel}:{thread}</c>.
/// </remarks>
public class DiscordBotConfig : BotChannelConfig
{
    /// <summary>
    /// Discord application public key, stored as a 64-character hex string.
    /// </summary>
    [Required]
    public string PublicKey
    {
        get;
        set => field = value?.Trim().ToLowerInvariant()
            ?? throw new ArgumentNullException(nameof(value));
    } = string.Empty;

    /// <summary>
    /// Discord bot token. The value should not include the "Bot " prefix.
    /// </summary>
    [Required]
    public string BotToken
    {
        get;
        set => field = value?.Trim()
            ?? throw new ArgumentNullException(nameof(value));
    } = string.Empty;

    /// <summary>
    /// Discord application ID. Used for interaction webhook follow-ups.
    /// </summary>
    [Required]
    public string ApplicationId
    {
        get;
        set => field = value?.Trim()
            ?? throw new ArgumentNullException(nameof(value));
    } = string.Empty;

    /// <summary>
    /// Role IDs whose mentions trigger the agent in Gateway mode.
    /// </summary>
    public IReadOnlyList<string> MentionRoleIds { get; set; } = [];

    /// <summary>
    /// Bot token used by the optional Gateway listener. When null, Gateway mode is disabled.
    /// </summary>
    public string? GatewayToken { get; set; }

    /// <summary>
    /// The largest attachment of a message that is downloaded and given to the agent. A larger one is named in the
    /// message's text instead. Default: 20 MB.
    /// </summary>
    public long MaxAttachmentBytes { get; set; } = 20 * 1024 * 1024;

    /// <summary>
    /// Absolute URL of this app's Discord webhook endpoint. Gateway mode forwards
    /// MESSAGE_CREATE and reaction events to this URL so they reuse HTTP dispatch.
    /// </summary>
    public string? GatewayForwardUrl { get; set; }

    /// <summary>
    /// How long a Gateway session runs before reconnecting.
    /// </summary>
    public TimeSpan GatewaySessionDuration { get; set; } = TimeSpan.FromMinutes(10);
}
