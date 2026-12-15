using HPD.Agent.Providers;
using HPD.Agent.TUI.Sample.Providers;
using HPD.Agent.TUI.Sample.Shell;
using HPD.TUI.Flows;
using HPD.TUI.Models;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI.Sample.Commands;

/// <summary>
/// /model: pick a provider, then one of its models, from the models.dev catalog. Escape on the model list goes back
/// to the providers. <c>/model &lt;provider&gt; &lt;model&gt;</c> skips the dialogs. The choice applies to every
/// message sent after it, through <see cref="AgentActions.RunConfig"/>.
/// </summary>
internal static class ModelPicker
{
    private sealed class Choice
    {
        public ProviderChoice? Provider;
        public ModelDescriptor? Model;
    }

    public static void Register(ChatApp app, IModelSource source)
    {
        app.Commands.Register(new CommandDescriptor("model", (context, ct) => PickAsync(app, source, CommandText.Args(context), ct).AsValueTask())
        {
            Description = "Pick the model for the next messages",
            Category = "Model",
            ArgumentHint = "[<provider> <model>]",
            CompleteArgumentsAsync = CommandText.Complete(() => source.ProviderKeys),
            Order = 40
        });
    }

    private static async Task PickAsync(ChatApp app, IModelSource source, string[] args, CancellationToken cancellationToken)
    {
        if (args is [var providerKey, var modelId])
        {
            Use(app, providerKey, modelId);
            await app.NoticeAsync("Model selected", $"{providerKey} / {modelId}");
            return;
        }

        IReadOnlyList<ProviderChoice> choices;
        try
        {
            choices = await source.GetProvidersAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await app.NoticeAsync($"Could not load models from {source.Origin}", $"{exception.Message}\nUse /model <provider> <model> instead.", TranscriptSeverity.Error);
            return;
        }

        var picked = await app.Dialogs.RunStepsAsync(new Choice(), steps => steps
            .Step(async (dialogs, state, ct) =>
            {
                var provider = await dialogs.SelectAsync(
                    "Provider",
                    choices,
                    static choice => choice.IsReady ? $"{choice.Name}  ({choice.Key})" : $"{choice.Name}  ({choice.Key}, needs setup)",
                    allowFilter: true,
                    cancellationToken: ct);
                state.Provider = provider.Value;
                return provider.ToStep();
            })
            .Step(async (dialogs, state, ct) =>
            {
                var models = await source.GetModelsAsync(state.Provider!.Key, ct);
                if (models.Count == 0)
                {
                    // A server without a model catalog lists providers only: ask for the model id.
                    var typed = await dialogs.InputAsync($"{state.Provider.Name} model id", cancellationToken: ct);
                    state.Model = typed.IsSubmitted ? new ModelDescriptor { Key = new ModelKey(state.Provider.Key, "", typed.Value!.Trim()) } : null;
                    return typed.ToStep();
                }

                var model = await dialogs.SelectAsync(
                    $"{state.Provider.Name} model",
                    models,
                    static choice => ModelPresentation.Describe(choice),
                    allowFilter: true,
                    cancellationToken: ct);
                state.Model = model.Value;
                return model.ToStep();
            }), cancellationToken);

        if (!picked.IsSubmitted || picked.Value is not { Provider: { } chosenProvider, Model: { } chosenModel })
            return;
        Use(app, chosenProvider.Key, chosenModel.Key.ModelName);
        await app.NoticeAsync(
            "Model selected",
            chosenProvider.IsReady
                ? $"{chosenProvider.Key} / {chosenModel.Key.ModelName}"
                : $"{chosenProvider.Key} / {chosenModel.Key.ModelName}\n{chosenProvider.Name} needs setup first: /provider {chosenProvider.Key} setup",
            chosenProvider.IsReady ? TranscriptSeverity.Info : TranscriptSeverity.Warning);
    }

    private static void Use(ChatApp app, string providerKey, string modelId)
        => app.Model = new SelectedModel(providerKey, modelId);
}
