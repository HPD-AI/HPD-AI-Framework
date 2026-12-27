using System.Collections.Concurrent;
using System.Text;
using HPD.Agent.AspNetCore;
using HPD.Agent.TUI.Sample.Modes;
using HPD.Agent.TUI.Sample.Providers;
using HPD.Agent.TUI.Sample.Shell;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Core;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;
using HPD.TUI.Transcript;
using HPD.TUI.Markdown;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace HPD.Agent.TUI.Sample.Tests;

/// <summary>
/// The sample's <c>connect</c> mode, against a TestServer hosting what <c>serve</c> hosts (the scripted demo agent):
/// the same backend, chat app and /model picker the terminal runs, with keys fed the way a terminal sends them.
/// </summary>
public sealed class ConnectTests
{
    private static readonly Uri BaseUrl = new("http://localhost/");

    [Fact]
    public async Task Backend_ListsAgents_AndReportsTheAgentsOwnModel()
    {
        await using var server = await ServerFixture.StartAsync();
        await using var backend = await server.ConnectAsync();

        Assert.Equal("demo-agent", backend.AgentId);
        Assert.Equal("demo-script", backend.AgentModel);
        await using var assistant = await server.ConnectAsync("assistant");
        Assert.Equal("assistant", assistant.AgentId);
        Assert.Equal("qwen/qwen3.7-plus", assistant.AgentModel);
    }

    [Fact]
    public async Task Backend_UnknownAgent_FailsWithTheAgentsThere()
    {
        await using var server = await ServerFixture.StartAsync();

        var error = await Assert.ThrowsAsync<ConnectException>(() => server.ConnectAsync("nope"));

        Assert.Contains("no agent 'nope'", error.Message);
        Assert.Contains("demo-agent", error.Message);
    }

    [Fact]
    public async Task ModelSource_ListsTheServersChatProviders_WithoutModels()
    {
        await using var server = await ServerFixture.StartAsync();
        await using var backend = await server.ConnectAsync();

        var providers = await backend.Models!.GetProvidersAsync();

        Assert.Contains(providers, provider => provider.Key == "openrouter");
        Assert.Equal(providers.Select(static provider => provider.Key).Order(), backend.Models.ProviderKeys.Order());
        Assert.Empty(await backend.Models.GetModelsAsync("openrouter"));
        Assert.Equal("the server", backend.Models.Origin);
    }

    [Fact]
    public async Task Chat_SendsAMessage_AndShowsTheScriptedReply()
    {
        await using var server = await ServerFixture.StartAsync();
        await using var backend = await server.ConnectAsync();
        await using var terminal = new KeyTerminal();
        await using var app = await ChatApp.CreateAsync(backend.Settings(ThreadTarget.Draft(backend.AgentId), new SelectedModel(null, backend.AgentModel!)), terminal);
        var running = app.RunAsync();

        await terminal.TypeAsync("hello there");
        terminal.Press(KeyCode.Enter);

        await WaitAsync(() => AssistantText(app).Any(text => text.Contains("You said: _hello there_")), "the scripted reply is shown");
        Assert.Contains("hello there", server.Requests.Single(request => request.Path.EndsWith("/inputs")).Body);
        await StopAsync(app, running);
    }

    [Fact]
    public async Task ModelCommand_PicksAProviderAndATypedModelId_ThatTheNextRunSends()
    {
        await using var server = await ServerFixture.StartAsync();
        await using var backend = await server.ConnectAsync();
        await using var terminal = new KeyTerminal();
        await using var app = await ChatApp.CreateAsync(backend.Settings(ThreadTarget.Draft(backend.AgentId), new SelectedModel(null, backend.AgentModel!)), terminal);
        var running = app.RunAsync();

        await terminal.TypeAsync("/model");
        terminal.Press(KeyCode.Enter);
        await WaitForDialogAsync(app, running, "OpenRouter", "the provider dialog lists the server's providers");
        await terminal.TypeAsync("openr");
        terminal.Press(KeyCode.Enter);
        // The server reports no models per provider, so the picker asks for the id.
        await WaitForDialogAsync(app, running, "OpenRouter model id", "the model id dialog opens");
        await terminal.TypeAsync("acme/test-model");
        terminal.Press(KeyCode.Enter);

        await WaitAsync(() => app.Model == new SelectedModel("openrouter", "acme/test-model"), "the model is selected");
        Assert.NotNull(app.Thread.Actions.RunConfig);

        await terminal.TypeAsync("hi");
        terminal.Press(KeyCode.Enter);
        await WaitAsync(() => server.Requests.Any(request => request.Path.EndsWith("/inputs")), "the message reaches the server");
        var body = server.Requests.First(request => request.Path.EndsWith("/inputs")).Body;
        Assert.Contains("\"key\":\"openrouter\"", body);
        Assert.Contains("\"modelName\":\"acme/test-model\"", body);
        await StopAsync(app, running);
    }

