using HPD.Agent.Channels;

namespace HPD.Agent.Bots.WhatsApp;

/// <summary>
/// A WhatsApp chat as a runtime channel: the business phone number and the user it talks to. Its key is
/// <c>whatsapp</c> / <c>{phone_number_id}:{wa_id}</c>.
/// </summary>
/// <param name="PhoneNumberId">The business phone number ID that received the message.</param>
/// <param name="WaId">The user's WhatsApp ID.</param>
internal sealed record WhatsAppConversation(string PhoneNumberId, string WaId)
{
    public const string Kind = "whatsapp";

    public ChannelKey Key => new(Kind, $"{PhoneNumberId}:{WaId}");

    /// <summary>The chat's <see cref="WhatsAppThreadId"/>, as <see cref="WhatsAppBot.PostMessageAsync"/> takes it.</summary>
    public string ThreadId => WhatsAppThreadId.Format(PhoneNumberId, WaId);

    /// <summary>The conversation of <paramref name="key"/>; null when it is not a WhatsApp key.</summary>
    public static WhatsAppConversation? TryParse(ChannelKey key)
    {
        if (key.Kind != Kind)
            return null;
        var parts = key.Value.Split(':');
        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0
            ? new WhatsAppConversation(parts[0], parts[1])
            : null;
    }

    public static WhatsAppConversation Parse(ChannelKey key) =>
        TryParse(key) ?? throw new ArgumentException($"'{key}' is not a WhatsApp conversation.", nameof(key));
}

/// <summary>
/// The <c>ClientInputId</c> of a WhatsApp message, <c>whatsapp:{wamid}</c>: Meta retries a webhook for days, and a
/// message delivered again is admitted once.
/// </summary>
internal static class WhatsAppInputId
{
    private const string Prefix = "whatsapp:";

    public static string ForMessage(string wamid) => Prefix + wamid;

    /// <summary>The <c>wamid</c> of a message's ID; false for another input.</summary>
    public static bool TryParse(string? clientInputId, out string wamid)
    {
        wamid = "";
        if (clientInputId is null || !clientInputId.StartsWith(Prefix, StringComparison.Ordinal) || clientInputId.Length == Prefix.Length)
            return false;
        wamid = clientInputId[Prefix.Length..];
        return true;
    }
}
