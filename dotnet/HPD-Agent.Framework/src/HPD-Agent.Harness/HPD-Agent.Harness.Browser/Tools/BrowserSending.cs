using System.Text;
using System.Text.Json;
using HPD.Agent.Permissions;
using HPD.Agent.ToolHarness.Browser.Connection;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>What a page is about to send because of a step, as a person is shown it and as a <see cref="BrowserSendingPolicy"/> reads it.</summary>
public sealed record BrowserSending
{
    /// <summary>The name an agent's definition has for asking about this.</summary>
    public const string Authority = "browser/sending";

    /// <summary>What the agent did, e.g. <c>click</c>, and to what.</summary>
    public required string Step { get; init; }
    public On? On { get; init; }

    public required string Method { get; init; }

    /// <summary>The host, with its port when it is not the usual one.</summary>
    public required string Site { get; init; }

    /// <summary>Without what is after the question mark, where pages put names and keys.</summary>
    public required string Address { get; init; }

    /// <summary>What is to be done, where many things go to one address: the action or operation the page names.</summary>
    public string? Operation { get; init; }

    /// <summary>Whether a page is opened with it, as by a form.</summary>
    public bool OpensPage { get; init; }

    /// <summary>The address of the page or frame that sends, when it is known.</summary>
    public string? From { get; init; }

    /// <summary>How many fields there are; null when what is sent cannot be read.</summary>
    public int? FieldCount { get; init; }

    /// <summary>The first of them. Long values are cut, and secret ones are <c>(secret)</c>.</summary>
    public required IReadOnlyList<BrowserSentField> Fields { get; init; }

    /// <summary>Reads what a policy was given.</summary>
    public static BrowserSending Of(PreparedPermissionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return input.EffectiveArguments.Deserialize(BrowserJson.Default.BrowserSending)!;
    }

    internal static BrowserSending Of(HeldSending held, string step, On? on) => new()
    {
        Step = step, On = on, Method = held.Method, Site = held.Site, Address = held.Address, Operation = held.Operation, OpensPage = held.OpensPage, FieldCount = held.FieldCount,
        From = Uri.TryCreate(held.FrameAddress, UriKind.Absolute, out var at) && at.Scheme is "http" or "https" ? $"{at.Scheme}://{at.Authority}{at.AbsolutePath}" : null,
        Fields = [.. held.Fields.Select(static f => new BrowserSentField(f.Name, f.Value, f.File, f.Size))],
    };

    internal string Short => $"{Method} {Address[(Address.IndexOf("://", StringComparison.Ordinal) + 3)..]}{(Operation is { } what ? $" ({what})" : "")}";
}

/// <param name="Name">As the page calls it; in JSON the way to it, e.g. <c>items[0].count</c>.</param>
/// <param name="Value">Null for a file.</param>
/// <param name="File">The name of a file.</param>
/// <param name="Bytes">How large the file is, when the browser says it.</param>
public sealed record BrowserSentField(string Name, string? Value, string? File = null, long? Bytes = null);

/// <summary>
/// Asks a person before the browser sends what a page did not send by itself: once, for good for this address, or no. To decide some of it yourself, derive from it, and have the agent use yours with
/// <c>UsePermissionPolicy&lt;MyPolicy&gt;(BrowserSending.Authority)</c>.
/// </summary>
/// <remarks>It is not asked about what no browser shows: a WebSocket, a service worker; nor about a GET that changes something.</remarks>
[PermissionPolicyDefinition("hpd.browser.sending.v1", SemanticVersion = "1")]
public class BrowserSendingPolicy : IPermissionPolicy, IValidatedPermissionRulePolicy
{
    private const string Once = "allow_once", Always = "allow_always", No = "deny_once", RuleType = "hpd.browser.sending.address.v1";

    /// <summary>Decides about one sending. The base asks a person.</summary>
    protected virtual ValueTask<PermissionPolicyResult> EvaluateAsync(BrowserSending sending, PermissionEvaluationContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Ask(sending));

    /// <summary>What a person is asked. What cannot be read is not allowed for good: nobody can say what the next one is.</summary>
    protected static PermissionPolicyResult Ask(BrowserSending sending)
    {
        ArgumentNullException.ThrowIfNull(sending);
        List<PermissionChoice> choices = [new(Once, "Allow once", PermissionDecisionKind.Allow)];
        if (sending.FieldCount is not null) choices.Add(new(Always, Cut($"Always allow {(sending with { Address = SentRequest.Like(sending.Method, sending.Address) }).Short}", 128), PermissionDecisionKind.Allow));
        choices.Add(new(No, "Deny", PermissionDecisionKind.Deny));
        return new()
        {
            Outcome = new PermissionAsk(Cut(Reason(sending), 2048), PermissionRisk.High, new(Cut($"{sending.Method} {sending.Address}", 2048), Cut(sending.Short, 512)), choices),
            PersistenceByChoice = sending.FieldCount is null ? null : new Dictionary<string, PermissionPersistenceProposal>
                { [Always] = new() { Kind = PermissionPersistenceKind.ValidatedRule, RuleTypeId = RuleType, CanonicalRule = Rule(sending) } },
        };
    }

    ValueTask<PermissionPolicyResult> IPermissionPolicy.EvaluateAsync(PreparedPermissionInput input, PermissionEvaluationContext context, CancellationToken cancellationToken) =>
        EvaluateAsync(BrowserSending.Of(input), context, cancellationToken);

    // A rule is the whole of what it allows, so one fits when it is the one that would be made now.
    bool IValidatedPermissionRulePolicy.MatchesStoredDecision(PreparedPermissionInput input, PermissionEvaluationContext context, PermissionDecisionRecord record) =>
        record is { RuleTypeId: RuleType, CanonicalRule: { } rule } && BrowserSending.Of(input) is { FieldCount: not null } sending && JsonElement.DeepEquals(rule, Rule(sending));

    /// <summary>This address, and where one address does many things, this one of them.</summary>
    private static JsonElement Rule(BrowserSending sending)
    {
        var rule = new System.Text.Json.Nodes.JsonObject { ["method"] = sending.Method, ["address"] = SentRequest.Like(sending.Method, sending.Address) };
        if (sending.Operation is not null) rule["operation"] = sending.Operation;
        return JsonSerializer.SerializeToElement(rule, BrowserJson.Default.JsonObject);
    }

    private static string Reason(BrowserSending sending)
    {
        var words = sending.On?.Name ?? sending.On?.Text;
        var on = sending.On is not { } thing ? "" : $" on {(thing.Role is null ? "something" : $"the {thing.Role}")}{(words is null ? "" : $" \"{words}\"")}";
        var what = sending.FieldCount switch { null => "something that cannot be read here", 0 => "nothing but that", 1 => "1 field", var n => $"{n} fields" };
        return $"The step {sending.Step}{on} makes the page send {what} to {sending.Site}{(sending.OpensPage ? ", and open what comes back" : "")}.";
    }

    private static string Cut(string text, int bytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= bytes) return text;
        var (end, used) = (0, 3);                                   // for the dots
        foreach (var rune in text.EnumerateRunes())
        {
            if ((used += rune.Utf8SequenceLength) > bytes) break;
            end += rune.Utf16SequenceLength;
        }
        return text[..end] + "…";
    }
}
