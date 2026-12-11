using HPD.Agent.TUI.Sample.Providers;
using HPD.Agent.TUI.Sample.Shell;
using HPD.TUI.Models;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI.Sample.Commands;

/// <summary>
/// /providers lists the chat providers and whether each has its secrets. /provider shows one provider's status or
/// setup, or picks one of its models.
/// </summary>
internal static class ProviderCommands
{
    public static void Register(ChatApp app, ProviderSetup providers)
    {
        var keys = providers.Providers.Select(static provider => provider.Key).ToArray();
        app.Commands
            .Register(new CommandDescriptor("providers", (_, _) => ListAsync(app, providers).AsValueTask())
            {
                Description = "List providers and their setup",
                Category = "Model",
                Order = 41
            })
            .Register(new CommandDescriptor("provider", (context, _) => ProviderAsync(app, providers, CommandText.Args(context)).AsValueTask())
            {
                Description = "One provider: status, setup, use a model",
                Category = "Model",
                ArgumentHint = "<key> [status | setup | use <model>]",
                CompleteArgumentsAsync = CommandText.Complete(() => keys, static _ => ["status", "setup", "use"]),
                Order = 42
            });
    }

    private static async Task ListAsync(ChatApp app, ProviderSetup providers)
    {
        var rows = new List<(ProviderInfo Provider, bool Ready)>();
        foreach (var provider in providers.Providers)
            rows.Add((provider, (await providers.State.GetStatusAsync(provider.Key)).IsAuthenticated));

        var body = Columns.Two(
            rows.OrderByDescending(static row => row.Ready)
                .Select(static row => (row.Provider.Key, $"{(row.Ready ? "ready      " : "needs setup")}  {row.Provider.Name}")),
            Brand.Cyan,
            Brand.Muted);
        await app.OnUi(() => app.Notice("Providers  · /provider <key> setup · /model", body));
    }

    private static async Task ProviderAsync(ChatApp app, ProviderSetup providers, string[] args)
    {
        if (args.Length == 0 || providers.Find(args[0]) is not { } provider)
        {
            await app.NoticeAsync(
                args.Length == 0 ? "Usage" : $"No provider {args[0]}",
                "/provider <key> [status | setup | use <model>]   (/providers lists the keys)",
                TranscriptSeverity.Warning);
            return;
        }

        switch (args.Skip(1).ToArray())
        {
            case [] or ["status"]:
                var status = await providers.State.GetStatusAsync(provider.Key);
                var current = app.Model.Provider == provider.Key ? $"in use with {app.Model.Model}" : "not in use";
                await app.NoticeAsync(
                    provider.Name,
                    $"{(status.IsAuthenticated ? "ready" : status.IsExpired ? "secret expired" : "needs setup")} · {current}\n" +
                    $"secrets: {(provider.Secrets.Count == 0 ? "none" : string.Join(", ", provider.Secrets.Select(static secret => secret.Key)))}");
                break;
            case ["setup" or "secrets"]:
                await app.NoticeAsync($"{provider.Name} setup", Setup(provider));
                break;
            case ["use" or "model", var model]:
                app.Model = new SelectedModel(provider.Key, model);
                await app.NoticeAsync("Model selected", $"{provider.Key} / {model}");
                break;
            default:
                await app.NoticeAsync("Usage", "/provider <key> [status | setup | use <model>]", TranscriptSeverity.Warning);
                break;
        }
    }

    private static string Setup(ProviderInfo provider)
    {
        if (provider.Secrets.Count == 0)
            return "No secret needed.";
        var lines = new List<string> { "Set each secret in the environment, user-secrets or appsettings.json:" };
        foreach (var secret in provider.Secrets)
        {
            var variable = secret.EnvironmentVariables.FirstOrDefault() ?? secret.Key.Replace(":", "__", StringComparison.Ordinal);
            lines.Add($"  export {variable}=...");
            lines.Add($"  dotnet user-secrets set \"{secret.Key}\" ... --project samples/HPD-Agent.TUI.Sample");
        }

        lines.Add("Then restart the app.");
        return string.Join('\n', lines);
    }
}
