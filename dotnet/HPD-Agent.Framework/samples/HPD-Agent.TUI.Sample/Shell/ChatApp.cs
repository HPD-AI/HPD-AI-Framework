using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.TUI.Sample.Commands;
using HPD.Agent.TUI.Sample.Providers;
using HPD.TUI.Components;
using HPD.TUI.Controllers;
using HPD.TUI.Core;
using HPD.TUI.Flows;
using HPD.TUI.Layout;
using HPD.TUI.Models;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;
using HPD.TUI.Transcript;
using HPD.TUI.Views;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI.Sample.Shell;

/// <summary>What a mode hands to the app.</summary>
/// <param name="Services">The agent runtime's hosting services.</param>
/// <param name="AgentId">The agent that answers.</param>
/// <param name="Target">The thread to open: an existing one, or a draft created by the first message.</param>
/// <param name="Mode">Shown in the welcome line, such as "demo".</param>
/// <param name="Model">The provider and model the agent starts with, for the header.</param>
/// <param name="Models">Where /model gets providers and models; null when the mode has none.</param>
/// <param name="Providers">The local providers for /providers; null when they are not this machine's.</param>
internal sealed record ChatSettings(
    HPDAgentHostingServices Services,
    string AgentId,
    ThreadTarget Target,
    string Mode,
    SelectedModel Model,
    IModelSource? Models,
    ProviderSetup? Providers);

/// <summary>A provider and model; <see cref="Provider"/> is null when the agent's own client is used.</summary>
internal sealed record SelectedModel(string? Provider, string Model);

/// <summary>
/// The terminal chat app: a header, the transcript, request dialogs above the prompt, the prompt, and a status line.
/// Messages go to the agent thread; lines starting with "/" go to the commands.
/// </summary>
/// <remarks>
/// <code>
/// HPD Agent · assistant · qwen3.7-plus ─────────── session: local · main   header
/// transcript                                                                 TranscriptView
/// request dialogs                                                            DialogService.InlineDialogs
/// › prompt                                                                   PromptView
/// running · Esc cancel · /help ──────────────────────────── 2 questions     status line
/// </code>
/// Everything that touches components runs on the app's dispatcher; work that waits on the agent runs off it and
/// comes back through <see cref="OnUi"/>.
/// </remarks>
internal sealed class ChatApp : IAsyncDisposable
{
    private const string AppName = "HPD Agent";

    private readonly ChatSettings _settings;
    private readonly TranscriptView _transcriptView;
    private readonly PromptView _promptView;
    private readonly HeaderBar _header = new(AppName);
    private readonly StatusBar _status = new();
    private readonly AgentTranscriptMapping _mapping;
    private readonly HashSet<string> _titledSessions = new(StringComparer.Ordinal);
    private SelectedModel _model;
    private string? _sessionTitle;
    private string? _titleOfSession;
    private string? _fault;
    private bool _feedNoticeShown;

    private ChatApp(ChatSettings settings, ManagedTerminalTuiApplication app, AgentThread thread)
    {
        _settings = settings;
        _model = settings.Model;
        App = app;
        Thread = thread;

        // The prompt completes slash commands from the command model, names first, then arguments.
        Commands = new CommandModel();
        Router = new CommandRouter(Commands, ready: false) { Dispatcher = app };
        var prompt = new PromptModel
        {
            Prefix = "› ",
            Placeholder = "Message the agent, or type / for commands",
            ShowVisualCursor = true
        };
        var controller = new PromptController(prompt)
        {
            Autocomplete = new AutocompleteController().Register(new SlashCommandAutocompleteProvider(Commands)),
            Submitted = OnSubmitted,
            Canceled = OnEscape
        };
        _promptView = new PromptView(prompt, controller);

        Transcript = new TranscriptModel();
        _transcriptView = new TranscriptView(Transcript, new TranscriptRenderers().AddAgentCells());

        // The dialog host needs its content first, and the inline dialogs come from the dialog service, so the
        // layout is filled in after both exist.
        var layout = new Stack(Orientation.Vertical);
        var host = new DialogHost(layout, app.Focus);
        Dialogs = new DialogService(host, new DialogServiceOptions
        {
            Presentation = DialogPresentation.Inline,
            Dispatcher = app,
            RequestRender = app.RequestRender
        });
        // The transcript takes the rows the other parts leave; an empty InlineDialogs takes none.
        layout.Add(_header.View)
            .Add(_transcriptView, fill: true)
            .Add(Dialogs.InlineDialogs)
            .Add(_promptView)
            .Add(_status.View);

        app.Theme = Brand.Theme;
        app.SetRoot(host);
        app.SetFocus(_promptView);
        app.Focus.SetOrder(_promptView, _transcriptView);
        app.ShortcutHandler = OnShortcut;
        // Commands typed before the first frame wait for it.
        app.Started += Router.MarkReady;

        // The glue: the thread's events become transcript entries, its requests become dialogs.
        _mapping = thread.MapTranscript(Transcript);
        Requests = thread.ShowRequestsWith(Dialogs);
        thread.Faulted += OnFaulted;
        thread.FeedChanged += OnFeedChanged;
        thread.Changed += _ => Refresh();
        Requests.Changed += _ => Refresh();
        Router.Failed += (command, exception) => Notice($"/{command.SlashName} failed", exception.Message, TranscriptSeverity.Error);

        ChatCommands.Register(this);
        SessionCommands.Register(this);
        AgentCommands.Register(this);
        if (settings.Models is { } models)
            ModelPicker.Register(this, models);
        if (settings.Providers is { } providers)
            ProviderCommands.Register(this, providers);

        Notice($"{AppName} · {settings.Mode} mode. Type a message, or /help for commands.");
        Refresh();
    }

