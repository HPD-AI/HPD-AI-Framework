using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Core.Models;

namespace HPD.Agent.Bots.Teams;

/// <summary>
/// Minimal Teams turn surface consumed by the HPD bridge. It keeps most bot
/// logic testable without requiring a full Agents SDK turn test toolharness.
/// </summary>
internal interface ITeamsTurn
{
    string Text { get; }

    string ConversationId { get; }

    string ServiceUrl { get; }

    string? ActivityName { get; }

    /// <summary>The activity's ID, the message's ID in its conversation.</summary>
    string? ActivityId { get; }

    /// <summary>The sender's Teams user ID.</summary>
    string? FromId { get; }

    /// <summary>The sender's display name.</summary>
    string? FromName { get; }

    string? ReplyToId { get; }

    string? TenantId { get; }

    IReadOnlyDictionary<string, string> Values { get; }

    IReadOnlyList<InputFile> InputFiles { get; }

    Task QueueInformativeUpdateAsync(string text, CancellationToken ct);

    void QueueTextChunk(string text);

    Task SendTextAsync(string text, CancellationToken ct);

    Task SendCardAsync(TeamsAdaptiveCard card, CancellationToken ct);

    Task EndStreamAsync(CancellationToken ct);

    /// <summary>The way to post into this turn's conversation after the turn ends, as <paramref name="appId"/>.</summary>
    ITeamsConversationHandle Proactive(string appId);
}

/// <summary>
/// Posts into a Teams conversation outside any open Teams turn: the adapter that received the conversation's messages
/// and the conversation's reference.
/// </summary>
internal interface ITeamsConversationHandle
{
    Task SendTextAsync(string text, CancellationToken ct);

    Task SendCardAsync(TeamsAdaptiveCard card, CancellationToken ct);
}

/// <summary>Continues a conversation through the M365 Agents SDK adapter with its stored reference.</summary>
internal sealed class TeamsSdkConversationHandle(IChannelAdapter adapter, ConversationReference reference, string appId)
    : ITeamsConversationHandle
{
    public Task SendTextAsync(string text, CancellationToken ct) => SendAsync(MessageFactory.Text(text), ct);

    public Task SendCardAsync(TeamsAdaptiveCard card, CancellationToken ct) =>
        SendAsync(MessageFactory.Attachment(new Attachment { ContentType = ContentTypes.AdaptiveCard, Content = card }), ct);

    private Task SendAsync(IActivity activity, CancellationToken ct) =>
        adapter.ContinueConversationAsync(appId, reference, async (context, token) => await context.SendActivityAsync(activity, token), ct);
}

internal sealed class TeamsSdkTurn(ITurnContext context, ITurnState? turnState = null) : ITeamsTurn
{
    public string Text => context.Activity.Text ?? string.Empty;

    public string ConversationId => context.Activity.Conversation?.Id
        ?? throw new InvalidOperationException("Teams activity is missing conversation ID.");

    public string ServiceUrl => context.Activity.ServiceUrl
        ?? throw new InvalidOperationException("Teams activity is missing service URL.");

    public string? ActivityName => context.Activity.Name;

    public string? ActivityId => context.Activity.Id;

    public string? FromId => context.Activity.From?.Id;

    public string? FromName => context.Activity.From?.Name;

    public string? ReplyToId => context.Activity.ReplyToId;

    public string? TenantId
        => Values.TryGetValue("tenant.id", out var tenantId) ? tenantId : null;

    public IReadOnlyDictionary<string, string> Values
        => TeamsActivityValueReader.Read(context.Activity.Value);

    public IReadOnlyList<InputFile> InputFiles => [.. turnState?.Temp.InputFiles ?? []];

    public Task QueueInformativeUpdateAsync(string text, CancellationToken ct)
        => context.StreamingResponse.QueueInformativeUpdateAsync(text, ct);

    public void QueueTextChunk(string text)
        => context.StreamingResponse.QueueTextChunk(text);

    public Task SendTextAsync(string text, CancellationToken ct)
        => context.SendActivityAsync(MessageFactory.Text(text), ct);

    public Task SendCardAsync(TeamsAdaptiveCard card, CancellationToken ct)
        => context.SendActivityAsync(MessageFactory.Attachment(new Attachment
        {
            ContentType = ContentTypes.AdaptiveCard,
            Content = card,
        }), ct);

    public Task EndStreamAsync(CancellationToken ct)
        => context.StreamingResponse.EndStreamAsync(ct);

    public ITeamsConversationHandle Proactive(string appId)
        => new TeamsSdkConversationHandle(context.Adapter, context.Activity.GetConversationReference(), appId);
}
