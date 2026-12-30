using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Sandbox;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>What the model is shown of the desktop when it opens the computer tools, with automatic views.</summary>
public enum OpeningView
{
    /// <summary>What accessibility tells: the windows, and all of the one in front.</summary>
    Text,

    /// <summary>A screenshot, and the windows' names.</summary>
    Picture,

    /// <summary>Both.</summary>
    Both,

    /// <summary>Nothing: the first Act answer shows all of it.</summary>
    None,
}

/// <summary>
/// With automatic views (<see cref="ComputerHarnessConfig.AutomaticView"/>): what the model is told once it has opened the
/// computer tools, so that no call is spent on it, and how an Act answer brings its picture. <see cref="ComputerDesktops"/> calls it.
/// </summary>
internal static class ComputerView
{
    /// <summary>Where Act leaves its answer as parts (<see cref="ToolResultMetadata"/>), when a result's JSON is not all of it.</summary>
    internal const string Parts = "computer.answer";

    /// <summary>
    /// The first look at the desktop, when the model has just opened the computer tools. It is a notification, not the opening
    /// call's result: the runtime leaves that call out of what the model reads.
    /// </summary>
    internal static async Task OpenAsync(ComputerDesktops desktops, AfterIterationContext context, CancellationToken cancellationToken)
    {
        if (context.ToolOutcomes.Values.All(o => o.FunctionName != nameof(ComputerToolHarness))) return;
        if (ComputerHarnessConfig.In(context.AgentConfig) is not { AutomaticView: true, Opening: not OpeningView.None } settings
            || !desktops.Offered.Act || !context.RuntimeCapabilities.TryGet<ISandboxSession>(out var sandbox)) return;
        (string Text, CaptureResult? Picture) opening;
        bool first;
        try
        {
            var session = await desktops.GetSessionAsync(sandbox, settings.ToBindingOptions(), cancellationToken).ConfigureAwait(false);
            if (session.Desktop.Accessibility is not { } a11y) return;
            var model = await context.GetModelAsync(HPD.Agent.Providers.ProviderClientFamily.Chat, cancellationToken: cancellationToken).ConfigureAwait(false);
            var pictures = ComputerToolHarness.WithoutImages(model?.Key.ModelName, model?.Capabilities?.InputModalities) is null;
            var conversation = session.Conversation(context.ThreadId);
            first = conversation.Work.Windows.Count == 0;
            opening = await AutomaticView.OpenAsync(a11y, pictures ? session.Desktop.Capture : null, conversation, settings.Opening,
                settings.ToObserveOptions(desktops.Offered.Observe), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return; /* the first Act says why */ }
        var contents = new List<HPD.Agent.ClientTools.IToolResultContent> { new HPD.Agent.ClientTools.TextContent(first ? $"{AutomaticView.Guide(desktops.Offered)}\n\n{opening.Text}" : opening.Text) };
        if (opening.Picture is { Ok: true, Capture: { } c } picture)
            contents.Add(new HPD.Agent.ClientTools.BinaryContent(c.MediaType, Convert.ToBase64String(picture.Image.Span), Filename: c.Id));
        await context.NotifyAsync(AgentNotificationSource.ForHarness("computer", "view"), new ToolResultPayload(Text: opening.Text, Content: contents),
            new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn }).ConfigureAwait(false);
    }

    /// <summary>Quotes and signs as they are, not as \u0022: it goes to a model, never into a page.</summary>
    private static readonly ComputerToolHarnessJsonContext Plain = new(new JsonSerializerOptions(ComputerToolHarnessJsonContext.Default.Options)
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>An Act answer as the model gets it: the JSON, the view as it is (not escaped into the JSON), and the picture.</summary>
    internal static async ValueTask<IReadOnlyList<AIContent>> ContentAsync(ActResult result, Func<DataContent, ValueTask<AIContent>> offload)
    {
        var text = new TextContent($"{JsonSerializer.Serialize(result with { View = null }, Plain.ActResult)}\n{result.View}");
        return result.Picture is { Capture: { } c } picture
            ? [text, await offload(new DataContent(picture.Image, c.MediaType) { Name = c.Id }).ConfigureAwait(false)] : [text];
    }
}
