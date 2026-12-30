using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Detects and handles Personally Identifiable Information (PII) in messages.
/// Applies configurable strategies (block, redact, mask, hash) per PII type.
/// </summary>
/// <remarks>
/// This middleware uses BeforeMessageTurnAsync to scan incoming messages and
/// AfterMessageTurnAsync to optionally scan responses. It provides:
/// <list type="bullet">
/// <item>Per-type configurable strategies</item>
/// <item>Luhn validation for credit cards</item>
/// <item>Custom detector support for domain-specific PII</item>
/// <item>Event emission for audit trails</item>
/// </list>
/// </remarks>
public class PIIMiddleware : IAgentMiddleware
{
    //     
    // CONFIGURATION - Per-PII-Type Strategies
    //     

    /// <summary>Strategy for handling email addresses. Default: Redact.</summary>
    public PIIStrategy EmailStrategy { get; set; } = PIIStrategy.Redact;

    /// <summary>Strategy for handling credit card numbers. Default: Block (high risk).</summary>
    public PIIStrategy CreditCardStrategy { get; set; } = PIIStrategy.Block;

    /// <summary>Strategy for handling Social Security Numbers. Default: Block (high risk).</summary>
    public PIIStrategy SSNStrategy { get; set; } = PIIStrategy.Block;

    /// <summary>Strategy for handling phone numbers. Default: Mask.</summary>
    public PIIStrategy PhoneStrategy { get; set; } = PIIStrategy.Mask;

    /// <summary>Strategy for handling IP addresses. Default: Hash.</summary>
    public PIIStrategy IPAddressStrategy { get; set; } = PIIStrategy.Hash;

    //     
    // CONFIGURATION - Application Collapse
    //     

    /// <summary>Apply PII detection to user input messages. Default: true.</summary>
    public bool ApplyToInput { get; set; } = true;

    /// <summary>Apply PII detection to LLM output messages. Default: false.</summary>
    public bool ApplyToOutput { get; set; } = false;

    /// <summary>Apply PII detection to tool results. Default: false.</summary>
    public bool ApplyToToolResults { get; set; } = false;

    //     
    // CONFIGURATION - Custom Detectors
    //     

    /// <summary>Custom PII detectors for domain-specific patterns.</summary>
    public List<CustomPIIDetector> CustomDetectors { get; } = new();

    /// <summary>Optional async detector for external PII detection services.</summary>
    public Func<string, CancellationToken, Task<IEnumerable<PIIMatch>>>? ExternalDetector { get; set; }

