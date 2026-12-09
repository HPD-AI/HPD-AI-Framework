using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HPD.Agent.Channels;

namespace HPD.Agent.Bots;

/// <summary>What a bot's own button does.</summary>
internal enum BotControlKind
{
    /// <summary>Picks one of a request's choices (<see cref="ChannelRequestPrompt.Choices"/>), by index.</summary>
    Choice,

    /// <summary>Picks an option of a request's only question, by index.</summary>
    Option,

    /// <summary>Opens a form for a request's questions.</summary>
    Answer,

    /// <summary>Stops a turn.</summary>
    Stop
}

/// <summary>A bot's own button, read back from its platform data.</summary>
/// <param name="Kind">What it does.</param>
/// <param name="Token">The request's <see cref="BotControls.RequestToken"/>; empty for a stop.</param>
/// <param name="Index">The choice or option index; 0 otherwise.</param>
/// <param name="ExecutionId">For a stop, the turn's execution; null stops the turn running now.</param>
internal sealed record BotControl(BotControlKind Kind, string Token, int Index, string? ExecutionId);

/// <summary>
/// The data a bot's buttons carry, short enough for every platform (Telegram's <c>callback_data</c> holds 64 bytes,
/// Discord's <c>custom_id</c> 100 characters): a request is named by a short token of its ID, and a choice or option by
/// its index. The conversation is the one the button was clicked in, so it is not encoded. The token is a hash, not a
/// lookup, so a button still answers after the bot restarts.
/// </summary>
internal static class BotControls
{
    private const string Prefix = "hpd:";

    /// <summary>
    /// A short, stable token for a request ID: the first 12 characters of its SHA-256 in base64url. Find the request
    /// again with <see cref="BotChannels.GetPendingRequestByTokenAsync"/>.
    /// </summary>
    public static string RequestToken(string requestId)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(requestId), hash);
        return Convert.ToBase64String(hash[..9]).Replace('+', '-').Replace('/', '_');
    }

    public static string Choice(string requestId, int index) => $"{Prefix}c:{RequestToken(requestId)}:{index}";

    public static string Option(string requestId, int index) => $"{Prefix}o:{RequestToken(requestId)}:{index}";

    public static string Answer(string requestId) => $"{Prefix}a:{RequestToken(requestId)}";

    /// <summary>A stop control; the execution is left out when it would not fit in <paramref name="limit"/> characters.</summary>
    public static string Stop(string? threadExecutionId, int limit = 64)
    {
        var data = $"{Prefix}s:{threadExecutionId}";
        return data.Length <= limit ? data : $"{Prefix}s:";
    }

    public static bool TryParse(string? data, out BotControl control)
    {
        control = null!;
        if (data is null || !data.StartsWith(Prefix, StringComparison.Ordinal) || data.Length < Prefix.Length + 2 ||
            data[Prefix.Length + 1] != ':')
            return false;
        var kind = data[Prefix.Length];
        var rest = data[(Prefix.Length + 2)..];
        switch (kind)
        {
            case 's':
                control = new BotControl(BotControlKind.Stop, "", 0, rest.Length == 0 ? null : rest);
                return true;
            case 'a' when rest.Length > 0:
                control = new BotControl(BotControlKind.Answer, rest, 0, null);
                return true;
            case 'c' or 'o':
                var colon = rest.LastIndexOf(':');
                if (colon <= 0 ||
                    !int.TryParse(rest.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                    return false;
                control = new BotControl(kind == 'c' ? BotControlKind.Choice : BotControlKind.Option, rest[..colon], index, null);
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// Answers to a request's questions given as text, for platforms with no form: the whole text answers a single question;
/// several questions take one line each, in order. A question with options takes an option's number, ID or label.
/// </summary>
internal static class BotQuestionAnswers
{
    public static IReadOnlyList<QuestionAnswer> FromText(ChannelRequestPrompt prompt, string text)
    {
        var questions = prompt.Questions;
        var lines = questions.Count == 1
            ? [text.Trim()]
            : text.Split('\n').Select(static line => line.Trim()).Where(static line => line.Length > 0).ToArray();
        return [.. questions.Select((question, index) => Read(question, index < lines.Length ? lines[index] : ""))];
    }

    /// <summary>The answers when the only question's option <paramref name="index"/> was picked; null when there is no such option.</summary>
    public static IReadOnlyList<QuestionAnswer>? FromOption(ChannelRequestPrompt prompt, int index) =>
        prompt.Questions is [{ Options: { } options } question] && index >= 0 && index < options.Length
            ? [new QuestionAnswer(question.Id, [options[index].Id])]
            : null;

    /// <summary>The answers from one value per question, such as a form's fields; a missing value leaves its question unanswered.</summary>
    public static IReadOnlyList<QuestionAnswer> FromValues(ChannelRequestPrompt prompt, Func<int, string?> valueAt) =>
        [.. prompt.Questions.Select((question, index) => Read(question, valueAt(index)?.Trim() ?? ""))];

    private static QuestionAnswer Read(AgentQuestion question, string value)
    {
        if (value.Length == 0)
            return new QuestionAnswer(question.Id, []);
        if (question.Options is { Length: > 0 } options)
        {
            var match = int.TryParse(value.TrimEnd('.', ')'), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                        number >= 1 && number <= options.Length
                ? options[number - 1]
                : options.FirstOrDefault(option =>
                    string.Equals(option.Id, value, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(option.Label, value, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return new QuestionAnswer(question.Id, [match.Id]);
        }
        return new QuestionAnswer(question.Id, [], CustomText: value);
    }
}
