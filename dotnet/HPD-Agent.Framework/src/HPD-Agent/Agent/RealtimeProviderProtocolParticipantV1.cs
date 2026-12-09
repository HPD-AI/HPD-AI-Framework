#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 10.11 while adopting its experimental realtime and media contracts.
using System.Runtime.CompilerServices;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

internal enum RealtimeProviderProtocolPhaseV1 : ushort
{
    Created = 1,
    SessionOpen = 2,
    ResponsePending = 3,
    Disposed = 4,
}

internal sealed record RealtimeProviderProtocolSnapshotV1(
    ulong Revision,
    RealtimeProviderProtocolPhaseV1 Phase,
    int SubmittedUserMessageCount);

/// <summary>
/// Drives realtime provider sessions for the agent's realtime model turns and projects transport-neutral model updates.
/// </summary>
/// <remarks>
/// A turn of a live call runs on the call's <see cref="RealtimeCallSession"/> (<see cref="AgentModelTurnRequest.CallSession"/>),
/// which the call opens, streams audio into and closes, and reads its events from the call's queue: the call session is
/// the one reader of its provider session. Any other realtime turn runs on this executor's own session, opened on the
/// agent's first realtime turn and closed with the agent, and reads the provider session directly.
/// </remarks>
internal sealed class RealtimeProviderProtocolParticipantV1 : IAgentInteractiveModelTurnExecutor, IAsyncDisposable
{
    private static readonly TimeSpan InputTranscriptDrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AbandonedResponseDrainTimeout = TimeSpan.FromSeconds(5);

    // The session of realtime turns outside a call.
    private readonly RealtimeProviderSessionState _state = new();
    private ulong _revision;
    private RealtimeProviderProtocolPhaseV1 _phase = RealtimeProviderProtocolPhaseV1.Created;

    public AgentModelTransport Transport => AgentModelTransport.Realtime;

    internal RealtimeProviderProtocolSnapshotV1 Snapshot => new(_revision, _phase, _state.SubmittedUserMessageKeys.Count);