    //     
    // BUILT-IN DETECTORS
    //     

    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9.-]{1,253}\.[A-Za-z]{2,63}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CreditCardRegex = new(
        @"\b(?:\d[ -]?){12,18}\d\b",
        RegexOptions.Compiled);

    private static readonly Regex SSNRegex = new(
        @"\b\d{3}-\d{2}-\d{4}\b",
        RegexOptions.Compiled);

    private static readonly Regex PhoneRegex = new(
        @"\b(?:\+?1[-.\s]?)?(?:\(?\d{3}\)?[-.\s]?)?\d{3}[-.\s]?\d{4}\b",
        RegexOptions.Compiled);

    private static readonly Regex IPAddressRegex = new(
        @"\b(?:(?:25[0-5]|2[0-4][0-9]|[01]?[0-9][0-9]?)\.){3}(?:25[0-5]|2[0-4][0-9]|[01]?[0-9][0-9]?)\b",
        RegexOptions.Compiled);

    //     
    // HOOKS
    //     

    /// <summary>
    /// Scans incoming messages for PII before the agent processes them.
    /// </summary>
    public async Task BeforeMessageTurnAsync(
        BeforeMessageTurnContext context,
        CancellationToken cancellationToken)
    {
        if (!ApplyToInput)
            return;

        await ProcessMessagesAsync(
            context.ThreadHistory,
            ChatRole.User,
            context,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Scans a user message that is written without a turn (<see cref="AppendUserMessageInputEvent"/>), with the same
    /// strategies: <see cref="PIIStrategy.Block"/> drops it, because a stored message would block every later turn too.
    /// </summary>
    public async Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken)
    {
        if (!ApplyToInput || context.Cancelled || context.Input is not AppendUserMessageInputEvent append)
            return;

        // The caller keeps its own message, which this must not change.
        var message = append.Message.Clone();
        // Neighbouring texts are joined, as the thread stores them.
        message.Contents = ThreadMessageEventConverter.CoalesceTextContents([.. message.Contents]);
        var changed = false;
        try
        {
            for (var index = 0; index < message.Contents.Count; index++)
            {
                if (message.Contents[index] is not TextContent)
                    continue;
                var texts = TextsFrom(message.Contents, index);
                // Each alone: joined, the next text can hide the end of an address.
                var alone = new List<List<PIIMatch>>(texts.Count);
                foreach (var text in texts)
                    alone.Add(await DetectPIIAsync(TextAt(text), cancellationToken).ConfigureAwait(false));
                // The model may read them without the reasoning between them, as one: private data split over them is found
                // in the texts as they came. Replaced one by one first, a part of a card number can pass for a phone number.
                if (texts.Count > 1)
                {
                    var joined = string.Concat(texts.Select(TextAt));
                    var starts = new List<int>(texts.Count);
                    foreach (var text in texts)
                        starts.Add(starts.Count == 0 ? 0 : starts[^1] + TextAt(texts[starts.Count - 1]).Length);
                    var found = alone.SelectMany((matches, text) =>
                        matches.Select(match => match with { StartIndex = match.StartIndex + starts[text] })).ToList();
                    // Also what lies in one text, if only the texts beside it show that it is private.
                    var split = (await DetectPIIAsync(joined, cancellationToken).ConfigureAwait(false)).Except(found).ToList();
                    if (split.Count > 0)
                    {
                        split.AddRange(found);
                        // What is left of them is one text in the place of the first.
                        message.Contents[index] = new TextContent(
                            await ReplaceAsync(joined, split).ConfigureAwait(false));
                        foreach (var text in texts.Skip(1).Reverse())
                            message.Contents.RemoveAt(text);
                        continue;
                    }
                }
                for (var i = 0; i < texts.Count; i++)
                {
                    if (alone[i].Count > 0)
                    {
                        message.Contents[texts[i]] = new TextContent(await ReplaceAsync(TextAt(texts[i]), alone[i]).ConfigureAwait(false))
                        {
                            AdditionalProperties = message.Contents[texts[i]].AdditionalProperties
                        };
                    }
                }
                index = texts[^1];
            }
        }
        catch (PIIBlockedException blocked)
        {
            context.CancelInput(blocked.Message);
            return;
        }

        if (changed)
            context.ReplaceInput(append with { Message = message });

        string TextAt(int index) => ((TextContent)message.Contents[index]).Text;

        async Task<string> ReplaceAsync(string text, List<PIIMatch> matches)
        {
            changed = true;
            return await ReplaceMatchesAsync(
                text,
                matches,
                (piiType, strategy, count) => PublishDetectedAsync(context, append, piiType, strategy, count)).ConfigureAwait(false);
        }
    }

    // Matches that share characters as one, of the kind of the longest: replaced one after another, a part could be left.
    // One that blocks stays the kind of what it shares characters with. Redacted where they differ: a masked address still
    // shows its domain, and with it a card number found there.
    private static List<PIIMatch> WithoutOverlaps(string text, List<PIIMatch> matches)
    {
        var separate = new List<PIIMatch>(matches.Count);
        var longest = 0;
        foreach (var match in matches.OrderBy(static match => match.StartIndex))
        {
            if (separate.Count == 0 || match.StartIndex >= separate[^1].StartIndex + separate[^1].Length)
            {
                separate.Add(match);
                longest = match.Length;
                continue;
            }
            var before = separate[^1];
            var blocks = match.Strategy == PIIStrategy.Block;
            var kind = blocks != (before.Strategy == PIIStrategy.Block) ? (blocks ? match : before) : match.Length > longest ? match : before;
            var length = Math.Max(before.StartIndex + before.Length, match.StartIndex + match.Length) - before.StartIndex;
            longest = Math.Max(longest, match.Length);
            var sameKind = match.Strategy == before.Strategy &&
                (match.Strategy == PIIStrategy.Allow ||
                 length == Math.Max(before.Length, match.Length) &&
                 (match.PIIType == before.PIIType || match.Strategy != PIIStrategy.Mask || kind.PIIType != "Email"));
            separate[^1] = kind with
            {
                StartIndex = before.StartIndex,
                Length = length,
                Value = text.Substring(before.StartIndex, length),
                Strategy = sameKind || kind.Strategy == PIIStrategy.Block ? kind.Strategy : PIIStrategy.Redact
            };
        }
        return separate;
    }

    // The texts from the one at start on that have nothing but reasoning between them.
    private static List<int> TextsFrom(IList<AIContent> contents, int start)
    {
        var texts = new List<int>();
        for (var index = start; index < contents.Count && contents[index] is TextContent or TextReasoningContent; index++)
        {
            if (contents[index] is TextContent)
                texts.Add(index);
        }
        return texts;
    }

    private static async Task PublishDetectedAsync(
        BeforeInputContext context,
        AppendUserMessageInputEvent input,
        string piiType,
        PIIStrategy strategy,
        int count)
    {
        if (context.SessionStore is not { } store || input.SessionId is not { } sessionId || input.ThreadId is not { } threadId)
            return;
        await new AgentEventPublisher(store, context.Handling.EventCoordinator).PublishAsync(
            new ThreadKey(sessionId, threadId),
            new PIIDetectedEvent(context.AgentName, piiType, strategy, count)
            {
                SessionId = sessionId,
                ThreadId = threadId,
                ThreadExecutionId = input.ThreadExecutionId
            }).ConfigureAwait(false);
    }

    public IAsyncEnumerable<AgentModelUpdate>? WrapModelTurnStreamingAsync(
        AgentModelTurnRequest request,
        Func<AgentModelTurnRequest, IAsyncEnumerable<AgentModelUpdate>> next,
        CancellationToken cancellationToken)
        => ApplyToOutput ? RedactModelOutputAsync(request, next, cancellationToken) : null;

    private async IAsyncEnumerable<AgentModelUpdate> RedactModelOutputAsync(
        AgentModelTurnRequest request,
        Func<AgentModelTurnRequest, IAsyncEnumerable<AgentModelUpdate>> next,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The built-in expressions are deliberately bounded. Custom regular expressions and
        // external detectors have no enforceable maximum match length, so they fail closed by
        // retaining the complete response until the provider marks it final.
        const int maximumBuiltInMatchCharacters = 384;
        var requiresCompleteResponse = CustomDetectors.Count > 0 || ExternalDetector is not null;
        var pending = string.Empty;
        async Task<string> RedactAsync(string text)
            => await ProcessTextCoreAsync(
                text,
                cancellationToken,
                async (piiType, strategy, count) =>
                {
                    if (request.EventPublisher is not null)
                        await request.EventPublisher(new PIIDetectedEvent(
                            request.State.AgentName,
                            piiType,
                            strategy,
                            count), cancellationToken).ConfigureAwait(false);
                }).ConfigureAwait(false);

        await foreach (var update in next(request).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            var chunk = update switch
            {
                AgentTextDeltaUpdate text => text.Text,
                AgentChatModelUpdate chat => string.Concat(chat.Update.Contents.OfType<TextContent>().Select(content => content.Text)),
                _ => string.Empty
            };
            pending += chunk;
            var isFinal = update is AgentTextDeltaUpdate { IsFinal: true } ||
                          update is AgentChatModelUpdate { Update.FinishReason: not null };
            if (chunk.Length == 0 && !isFinal)
            {
                yield return update;
                continue;
            }

            var flushLength = isFinal
                ? pending.Length
                : requiresCompleteResponse ? 0 : FindSafeStreamingFlushLength(pending, maximumBuiltInMatchCharacters);
            if (flushLength == 0)
            {
                yield return ReplaceModelUpdateText(update, string.Empty);
                continue;
            }

            var safePrefix = pending[..flushLength];
            pending = pending[flushLength..];
            var redacted = await RedactAsync(safePrefix).ConfigureAwait(false);
            yield return ReplaceModelUpdateText(update, redacted);
        }

        if (pending.Length > 0)
        {
            var redacted = await RedactAsync(pending).ConfigureAwait(false);
            yield return new AgentTextDeltaUpdate(redacted, IsFinal: true);
        }
    }

    private static int FindSafeStreamingFlushLength(string pending, int maximumPendingCharacters)
        => Math.Max(0, pending.Length - maximumPendingCharacters);

    private static AgentModelUpdate ReplaceModelUpdateText(AgentModelUpdate update, string text)
    {
        if (update is AgentTextDeltaUpdate normalized)
            return normalized with { Text = text };
        if (update is AgentChatModelUpdate chat)
        {
            var textContents = chat.Update.Contents.OfType<TextContent>().ToList();
            if (textContents.Count == 0)
                chat.Update.Contents.Add(new TextContent(text));
            else
            {
                textContents[0].Text = text;
                foreach (var content in textContents.Skip(1)) content.Text = string.Empty;
            }
        }
        return update;
    }

    /// <summary>
    /// Optionally rewrites the durable assistant-history snapshot after the response.
    /// The already-published final response is inspect-only at this boundary.
    /// </summary>
    public async Task AfterMessageTurnAsync(
        AfterMessageTurnContext context,
        CancellationToken cancellationToken)
    {
        if (!ApplyToOutput)
            return;

        await ProcessMessagesAsync(
            context.TurnHistory,
            ChatRole.Assistant,
            context,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Optionally scans tool results for PII after iteration.
    /// </summary>
    public async Task AfterIterationAsync(
        AfterIterationContext context,
        CancellationToken cancellationToken)
    {
        if (!ApplyToToolResults || context.ToolResults.Count == 0)
            return;

        foreach (var result in context.ToolResults)
        {
            var resultText = result.Result?.ToString();
            if (string.IsNullOrEmpty(resultText))
                continue;

            result.Result = await ProcessTextAsync(resultText, context, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    //     
    // PROCESSING LOGIC
    //     

    private async Task ProcessMessagesAsync(
        IEnumerable<ChatMessage> messages,
        ChatRole targetRole,
        HookContext context,
        CancellationToken cancellationToken)
    {
        foreach (var message in messages)
        {
            // A notification has the user role, but it is not input.
            if (message.Role == targetRole && message.GetSource() != AgentMessageSource.BackgroundNotification)
                await ProcessMessageAsync(message, context, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ProcessMessageAsync(
        ChatMessage message,
        HookContext context,
        CancellationToken cancellationToken)
    {
        foreach (var content in message.Contents)
        {
            if (content is not TextContent textContent || string.IsNullOrEmpty(textContent.Text))
                continue;

            textContent.Text = await ProcessTextAsync(textContent.Text, context, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<string> ProcessTextAsync(
        string text,
        HookContext context,
        CancellationToken cancellationToken)
    {
        return await ProcessTextCoreAsync(
            text,
            cancellationToken,
            (piiType, strategy, count) => EmitPIIDetectedEventAsync(context, piiType, strategy, count)).ConfigureAwait(false);
    }

    private async Task<string> ProcessTextCoreAsync(
        string text,
        CancellationToken cancellationToken,
        Func<string, PIIStrategy, int, Task> emitAsync)
    {
        var allMatches = await DetectPIIAsync(text, cancellationToken).ConfigureAwait(false);
        return allMatches.Count == 0 ? text : await ReplaceMatchesAsync(text, allMatches, emitAsync).ConfigureAwait(false);
    }

    // The text with each match replaced as its strategy says; throws PIIBlockedException when one blocks.
    private async Task<string> ReplaceMatchesAsync(
        string text,
        List<PIIMatch> allMatches,
        Func<string, PIIStrategy, int, Task> emitAsync)
    {
        // Check for any Block strategies first
        var blockedMatch = allMatches.FirstOrDefault(m => m.Strategy == PIIStrategy.Block);
        if (blockedMatch != null)
        {
            await emitAsync(blockedMatch.PIIType, PIIStrategy.Block, 1).ConfigureAwait(false);
            throw new PIIBlockedException(
                $"PII of type '{blockedMatch.PIIType}' detected. Message blocked for security.",
                blockedMatch.PIIType);
        }

        // Sort matches by position (descending) to replace from end to start
        var sortedMatches = WithoutOverlaps(text, allMatches)
            .OrderByDescending(m => m.StartIndex)
            .ToList();

        // Apply replacements
        var processedText = text;
        var emittedTypes = new Dictionary<string, (PIIStrategy Strategy, int Count)>();

        foreach (var match in sortedMatches)
        {
            var replacement = GetReplacement(match);
            processedText = processedText.Remove(match.StartIndex, match.Length)
                                        .Insert(match.StartIndex, replacement);

            var key = match.PIIType;
            if (emittedTypes.TryGetValue(key, out var existing))
                emittedTypes[key] = (existing.Strategy, existing.Count + 1);
            else
                emittedTypes[key] = (match.Strategy, 1);
        }

        // Emit events for each PII type detected
        foreach (var (piiType, (strategy, count)) in emittedTypes)
        {
            await emitAsync(piiType, strategy, count).ConfigureAwait(false);
        }

        return processedText;
    }

    private async Task<List<PIIMatch>> DetectPIIAsync(string text, CancellationToken cancellationToken)
    {
        var allMatches = new List<PIIMatch>();

        // Run built-in detectors
        allMatches.AddRange(DetectEmail(text));
        allMatches.AddRange(DetectCreditCard(text));
        allMatches.AddRange(DetectSSN(text));
        allMatches.AddRange(DetectPhone(text));
        allMatches.AddRange(DetectIPAddress(text));

        // Run custom detectors
        foreach (var detector in CustomDetectors)
        {
            allMatches.AddRange(detector.Detect(text));
        }

        // Run external detector if configured
        if (ExternalDetector != null)
        {
            var externalMatches = await ExternalDetector(text, cancellationToken);
            allMatches.AddRange(externalMatches);
        }

        return allMatches;
    }

    //     
    // DETECTION METHODS
    //     

    private IEnumerable<PIIMatch> DetectEmail(string text)
    {
        foreach (Match match in EmailRegex.Matches(text))
            yield return new PIIMatch("Email", match.Value, match.Index, match.Length, EmailStrategy);
    }

    private IEnumerable<PIIMatch> DetectCreditCard(string text)
    {
        foreach (Match match in CreditCardRegex.Matches(text))
        {
            var digitsOnly = new string(match.Value.Where(char.IsDigit).ToArray());
            if (digitsOnly.Length >= 13 && digitsOnly.Length <= 19 && IsValidLuhn(digitsOnly))
                yield return new PIIMatch("CreditCard", match.Value, match.Index, match.Length, CreditCardStrategy);
        }
    }

    private IEnumerable<PIIMatch> DetectSSN(string text)
    {
        foreach (Match match in SSNRegex.Matches(text))
            yield return new PIIMatch("SSN", match.Value, match.Index, match.Length, SSNStrategy);
    }

    private IEnumerable<PIIMatch> DetectPhone(string text)
    {
        foreach (Match match in PhoneRegex.Matches(text))
            yield return new PIIMatch("Phone", match.Value, match.Index, match.Length, PhoneStrategy);
    }

    private IEnumerable<PIIMatch> DetectIPAddress(string text)
    {
        foreach (Match match in IPAddressRegex.Matches(text))
            yield return new PIIMatch("IPAddress", match.Value, match.Index, match.Length, IPAddressStrategy);
    }

    //     
    // STRATEGY IMPLEMENTATIONS
    //     

    private string GetReplacement(PIIMatch match)
    {
        if (match.Strategy != PIIStrategy.Block)
        {
            var customReplacement = CustomDetectors
                .FirstOrDefault(detector => string.Equals(
                    detector.Name,
                    match.PIIType,
                    StringComparison.Ordinal))
                ?.Replacement;
            if (customReplacement is not null)
                return customReplacement;
        }

        return match.Strategy switch
        {
            PIIStrategy.Block => throw new InvalidOperationException("Block should be handled before replacement"),
            PIIStrategy.Redact => $"[{match.PIIType.ToUpperInvariant()}_REDACTED]",
            PIIStrategy.Mask => MaskValue(match.Value, match.PIIType),
            PIIStrategy.Hash => HashValue(match.Value, match.PIIType),
            _ => match.Value
        };
    }

    private static string MaskValue(string value, string piiType)
    {
        return piiType switch
        {
            "Email" => MaskEmail(value),
            "CreditCard" => "****-****-****-" + new string(value.Where(char.IsDigit).ToArray())[^4..],
            "SSN" => "***-**-" + value[^4..],
            "Phone" => "***-***-" + new string(value.Where(char.IsDigit).ToArray())[^4..],
            "IPAddress" => "***.***.***.***",
            _ => new string('*', value.Length)
        };
    }

    private static string MaskEmail(string email)
    {
        var atIndex = email.IndexOf('@');
        return atIndex <= 1 ? "***@" + email[(atIndex + 1)..] : email[0] + new string('*', atIndex - 1) + email[atIndex..];
    }

    private static string HashValue(string value, string piiType)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
        var shortHash = Convert.ToHexString(hash)[..8].ToLowerInvariant();
        return $"<{piiType.ToLowerInvariant()}_hash:{shortHash}>";
    }

    private static bool IsValidLuhn(string digits)
    {
        if (string.IsNullOrEmpty(digits) || !digits.All(char.IsDigit)) return false;
        var sum = 0;
        var alternate = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var n = digits[i] - '0';
            if (alternate) { n *= 2; if (n > 9) n -= 9; }
            sum += n;
            alternate = !alternate;
        }
        return sum % 10 == 0;
    }

    private async Task EmitPIIDetectedEventAsync(HookContext context, string piiType, PIIStrategy strategy, int count)
    {
        try
        {
            await context.PublishAsync(new PIIDetectedEvent(
                AgentName: context.AgentName,
                PIIType: piiType,
                Strategy: strategy,
                OccurrenceCount: count));
        }
        catch (InvalidOperationException)
        {
            // EventCoordinator not configured
        }
    }

    /// <summary>Adds a custom PII detector with a regex pattern.</summary>
    public PIIMiddleware AddCustomDetector(string name, string pattern, PIIStrategy strategy, string? replacement = null)
    {
        CustomDetectors.Add(new CustomPIIDetector(name, new Regex(pattern, RegexOptions.Compiled), strategy, replacement));
        return this;
    }
}

//      
// SUPPORTING TYPES
//      

/// <summary>
/// Strategy for handling detected PII.
/// </summary>
public enum PIIStrategy
{
    /// <summary>Block the entire message (throws exception).</summary>
    Block,
    /// <summary>Replace PII with [TYPE_REDACTED].</summary>
    Redact,
    /// <summary>Partially mask PII (e.g., ***-***-1234).</summary>
    Mask,
    /// <summary>Replace PII with a hash.</summary>
    Hash,
    /// <summary>Allow PII to pass through unchanged.</summary>
    Allow
}

/// <summary>
/// Represents a detected PII match.
/// </summary>
public record PIIMatch(
    string PIIType,
    string Value,
    int StartIndex,
    int Length,
    PIIStrategy Strategy);

/// <summary>
/// Custom PII detector with regex pattern.
/// </summary>
public class CustomPIIDetector
{
    public string Name { get; }
    public Regex Pattern { get; }
    public PIIStrategy Strategy { get; }
    public string? Replacement { get; }

    public CustomPIIDetector(string name, Regex pattern, PIIStrategy strategy, string? replacement = null)
    {
        Name = name;
        Pattern = pattern;
        Strategy = strategy;
        Replacement = replacement;
    }

    public IEnumerable<PIIMatch> Detect(string text)
    {
        foreach (Match match in Pattern.Matches(text))
        {
            yield return new PIIMatch(Name, match.Value, match.Index, match.Length, Strategy);
        }
    }
}

/// <summary>
/// Event emitted when PII is detected.
/// </summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("PII_DETECTED")]
public record PIIDetectedEvent(
    string AgentName,
    string PIIType,
    PIIStrategy Strategy,
    int OccurrenceCount) : AgentEvent, IObservabilityEvent;

/// <summary>
/// Exception thrown when PII is blocked.
/// </summary>
public class PIIBlockedException : Exception
{
    public string PIIType { get; }

    public PIIBlockedException(string message, string piiType)
        : base(message)
    {
        PIIType = piiType;
    }
}