    public ManagedTerminalTuiApplication App { get; }

    public HPDAgentHostingServices Services => _settings.Services;

    public AgentThread Thread { get; }

    public AgentRequests Requests { get; }

    public TranscriptModel Transcript { get; }

    public DialogService Dialogs { get; }

    public CommandModel Commands { get; }

    public CommandRouter Router { get; }

    /// <summary>The agent the current thread submits to.</summary>
    public string AgentId => Thread.Target.AgentId ?? _settings.AgentId;

    /// <summary>The model future messages use; setting it changes the run config of every later submit.</summary>
    public SelectedModel Model
    {
        get => _model;
        set
        {
            _model = value;
            Thread.Actions.RunConfig = value.Provider is { } provider
                ? new AgentRunConfig().WithProvider(provider, value.Model)
                : null;
            _ = OnUi(Refresh);
        }
    }

    /// <summary>Opens the thread and builds the app. Nothing is drawn until <see cref="RunAsync"/>.</summary>
    public static async Task<ChatApp> CreateAsync(ChatSettings settings, ITerminal terminal, CancellationToken cancellationToken = default)
    {
        var app = new ManagedTerminalTuiApplication(terminal);
        try
        {
            var thread = await AgentThread.OpenAsync(
                settings.Services,
                app.AsThreadDispatcher(),
                settings.Target,
                new AgentThreadOptions { Hierarchy = AgentEventHierarchy.ThreadAndDescendants },
                cancellationToken);
            return new ChatApp(settings, app, thread);
        }
        catch
        {
            app.Dispose();
            throw;
        }
    }

