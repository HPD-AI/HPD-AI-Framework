using HPD.Agent.TUI.Sample.Shell;
using HPD.TUI.Terminal;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI.Sample.Modes;

/// <summary>
/// The chat app over a server's services (<c>serve</c>, or any host that maps HPD-Agent.AspNetCore). Nothing runs in
/// this process: /model lists the server's providers, and its agents answer.
/// </summary>
internal static class ConnectMode
{
    public static async Task RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
            throw new OptionException("connect needs the server's URL, for example: connect http://localhost:5100");
        if (!Uri.TryCreate(args[0], UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            throw new OptionException($"Not an http(s) URL: {args[0]}");
        var options = Options.Parse(args[1..], "agent", "session", "thread", "header");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in options.GetAll("header"))
        {
            var separator = header.IndexOf('=');
            if (separator <= 0)
                throw new OptionException($"--header takes Name=Value, got: {header}");
            var name = header[..separator].Trim();
            // The client drops a header it cannot send; say so here instead.
            if (!new HttpRequestMessage().Headers.TryAddWithoutValidation(name, "x"))
                throw new OptionException($"Not a valid HTTP header name: {name}");
            headers[name] = header[(separator + 1)..].Trim();
        }

        ChatBackend backend;
        try
        {
            backend = await ChatBackend.ConnectAsync(url, headers, options.Get("agent"));
        }
        catch (ConnectException exception)
        {
            Console.Error.WriteLine(exception.Message);
            System.Environment.ExitCode = 1;
            return;
        }

        await using (backend)
        {
            ThreadTarget target;
            try
            {
                target = options.Get("session") is { } session
                    ? ThreadTarget.Existing(session, options.Get("thread") ?? await FirstThreadAsync(backend, session), backend.AgentId)
                    : ThreadTarget.Draft(backend.AgentId);
            }
            catch (InvalidOperationException exception)
            {
                Console.Error.WriteLine(exception.Message);
                System.Environment.ExitCode = 1;
                return;
            }

            // The agent's own model, as the server reports it, until /model picks another.
            var settings = backend.Settings(target, new SelectedModel(null, backend.AgentModel ?? "server default"));
            ChatApp app;
            try
            {
                app = await ChatApp.CreateAsync(settings, new ConsoleTerminal());
            }
            catch (InvalidOperationException exception) when (!target.IsDraft)
            {
                Console.Error.WriteLine($"Could not open session {target.SessionId}, thread {target.ThreadId}: {exception.Message}");
                System.Environment.ExitCode = 1;
                return;
            }

            await using (app)
                await app.RunAsync();
        }
    }

    private static async Task<string> FirstThreadAsync(ChatBackend backend, string sessionId)
    {
        var session = await backend.Services.Sessions.GetSessionAsync(sessionId)
            ?? throw new InvalidOperationException($"No session {sessionId}.");
        return session.FirstThreadId
            ?? throw new InvalidOperationException($"Session {sessionId} has no thread; start one with /new.");
    }
}