    private static IEnumerable<string> AssistantText(ChatApp app)
        => app.Transcript.Snapshot().Entries
            .Where(static entry => entry.Key?.StartsWith("assistant:", StringComparison.Ordinal) == true)
            .Select(static entry => entry.Cell is MarkdownCell markdown ? markdown.Stream.Document.Source : "");

    // Draws the dialogs on the app's own thread: drawing them here would change them while the app draws them too.
    private static async Task WaitForDialogAsync(ChatApp app, Task running, string text, string because)
    {
        var shown = "";
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            if (running.IsCompleted)
                await running; // an app that failed says why
            var drawn = app.App.InvokeAsync(() => { shown = TuiCapture.RenderToString(app.Dialogs.InlineDialogs, 100, 30); }).AsTask();
            if (await Task.WhenAny(drawn, running, Task.Delay(TimeSpan.FromSeconds(5))) == drawn)
            {
                await drawn;
                if (shown.Contains(text))
                    return;
            }

            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for: {because}. The dialogs last showed:\n{shown}");
            await Task.Delay(20);
        }
    }

    private static async Task StopAsync(ChatApp app, Task running)
    {
        app.App.Stop();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task WaitAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for: {because}.");
            await Task.Delay(20);
        }
    }

    /// <summary>A request the app made to the server.</summary>
    private sealed record Seen(string Path, string Body);

    private sealed class ServerFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;

        private ServerFixture(WebApplication app, HttpClient http, ConcurrentQueue<Seen> requests)
        {
            _app = app;
            _http = http;
            Requests = requests;
        }

        public ConcurrentQueue<Seen> Requests { get; }

        public static async Task<ServerFixture> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            ServeMode.AddAgents(builder.Services);
            var app = builder.Build();
            app.MapHPDAgent();
            await app.StartAsync();
            var requests = new ConcurrentQueue<Seen>();
            var http = new HttpClient(new RecordingHandler(app.GetTestServer().CreateHandler(), requests)) { BaseAddress = BaseUrl };
            return new ServerFixture(app, http, requests);
        }

        public Task<ChatBackend> ConnectAsync(string? agent = null)
            => ChatBackend.ConnectAsync(BaseUrl, new Dictionary<string, string>(), agent, httpClient: _http);

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class RecordingHandler(HttpMessageHandler inner, ConcurrentQueue<Seen> seen) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
                seen.Enqueue(new Seen(request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>A terminal that shows nothing and delivers the keys a test presses, one at a time, as a real terminal does.</summary>
    private sealed class KeyTerminal : ITerminal, ITerminalInput
    {
        private readonly System.Threading.Channels.Channel<TerminalInputEvent> _input = System.Threading.Channels.Channel.CreateUnbounded<TerminalInputEvent>();

        public ITerminalInput Input => this;

        public void Press(KeyCode code) => _input.Writer.TryWrite(TerminalInputEvent.FromKey(new KeyEvent(code)));

        public async Task TypeAsync(string text)
        {
            foreach (var ch in text)
            {
                _input.Writer.TryWrite(TerminalInputEvent.FromKey(new KeyEvent(KeyCode.Character, new Rune(ch))));
                await Task.Delay(2);
            }
        }

        public TerminalSize GetSize() => new(100, 30);

        public void Write(ReadOnlySpan<char> text)
        {
        }

        public void Flush()
        {
        }

        public void HideCursor()
        {
        }

        public void ShowCursor()
        {
        }

        public ValueTask<TerminalInputEvent> ReadAsync(CancellationToken cancellationToken = default)
            => _input.Reader.ReadAsync(cancellationToken);

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