    /// <summary>Runs until Ctrl+C, Ctrl+Escape or <paramref name="cancellationToken"/>.</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        // Ctrl+C reaches the process as a signal rather than as a key (see ConsoleTerminal), so it stops the app here.
        ConsoleCancelEventHandler onCtrlC = (_, e) =>
        {
            e.Cancel = true;
            App.Stop();
        };
        Console.CancelKeyPress += onCtrlC;
        try
        {
            await App.RunAsync(cancellationToken: cancellationToken);
        }
        finally
        {
            Console.CancelKeyPress -= onCtrlC;
        }
    }

    /// <summary>Runs <paramref name="action"/> on the app's dispatcher.</summary>
    public Task OnUi(Action action)
    {
        if (App.CheckAccess() || !App.IsRunning)
        {
            action();
            return Task.CompletedTask;
        }

        return App.InvokeAsync(action).AsTask();
    }

    /// <summary>Adds a notice to the transcript. Call on the dispatcher; off it, use <see cref="NoticeAsync"/>.</summary>
    public void Notice(string title, string? body = null, TranscriptSeverity severity = TranscriptSeverity.Info)
        => Notice(title, body is null ? null : new Text(body), severity);

    /// <inheritdoc cref="Notice(string, string?, TranscriptSeverity)"/>
    public void Notice(string title, IComponent? body, TranscriptSeverity severity = TranscriptSeverity.Info)
        => Transcript.Add(new TranscriptEntry($"notice-{Guid.NewGuid():N}", new NoticeCell(title, body, severity), Spacing: 1));

    /// <summary>Adds a notice to the transcript from any thread.</summary>
    public Task NoticeAsync(string title, string? body = null, TranscriptSeverity severity = TranscriptSeverity.Info)
        => OnUi(() => Notice(title, body, severity));

    /// <summary>Reports a failed service call as an error notice; true when it succeeded.</summary>
    public async Task<bool> SucceededAsync(AgentServiceStatus status, string? error, string what)
    {
        if (status == AgentServiceStatus.Success)
            return true;
        await NoticeAsync(what, error ?? status.ToString(), TranscriptSeverity.Error);
        return false;
    }

    /// <summary>Shows a session's title (or id) in the header after it was renamed or opened.</summary>
    public Task ShowSessionTitleAsync(string sessionId, string? title)
        => OnUi(() =>
        {
            _titleOfSession = sessionId;
            _sessionTitle = title;
            Refresh();
        });

    public async ValueTask DisposeAsync()
    {
        Requests.Dispose();
        _mapping.Dispose();
        await Thread.DisposeAsync();
        _transcriptView.Dispose();
        App.Dispose();
    }

    private void OnSubmitted(ReadOnlyMemory<char> value)
    {
        var text = value.ToString().Trim();
        if (text.Length == 0)
            return;
        if (text.StartsWith('/'))
            _ = RunCommandAsync(text);
        else
            _ = SendAsync(text);
    }

    private async Task RunCommandAsync(string line)
    {
        try
        {
            if (!await Router.ExecuteAsync(line))
                await NoticeAsync($"Unknown command {line.Split(' ')[0]}", "Type /help to see the commands.", TranscriptSeverity.Warning);
        }
        catch (Exception exception)
        {
            await NoticeAsync($"{line.Split(' ')[0]} failed", exception.Message, TranscriptSeverity.Error);
        }
    }

    private async Task SendAsync(string text)
    {
        await OnUi(() =>
        {
            _fault = null;
            Refresh();
        });
        var sent = await Thread.Actions.SubmitAsync(text);
        if (!await SucceededAsync(sent.Status, sent.ErrorMessage, "The message was not sent"))
            return;
        await TitleSessionAsync(text);
    }

    // An untitled session takes its title from the next message sent to it, once per session per app run.
    private async Task TitleSessionAsync(string text)
    {
        if (Thread.Target.SessionId is not { } sessionId || !_titledSessions.Add(sessionId))
            return;
        try
        {
            var session = await Services.Sessions.GetSessionAsync(sessionId);
            if (session is null || TitleOf(session) is not null)
                return;
            var title = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            title = title.Length <= 60 ? title : title[..57] + "...";
            if (await Thread.Actions.RenameSessionAsync(title) is not null)
                await ShowSessionTitleAsync(sessionId, title);
        }
        catch (Exception)
        {
            // A title is a convenience; sending the message already worked.
        }
    }

    private void OnEscape()
    {
        if (!Thread.Projection.Activity.IsBusy)
            return;
        _ = CancelAsync();

        async Task CancelAsync()
        {
            var cancelled = await Thread.Actions.CancelAsync();
            if (await SucceededAsync(cancelled.Status, cancelled.ErrorMessage, "Cancel failed"))
                await NoticeAsync("Cancelled", null, TranscriptSeverity.Warning);
        }
    }

    private bool OnShortcut(KeyEvent key)
    {
        // Shift+Tab moves focus between the prompt and the transcript (PageUp/PageDown scroll it).
        if (key.Key == KeyCode.Tab && key.Modifiers.HasFlag(KeyModifiers.Shift) && !Dialogs.HasOpenDialog)
            return App.Focus.MoveNext();
        return false;
    }

    // Feed failures repeat while the thread reconnects: the first of an outage becomes a notice, and the status line
    // follows Thread.Feed. Other failures stay on the status line until the next message.
    private void OnFaulted(AgentThreadFault fault)
    {
        if (fault.Kind == AgentThreadFaultKind.Feed)
        {
            if (_feedNoticeShown)
                return;
            _feedNoticeShown = true;
            Notice("Connection lost", fault.Exception.Message, TranscriptSeverity.Error);
            return;
        }

        _fault = fault.Kind == AgentThreadFaultKind.Request ? "a request failed" : "a handler failed";
        Notice($"{fault.Kind} fault", fault.Exception.Message, TranscriptSeverity.Error);
        Refresh();
    }

    private void OnFeedChanged(AgentThreadFeed feed)
    {
        if (feed == AgentThreadFeed.Live)
            _feedNoticeShown = false;
        Refresh();
    }

    // Called on the dispatcher whenever the thread, its requests or the model change.
    private void Refresh()
    {
        var target = Thread.Target;
        if (target.SessionId is { } sessionId && sessionId != _titleOfSession)
        {
            _titleOfSession = sessionId;
            _sessionTitle = null;
            _ = LoadSessionTitleAsync(sessionId);
        }

        var session = target.SessionId is null ? "new" : _sessionTitle ?? Short(target.SessionId);
        _header.Show(AgentId, _model.Model, session, target.ThreadId is { } thread ? Short(thread) : "draft");
        var problem = Thread.Feed switch
        {
            AgentThreadFeed.Reconnecting => "reconnecting…",
            AgentThreadFeed.Stopped => "the thread no longer exists",
            _ => _fault
        };
        _status.Show(Thread.Projection.Activity, Requests.Minimized.Count, problem, App.Theme);
    }

    private async Task LoadSessionTitleAsync(string sessionId)
    {
        var session = await Services.Sessions.GetSessionAsync(sessionId);
        if (session is not null && TitleOf(session) is { } title)
            await OnUi(() =>
            {
                if (_titleOfSession != sessionId)
                    return;
                _sessionTitle = title;
                Refresh();
            });
    }

    internal static string? TitleOf(SessionDto session)
        => session.Title is { Length: > 0 } title ? title : null;

    internal static string Short(string id) => id.Length <= 12 ? id : id[..8];
}
