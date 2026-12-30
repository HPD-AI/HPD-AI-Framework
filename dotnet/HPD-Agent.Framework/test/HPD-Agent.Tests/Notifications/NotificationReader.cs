using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Notifications;

/// <summary>A notification as the model reads it: its label's attributes and its text.</summary>
internal sealed record SeenNotification(IReadOnlyDictionary<string, string> Attributes, string Text);

/// <summary>Finds the notifications in what a model was sent, in a tool's result or in a message of their own.</summary>
internal static partial class NotificationReader
{
    public static List<SeenNotification> Of(IEnumerable<ChatMessage> messages) => [.. messages
        .SelectMany(static message => message.Contents).Select(TextOf)
        .SelectMany(static text => Labelled().Matches(text))
        .Select(static match => new SeenNotification(
            Attribute().Matches(match.Groups["attributes"].Value).ToDictionary(
                static attribute => attribute.Groups["name"].Value, static attribute => WebUtility.HtmlDecode(attribute.Groups["value"].Value)),
            match.Groups["text"].Value))];

    public static SeenNotification One(ChatMessage message) => Assert.Single(Of([message]));

    /// <summary>What a content says, a tool's result included.</summary>
    public static string TextOf(AIContent content) => content switch
    {
        TextContent text => text.Text,
        FunctionResultContent { Result: string text } => text,
        FunctionResultContent { Result: JsonElement json } => json.GetRawText(),
        FunctionResultContent { Result: IEnumerable<AIContent> parts } => string.Join("\n", parts.OfType<TextContent>().Select(static part => part.Text)),
        _ => string.Empty
    };

    [GeneratedRegex("<agent_notification(?<attributes>[^>]*)>\\nFrom the running app, not from the user\\.\\n(?<text>.*?)\\n</agent_notification>", RegexOptions.Singleline)]
    private static partial Regex Labelled();

    [GeneratedRegex("(?<name>[A-Za-z]+)=\"(?<value>[^\"]*)\"")]
    private static partial Regex Attribute();
}