    public async IAsyncEnumerable<AgentModelUpdate> RunAsync(
        AgentModelTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (request.Transport is not AgentModelTransport.Realtime)
        {
            throw new InvalidOperationException(
                $"Realtime provider protocol participant cannot run '{request.Transport}' transport.");
        }

        if (request.RealtimeModel is null)
        {
            throw new InvalidOperationException(
                "No realtime model is configured for this agent run. Configure a realtime provider/model or pass a realtime client in AgentClientSet.");
        }

        var call = request.CallSession;
        var state = call?.State ?? _state;

        // Uploaded audio is converted (MP3 and WAV to PCM) before the session is set up and before anything is sent.
        var (newUserMessages, newUserMessageKeys) = CollectNewUserMessages(request, state);
        var realtimeAudioInputs = CollectRealtimeAudioInputs(newUserMessages);
        var responseItems = CollectNewUserMessageItems(newUserMessages);
        var callTurns = call is null ? 0 : newUserMessages.Count(message => call.IsCommittedTurn(message.MessageId));
        // A call's session always transcribes the caller (see CreateSessionOptions); any other only when configured.
        var pendingInputTranscripts = call is not null || request.RunConfig?.Clients.Realtime?.Transcription is not null
            ? realtimeAudioInputs.Count + callTurns
            : 0;

        if (state.Session is null)
        {
            var options = CreateSessionOptions(request, call, realtimeAudioInputs);
            if (call is not null)
            {
                await call.OpenAsync(request.RealtimeModel, options, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                state.Session = await request.RealtimeModel.CreateSessionAsync(options, cancellationToken)
                    .ConfigureAwait(false);
            }
            MoveTo(RealtimeProviderProtocolPhaseV1.SessionOpen);
        }

        var session = state.Session!;
        var outputMediaType = call?.MediaType ?? FormatMediaType(session.Options?.OutputAudioFormat);

        if (!state.ResponseRequested)
        {
            if (state.ResponseAbandoned)
            {
                // A cancelled turn left its response running, and a provider takes one response at a time.
                await foreach (var update in DrainAbandonedResponseAsync(state, call, session, cancellationToken)
                    .ConfigureAwait(false))
                {
                    if (update.Stage is AgentInputTranscriptStage.Final or AgentInputTranscriptStage.Failed &&
                        pendingInputTranscripts > 0)
                    {
                        pendingInputTranscripts--;
                    }
                    yield return update;
                }
            }

            await SendRealtimeAudioInputsAsync(
                    state,
                    call,
                    FindAudioMessageId(newUserMessages),
                    realtimeAudioInputs,
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (var item in responseItems)
            {
                if (!string.IsNullOrEmpty(item.Id))
                    state.MarkSubmittedItem(item.Id);
            }

            await state.SendAsync(
                    CreateResponseMessage(request, responseItems),
                    cancellationToken)
                .ConfigureAwait(false);

            state.ResponseRequested = true;
            MoveTo(RealtimeProviderProtocolPhaseV1.ResponsePending);
        }

        state.SubmittedUserMessageKeys.UnionWith(newUserMessageKeys);

        // The response is read to its end, tool calls included: a provider runs one response at a time, so the next
        // one (after tool results, or the next turn's) is asked for only once this one ended, and no event of this
        // response is left on the session for the next turn to read as its own.
        var terminalResponseSeen = false;
        try
        {
            using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var enumerator = ReadEvents(call, session, streamCancellation.Token)
                .GetAsyncEnumerator(streamCancellation.Token);

            while (true)
            {
                bool hasMessage;
                try
                {
                    hasMessage = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (
                    terminalResponseSeen &&
                    !cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }

                if (!hasMessage)
                {
                    yield break;
                }

                var message = enumerator.Current;
                var shouldReturnControl = false;
                foreach (var update in MapServerMessage(message, outputMediaType))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return update;

                    if (update is AgentInputTranscriptUpdate
                        {
                            Stage: AgentInputTranscriptStage.Final or AgentInputTranscriptStage.Failed
                        } &&
                        pendingInputTranscripts > 0)
                    {
                        pendingInputTranscripts--;
                    }

                    if (update is AgentResponseLifecycleUpdate
                        {
                            State: AgentModelResponseState.Completed or
                                AgentModelResponseState.Failed or
                                AgentModelResponseState.Cancelled
                        })
                    {
                        terminalResponseSeen = true;
                        if (pendingInputTranscripts > 0)
                        {
                            streamCancellation.CancelAfter(InputTranscriptDrainTimeout);
                        }
                        else
                        {
                            shouldReturnControl = true;
                        }
                    }
                }

                if (terminalResponseSeen && pendingInputTranscripts == 0)
                {
                    shouldReturnControl = true;
                }

                if (shouldReturnControl)
                {
                    state.ResponseRequested = false;
                    yield break;
                }
            }
        }
        finally
        {
            if (!terminalResponseSeen && cancellationToken.IsCancellationRequested)
            {
                state.ResponseAbandoned = true;
            }

            state.ResponseRequested = false;
            if (_phase != RealtimeProviderProtocolPhaseV1.Disposed)
            {
                MoveTo(RealtimeProviderProtocolPhaseV1.SessionOpen);
            }
        }
    }

    public ValueTask SubmitToolResultsAsync(
        IReadOnlyList<FunctionResultContent> results,
        AgentModelTurnRequest request,
        CancellationToken cancellationToken = default)
        => SubmitToolResultsAsync(results, request, requestResponse: true, cancellationToken);

    public async ValueTask SubmitToolResultsAsync(
        IReadOnlyList<FunctionResultContent> results,
        AgentModelTurnRequest request,
        bool requestResponse,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var state = request.CallSession?.State ?? _state;
        if (state.Session is null)
        {
            throw new InvalidOperationException(
                "Cannot submit realtime tool results before the realtime session has been opened by RunAsync.");
        }

        foreach (var result in results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await state.SendAsync(
                    new CreateConversationItemRealtimeClientMessage(
                        new RealtimeConversationItem([result])),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (!requestResponse)
            return;
        await state.SendAsync(
                CreateResponseMessage(request),
                cancellationToken)
            .ConfigureAwait(false);
        state.ResponseRequested = true;
        MoveTo(RealtimeProviderProtocolPhaseV1.ResponsePending);
    }

    public async ValueTask DisposeAsync()
    {
        // A call's session belongs to the call, which closes it; only this executor's own session is closed here.
        if (_state.Session is { } session)
        {
            _state.Reset();
            await session.DisposeAsync().ConfigureAwait(false);
        }
        MoveTo(RealtimeProviderProtocolPhaseV1.Disposed);
    }

    private void ThrowIfDisposed()
    {
        if (_phase == RealtimeProviderProtocolPhaseV1.Disposed)
            throw new ObjectDisposedException(nameof(RealtimeProviderProtocolParticipantV1));
    }

    private void MoveTo(RealtimeProviderProtocolPhaseV1 phase)
    {
        if (_phase == phase) return;
        _phase = phase;
        _revision++;
    }

    // Reads the abandoned response to its end, keeping only the caller's transcripts. A response that does not end
    // within a few seconds fails the turn and stays abandoned, so the next turn waits for it again: asking for another
    // response while it runs would collide with it.
    private static async IAsyncEnumerable<AgentInputTranscriptUpdate> DrainAbandonedResponseAsync(
        RealtimeProviderSessionState state,
        RealtimeCallSession? call,
        IRealtimeClientSession session,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drain.CancelAfter(AbandonedResponseDrainTimeout);
        await using var enumerator = ReadEvents(call, session, drain.Token).GetAsyncEnumerator(drain.Token);
        while (true)
        {
            bool hasMessage;
            try
            {
                hasMessage = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RealtimeResponseStillRunningException(AbandonedResponseDrainTimeout, exception);
            }

            if (!hasMessage)
                break;

            var message = enumerator.Current;
            if (message is InputAudioTranscriptionRealtimeServerMessage transcription)
            {
                yield return MapInputTranscription(transcription);
                continue;
            }

            if (message is ErrorRealtimeServerMessage ||
                message is ResponseCreatedRealtimeServerMessage { Type: var type } &&
                type == RealtimeServerMessageType.ResponseDone)
            {
                break;
            }
        }

        state.ResponseAbandoned = false;
    }

    private static (IReadOnlyList<ChatMessage> Messages, IReadOnlyList<string> Keys) CollectNewUserMessages(
        AgentModelTurnRequest request,
        RealtimeProviderSessionState state)
    {
        var messages = new List<ChatMessage>();
        var keys = new List<string>();
        foreach (var message in request.Messages)
        {
            if (!string.Equals(message.Role.Value, ChatRole.User.Value, StringComparison.Ordinal))
            {
                continue;
            }

            var key = CreateUserMessageKey(message);
            if (state.SubmittedUserMessageKeys.Contains(key) || keys.Contains(key, StringComparer.Ordinal))
            {
                continue;
            }

            keys.Add(key);
            messages.Add(message);
        }

        return (messages, keys);
    }

    private static IReadOnlyList<RealtimeConversationItem> CollectNewUserMessageItems(
        IReadOnlyList<ChatMessage> messages)
    {
        var items = new List<RealtimeConversationItem>();
        foreach (var message in messages)
        {
            var item = ToConversationItem(message);
            if (item.Contents.Count > 0)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private static IReadOnlyList<AudioContent> CollectRealtimeAudioInputs(
        IReadOnlyList<ChatMessage> messages)
    {
        var inputs = new List<AudioContent>();
        foreach (var content in messages.SelectMany(message => message.Contents))
        {
            if (content is not DataContent data || !AudioContent.IsAudioMediaType(data.MediaType))
            {
                continue;
            }

            inputs.Add(PrepareRealtimeAudioInput(data));
        }

        return inputs;
    }

    // A call's turn reads the call's queue (its session reads the provider and routes each event); any other turn reads
    // the provider session itself.
    private static IAsyncEnumerable<RealtimeServerMessage> ReadEvents(
        RealtimeCallSession? call,
        IRealtimeClientSession session,
        CancellationToken cancellationToken)
        => call is not null
            ? call.ReadTurnEventsAsync(cancellationToken)
            : session.GetStreamingResponseAsync(cancellationToken);

    private static string? FindAudioMessageId(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Contents.Any(content =>
                    content is DataContent data && AudioContent.IsAudioMediaType(data.MediaType)))
                return message.MessageId;
        }
        return null;
    }

    private static async Task SendRealtimeAudioInputsAsync(
        RealtimeProviderSessionState state,
        RealtimeCallSession? call,
        string? audioMessageId,
        IReadOnlyList<AudioContent> audioInputs,
        CancellationToken cancellationToken)
    {
        if (audioInputs.Count == 0)
        {
            return;
        }

        foreach (var audioInput in audioInputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await state.SendAsync(
                    new InputAudioBufferAppendRealtimeClientMessage(
                        new DataContent(
                            audioInput.Data,
                            AudioContent.GetRealtimeInputAudioFormatMediaType(audioInput.MediaType)!)
                        {
                            Name = audioInput.Name
                        }),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var commit = new InputAudioBufferCommitRealtimeClientMessage
        {
            MessageId = RealtimeCallSession.CreateCommitEventId()
        };
        // Recorded even without a message ID, so the item it creates does not answer one of the call's commits.
        call?.RecordCommit(commit.MessageId!, audioMessageId ?? string.Empty);
        await state.SendAsync(commit, cancellationToken).ConfigureAwait(false);
    }

    private static RealtimeSessionOptions CreateSessionOptions(
        AgentModelTurnRequest request,
        RealtimeCallSession? call,
        IReadOnlyList<AudioContent> audioInputs)
    {
        if (call is not null)
        {
            // A call streams PCM both ways, and the call decides when the caller's turn ended: the provider's turn
            // detection is off, so the model answers only the responses the call's turns ask for. The caller's audio is
            // always transcribed: the committed audio is the user message, and its transcript is the message's text.
            // With no transcription configured the provider picks the model (an empty ModelId).
            var callFormat = new RealtimeAudioFormat(AudioContent.PcmMediaType, call.SampleRate);
            return new RealtimeSessionOptions
            {
                SessionKind = RealtimeSessionKind.Conversation,
                Instructions = request.Options.Instructions,
                InputAudioFormat = callFormat,
                OutputAudioFormat = callFormat,
                VoiceActivityDetection = new VoiceActivityDetectionOptions { Enabled = false },
                TranscriptionOptions = CreateTranscriptionOptions(request.RunConfig?.Clients.Realtime?.Transcription)
                    ?? new TranscriptionOptions(),
                ToolMode = request.Options.ToolMode,
                Tools = request.Options.Tools?.ToArray()
            };
        }

        var firstAudio = audioInputs.Count > 0 ? audioInputs[0] : null;
        return new RealtimeSessionOptions
        {
            SessionKind = RealtimeSessionKind.Conversation,
            Instructions = request.Options.Instructions,
            InputAudioFormat = firstAudio is null
                ? null
                : new RealtimeAudioFormat(
                    AudioContent.GetRealtimeInputAudioFormatMediaType(firstAudio.MediaType)!,
                    AudioContent.GetSampleRate(firstAudio.MediaType) ?? AudioContent.DefaultRealtimeInputSampleRate),
            TranscriptionOptions = CreateTranscriptionOptions(request.RunConfig?.Clients.Realtime?.Transcription),
            ToolMode = request.Options.ToolMode,
            Tools = request.Options.Tools?.ToArray()
        };
    }

    private static string? FormatMediaType(RealtimeAudioFormat? format)
        => format is null
            ? null
            : format.SampleRate > 0
                ? $"{format.MediaType};rate={format.SampleRate}"
                : format.MediaType;

    private static TranscriptionOptions? CreateTranscriptionOptions(RealtimeTranscriptionRunConfig? config)
        => config is null
            ? null
            : new TranscriptionOptions
            {
                ModelId = config.ModelName,
                SpeechLanguage = config.SpeechLanguage,
                Prompt = config.Prompt
            };

    private static CreateResponseRealtimeClientMessage CreateResponseMessage(
        AgentModelTurnRequest request,
        IReadOnlyList<RealtimeConversationItem>? items = null)
        => new()
        {
            Items = items is { Count: > 0 } ? items.ToList() : null,
            Instructions = request.Options.Instructions,
            ToolMode = request.Options.ToolMode,
            Tools = request.Options.Tools
        };

    // The message's content for the provider: no audio (it goes through the input buffer) and no empty text, such as
    // the empty text of a call turn whose content is the committed audio.
    private static RealtimeConversationItem ToConversationItem(ChatMessage message)
    {
        var contents = message.Contents.Count > 0
            ? message.Contents
                .Where(content => !AudioContent.IsAudioMediaType((content as DataContent)?.MediaType))
                .Where(content => content is not TextContent text || !string.IsNullOrWhiteSpace(text.Text))
                .ToList()
            : [];

        return new RealtimeConversationItem(
            contents,
            id: ToProviderItemId(message.MessageId),
            role: message.Role);
    }

    /// <summary>The longest item ID a provider takes: OpenAI refuses longer ones (<c>string_above_max_length</c>).</summary>
    internal const int MaxProviderItemIdLength = 32;

    /// <summary>
    /// The provider's ID for the item of the message <paramref name="messageId"/>: the message ID itself when it is at
    /// most <see cref="MaxProviderItemIdLength"/> letters, digits, <c>_</c> and <c>-</c>; otherwise <c>item_</c> and the
    /// first 27 hex digits of its SHA-256. The same message always gets the same ID. Null gets null: the provider names
    /// the item.
    /// </summary>
    /// <remarks>
    /// The framework's message IDs are 36 characters (a GUID with dashes, or <c>msg-</c> and 32 hex digits), so a
    /// continued call's text history, sent as items, needs the short form.
    /// </remarks>
    internal static string? ToProviderItemId(string? messageId)
    {
        if (string.IsNullOrEmpty(messageId))
            return null;
        if (messageId.Length <= MaxProviderItemIdLength &&
            messageId.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            return messageId;
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(messageId));
        return "item_" + Convert.ToHexStringLower(hash)[..(MaxProviderItemIdLength - 5)];
    }

    // Uploaded audio as realtime input: PCM, PCMU and PCMA as they are, MP3 and WAV decoded to 24 kHz PCM.
    private static AudioContent PrepareRealtimeAudioInput(DataContent content)
    {
        var audio = content as AudioContent ?? AudioContent.FromDataContent(content);
        return audio.ToRealtimeInputAudio();
    }

    private static string CreateUserMessageKey(ChatMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.MessageId))
        {
            return $"id:{message.MessageId}";
        }

        var builder = new System.Text.StringBuilder(message.Role.Value);
        foreach (var content in message.Contents)
        {
            builder.Append('|').Append(content.GetType().FullName);
            switch (content)
            {
                case TextContent text:
                    builder.Append(':').Append(text.Text);
                    break;
                case DataContent data:
                    builder.Append(':')
                        .Append(data.MediaType)
                        .Append(':')
                        .Append(data.Name)
                        .Append(':')
                        .Append(data.Data.Length);
                    break;
            }
        }

        return builder.ToString();
    }

    private static IEnumerable<AgentModelUpdate> MapServerMessage(RealtimeServerMessage message, string? outputMediaType)
    {
        if (message is InputAudioTranscriptionRealtimeServerMessage transcription)
        {
            yield return MapInputTranscription(transcription);
            yield break;
        }

        if (message is OutputTextAudioRealtimeServerMessage output)
        {
            foreach (var update in MapOutput(output, outputMediaType))
            {
                yield return update;
            }

            yield break;
        }

        if (message is ResponseOutputItemRealtimeServerMessage itemMessage)
        {
            var yieldedFinalToolCall = false;
            foreach (var content in itemMessage.Item?.Contents ?? [])
            {
                if (content is FunctionCallContent functionCall)
                {
                    var isFinal = itemMessage.Type == RealtimeServerMessageType.ResponseOutputItemDone;
                    yield return new AgentToolCallUpdate(
                        functionCall,
                        IsFinal: isFinal,
                        ResponseId: itemMessage.ResponseId);
                    yieldedFinalToolCall |= isFinal;
                }
            }

            if (yieldedFinalToolCall)
            {
                yield break;
            }

            yield break;
        }

        if (message is ResponseCreatedRealtimeServerMessage response)
        {
            yield return new AgentResponseLifecycleUpdate(
                MapResponseState(response),
                response.ResponseId,
                ToException(response.Error));

            if (response.Usage is not null)
            {
                yield return new AgentUsageUpdate(response.Usage);
            }

            yield break;
        }

        if (message is ErrorRealtimeServerMessage error)
        {
            yield return new AgentResponseLifecycleUpdate(
                AgentModelResponseState.Failed,
                error.OriginatingMessageId,
                ToException(error.Error) ?? new InvalidOperationException("Realtime provider error."));
        }
    }

    private static AgentInputTranscriptUpdate MapInputTranscription(
        InputAudioTranscriptionRealtimeServerMessage message)
        => new(
            message.Transcription ?? string.Empty,
            message.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted
                ? AgentInputTranscriptStage.Final
                : message.Type == RealtimeServerMessageType.InputAudioTranscriptionFailed
                    ? AgentInputTranscriptStage.Failed
                    : AgentInputTranscriptStage.Partial,
            message.ItemId,
            message.ContentIndex,
            ToException(message.Error),
            message.Usage)
        {
            ErrorDetails = ToErrorDetails(message.Error)
        };

    private static IEnumerable<AgentModelUpdate> MapOutput(
        OutputTextAudioRealtimeServerMessage message,
        string? outputMediaType)
    {
        if (message.Type == RealtimeServerMessageType.OutputTextDelta ||
            message.Type == RealtimeServerMessageType.OutputAudioTranscriptionDelta)
        {
            yield return new AgentTextDeltaUpdate(
                message.Text ?? string.Empty,
                message.ResponseId);
            yield break;
        }

        if (message.Type == RealtimeServerMessageType.OutputTextDone ||
            message.Type == RealtimeServerMessageType.OutputAudioTranscriptionDone)
        {
            yield return new AgentTextDeltaUpdate(
                string.Empty,
                message.ResponseId,
                IsFinal: true);
            yield break;
        }

        if (message.Type == RealtimeServerMessageType.OutputAudioDelta ||
            message.Type == RealtimeServerMessageType.OutputAudioDone)
        {
            var bytes = string.IsNullOrWhiteSpace(message.Audio)
                ? ReadOnlyMemory<byte>.Empty
                : Convert.FromBase64String(message.Audio);

            yield return new AgentAudioDeltaUpdate(
                bytes,
                outputMediaType,
                message.ResponseId,
                IsFinal: message.Type == RealtimeServerMessageType.OutputAudioDone);
        }
    }

    private static AgentModelResponseState MapResponseState(ResponseCreatedRealtimeServerMessage response)
    {
        if (response.Type == RealtimeServerMessageType.ResponseCreated)
        {
            return AgentModelResponseState.Created;
        }

        if (response.Type != RealtimeServerMessageType.ResponseDone)
        {
            return AgentModelResponseState.InProgress;
        }

        return response.Status switch
        {
            null or "" => AgentModelResponseState.Completed,
            var status when string.Equals(status, RealtimeResponseStatus.Completed, StringComparison.OrdinalIgnoreCase)
                => AgentModelResponseState.Completed,
            var status when string.Equals(status, RealtimeResponseStatus.Cancelled, StringComparison.OrdinalIgnoreCase)
                => AgentModelResponseState.Cancelled,
            var status when string.Equals(status, RealtimeResponseStatus.Failed, StringComparison.OrdinalIgnoreCase)
                => AgentModelResponseState.Failed,
            var status when string.Equals(status, RealtimeResponseStatus.Incomplete, StringComparison.OrdinalIgnoreCase)
                => AgentModelResponseState.Incomplete,
            _ => AgentModelResponseState.Completed
        };
    }

    private static Exception? ToException(ErrorContent? error)
    {
        if (error is null)
        {
            return null;
        }

        var message = string.IsNullOrWhiteSpace(error.ErrorCode)
            ? error.Message
            : $"{error.ErrorCode}: {error.Message}";

        if (!string.IsNullOrWhiteSpace(error.Details))
        {
            message = $"{message} {error.Details}";
        }

        return new InvalidOperationException(message);
    }

    private static ErrorHandling.ProviderErrorDetails? ToErrorDetails(ErrorContent? error)
    {
        if (error is null)
            return null;

        var details = new ErrorHandling.GenericErrorHandler().ParseError(ToException(error)!);
        details ??= new ErrorHandling.ProviderErrorDetails { Message = error.Message };
        details.Message = error.Message;
        if (!string.IsNullOrWhiteSpace(error.ErrorCode))
        {
            details.ErrorCode = error.ErrorCode;
            details.Category = ClassifyTranscriptError(error.ErrorCode);
        }
        if (!string.IsNullOrWhiteSpace(error.Details))
        {
            details.RawDetails ??= new Dictionary<string, object>();
            details.RawDetails["details"] = error.Details;
        }
        return details;
    }

    private static ErrorHandling.ErrorCategory ClassifyTranscriptError(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return ErrorHandling.ErrorCategory.Unknown;

        var normalized = code.Trim().ToLowerInvariant();
        if (normalized.Contains("invalid_api_key", StringComparison.Ordinal) ||
            normalized.Contains("authentication", StringComparison.Ordinal) ||
            normalized.Contains("unauthorized", StringComparison.Ordinal))
            return ErrorHandling.ErrorCategory.AuthError;
        if (normalized.Contains("insufficient_quota", StringComparison.Ordinal) ||
            normalized.Contains("billing", StringComparison.Ordinal))
            return ErrorHandling.ErrorCategory.RateLimitTerminal;
        if (normalized.Contains("rate_limit", StringComparison.Ordinal) ||
            normalized.Contains("too_many", StringComparison.Ordinal))
            return ErrorHandling.ErrorCategory.RateLimitRetryable;
        if (normalized.Contains("model_not_found", StringComparison.Ordinal) ||
            normalized.Contains("unsupported_model", StringComparison.Ordinal))
            return ErrorHandling.ErrorCategory.ModelNotFound;
        if (normalized.Contains("invalid", StringComparison.Ordinal) ||
            normalized.Contains("bad_request", StringComparison.Ordinal))
            return ErrorHandling.ErrorCategory.ClientError;
        if (normalized.Contains("timeout", StringComparison.Ordinal) ||
            normalized.Contains("unavailable", StringComparison.Ordinal))
            return ErrorHandling.ErrorCategory.Transient;
        return ErrorHandling.ErrorCategory.Unknown;
    }
}

/// <summary>
/// A realtime turn was cancelled while its response was running, and that response did not end within the time the
/// next turn waited for it. No new response was requested, because a provider runs one response at a time; the next
/// turn waits for it again.
/// </summary>
internal sealed class RealtimeResponseStillRunningException(TimeSpan waited, Exception? inner = null)
    : InvalidOperationException(
        $"The realtime response of a cancelled turn did not end within {waited.TotalSeconds:0.#} s; " +
        "no new response was requested.",
        inner);
