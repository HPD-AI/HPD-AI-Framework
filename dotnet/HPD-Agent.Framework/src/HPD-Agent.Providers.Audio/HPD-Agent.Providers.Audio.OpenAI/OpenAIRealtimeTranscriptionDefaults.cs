#pragma warning disable MEAI001 // HPD-Agent intentionally wraps the experimental Microsoft.Extensions.AI realtime contracts.
#pragma warning disable OPENAI002
// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Sdk = OpenAI.Realtime;

namespace HPD.Agent.Providers.Audio.OpenAI;

/// <summary>
/// Gives a realtime session that asks for input transcription with no model
/// <see cref="OpenAIAudioProvider.DefaultRealtimeInputTranscriptionModel"/>: OpenAI names no default for it. Each session
/// it creates is an <see cref="OpenAIRealtimeSessionMessages"/>.
/// </summary>
/// <remarks>
/// The options' <see cref="TranscriptionOptions"/> is filled in place: the realtime executor builds a new one for each
/// session it opens.
/// </remarks>
internal sealed class OpenAIRealtimeTranscriptionDefaults(IRealtimeClient inner) : DelegatingRealtimeClient(inner)
{
    /// <summary>
    /// Microsoft.Extensions.AI.OpenAI 11.1.0 maps both <c>response.created</c> and <c>response.done</c> through
    /// <c>MapResponseCreatedOrDone</c>, copying <c>response.usage</c> when present. OpenAI fills it on
    /// <c>response.done</c> with whole-response totals, so a later value replaces an earlier one.
    /// </summary>
    internal static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
        ProviderClientFamily.Realtime,
        UsageUpdateSemantics.CumulativeSnapshot,
        "openai/realtime/Microsoft.Extensions.AI.OpenAI@11.1.0",
        "openai-realtime-response-done-usage");

    public override object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType == typeof(ProviderStreamingUsageSemanticsDeclaration)
            ? StreamingUsage
            : base.GetService(serviceType, serviceKey);

    public override async Task<IRealtimeClientSession> CreateSessionAsync(
        RealtimeSessionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (options?.TranscriptionOptions is { } transcription && string.IsNullOrWhiteSpace(transcription.ModelId))
            transcription.ModelId = OpenAIAudioProvider.DefaultRealtimeInputTranscriptionModel;
        var session = await base.CreateSessionAsync(options, cancellationToken).ConfigureAwait(false);
        return new OpenAIRealtimeSessionMessages(session);
    }
}

/// <summary>
/// An OpenAI realtime session with the messages Microsoft.Extensions.AI 11.1 does not map:
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="DeleteConversationItemRealtimeClientMessage"/> is sent as
/// <c>{"type":"conversation.item.delete","item_id":"..."}</c>: a raw <see cref="RealtimeClientMessage"/>, which the
/// Microsoft.Extensions.AI session sends as it is, with the message's ID as its <c>event_id</c>.</item>
/// <item>The provider's <c>conversation.item.deleted</c>, which Microsoft.Extensions.AI passes on as raw content only,
/// becomes a <see cref="ConversationItemDeletedRealtimeServerMessage"/>.</item>
/// <item>An <c>error</c> names the client event it is about (its <c>error.event_id</c>) as
/// <see cref="ErrorRealtimeServerMessage.OriginatingMessageId"/>, which Microsoft.Extensions.AI leaves empty: a call's
/// session tells a rejected commit or delete from a failed response by it.</item>
/// </list>
/// </remarks>
internal sealed class OpenAIRealtimeSessionMessages(IRealtimeClientSession inner) : IRealtimeClientSession
{
    /// <summary>The session this one wraps.</summary>
    public IRealtimeClientSession Inner { get; } = inner;

    public RealtimeSessionOptions? Options => Inner.Options;

    public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default) =>
        Inner.SendAsync(
            message switch
            {
                DeleteConversationItemRealtimeClientMessage delete => ToRawDelete(delete),
                CreateConversationItemRealtimeClientMessage { Item: { } item } create when IsAssistantText(item) =>
                    ToRawAssistantText(create, item),
                _ => message
            },
            cancellationToken);

    // An assistant message the session is given (the history of a continued call). MEAI sends every message's text as
    // input_text, which OpenAI takes only from user and system messages; an assistant's is output_text.
    private static bool IsAssistantText(RealtimeConversationItem item) =>
        item.Role == ChatRole.Assistant &&
        item.Contents.Count > 0 &&
        item.Contents.All(static content => content is TextContent);

    internal static RealtimeClientMessage ToRawAssistantText(
        CreateConversationItemRealtimeClientMessage create,
        RealtimeConversationItem item)
    {
        var content = new JsonArray();
        foreach (var text in item.Contents.OfType<TextContent>())
            content.Add(new JsonObject { ["type"] = "output_text", ["text"] = text.Text });
        var raw = new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = content };
        if (!string.IsNullOrEmpty(item.Id))
            raw["id"] = item.Id;
        return new RealtimeClientMessage
        {
            MessageId = create.MessageId,
            RawRepresentation = new JsonObject { ["type"] = "conversation.item.create", ["item"] = raw }.ToJsonString()
        };
    }

    public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var message in Inner.GetStreamingResponseAsync(cancellationToken).ConfigureAwait(false))
            yield return Map(message);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : Inner.GetService(serviceType, serviceKey);

    public ValueTask DisposeAsync() => Inner.DisposeAsync();

    internal static RealtimeClientMessage ToRawDelete(DeleteConversationItemRealtimeClientMessage delete) => new()
    {
        MessageId = delete.MessageId,
        RawRepresentation = new JsonObject
        {
            ["type"] = "conversation.item.delete",
            ["item_id"] = delete.ItemId
        }.ToJsonString()
    };

    internal static RealtimeServerMessage Map(RealtimeServerMessage message)
    {
        switch (message)
        {
            case { RawRepresentation: Sdk.RealtimeServerUpdateConversationItemDeleted deleted }
                when message.Type == RealtimeServerMessageType.RawContentOnly:
                return new ConversationItemDeletedRealtimeServerMessage(deleted.ItemId)
                {
                    MessageId = deleted.EventId,
                    RawRepresentation = deleted
                };
            case ErrorRealtimeServerMessage
            {
                OriginatingMessageId: null or "",
                RawRepresentation: Sdk.RealtimeServerUpdateError { Error.EventId: { Length: > 0 } origin }
            } error:
                error.OriginatingMessageId = origin;
                return error;
            default:
                return message;
        }
    }
}
