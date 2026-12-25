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

/// <summary>Settings of the views the computer tools show without being asked.</summary>
[AgentConfig(Section = "computerView")]
public sealed partial record ComputerViewConfig
{
    /// <summary>
    /// Whether Act's answers show the desktop by themselves: where the agent is working in full, the rest in short, and a
    /// screenshot when text does not say enough. For an agent that is given Act alone, as it then needs no
    /// tool to look with; <see cref="AgentConfigComputerExtensions.WithAutomaticComputer"/> sets both.
    /// </summary>
    public partial bool Automatic { get; init; } = false;

    /// <summary>
    /// With <see cref="Automatic"/>: what the model is told once it has opened the computer tools. The first look starts the
    /// helper where <see cref="Sandbox.HelperLocator"/> finds it: with <see cref="ComputerHarnessConfig.HelperPath"/> set, use
    /// <see cref="OpeningView.None"/>.
    /// </summary>
    public partial OpeningView Opening { get; init; } = OpeningView.Both;
}

/// <summary>
/// With automatic views (<see cref="ComputerViewConfig.Automatic"/>): tells the model what is on the desktop once it has opened
/// the computer tools, so that no call is spent on it, and puts the picture an Act answer brings beside its text. The first look
/// is a notification, not the opening call's result: the runtime leaves that call out of what the model reads. Without the
/// setting it does nothing, and starts nothing.
/// </summary>
[Middleware(Identity)]
public sealed class ComputerViewMiddleware(ComputerDesktops desktops, IConfig<ComputerViewConfig> config) : IToolHarnessMiddleware
{
    /// <summary>Stable configuration identity.</summary>
    public const string Identity = "computer.view";

    /// <summary>Where Act leaves its answer as parts (<see cref="ToolResultMetadata"/>), when a result's JSON is not all of it.</summary>
    internal const string Parts = "computer.answer";

    /// <inheritdoc />
    public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Exception is null && context.ResultMetadata.TryGet<IReadOnlyList<AIContent>>(Parts, out var parts)) context.Result = parts;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task AfterIterationAsync(AfterIterationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ToolOutcomes.Values.All(o => o.FunctionName != nameof(ComputerToolHarness))) return;
        var settings = config.For(context);
        if (!settings.Automatic || settings.Opening == OpeningView.None || !context.RuntimeCapabilities.TryGet<ISandboxSession>(out var sandbox)) return;
        (string Text, CaptureResult? Picture) opening;
        bool first;
        try
        {
            var session = await desktops.GetSessionAsync(sandbox, null, cancellationToken).ConfigureAwait(false);
            if (session.Desktop.Accessibility is not { } a11y) return;
            var model = await context.GetModelAsync(HPD.Agent.Providers.ProviderClientFamily.Chat, cancellationToken: cancellationToken).ConfigureAwait(false);
            var pictures = ComputerToolHarness.WithoutImages(model?.Key.ModelName, model?.Capabilities?.InputModalities) is null;
            var conversation = session.Conversation(context.ThreadId);
            first = conversation.Work.Windows.Count == 0;
            opening = await AutomaticView.OpenAsync(a11y, pictures ? session.Desktop.Capture : null, conversation, settings.Opening,
                new ComputerHarnessConfig().ToObserveOptions() with { Automatic = true }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return; /* the first Act says why */ }
        var contents = new List<HPD.Agent.ClientTools.IToolResultContent> { new HPD.Agent.ClientTools.TextContent(first ? $"{AutomaticView.Guide}\n\n{opening.Text}" : opening.Text) };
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
