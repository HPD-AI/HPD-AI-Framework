using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HPD.Agent.Middleware;
using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;
using HPDOS.ToolHarnesses.Middleware.Protocol.Generated;

namespace HPDOS.ToolHarnesses.Middleware;

internal sealed class LanguageServerProtocolClient : IAsyncDisposable
{
    private readonly string _serverId;
    private readonly string _root;
    private readonly LanguageServerLaunchDescriptor _launchDescriptor;
    private readonly LanguageServerOptions _options;
    private readonly IReadOnlyDictionary<string, object?> _workspaceConfiguration;
    private readonly IReadOnlyDictionary<string, object?> _clientCapabilityOverrides;
    private readonly RuntimeProcessExecutionBinding? _processExecution;
    private readonly RuntimeWorkspaceBinding? _workspace;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pendingRequests = new();
    private readonly ConcurrentDictionary<string, LanguageServerDiagnosticSet> _pushDiagnostics = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LanguageServerDiagnosticSet> _pullDiagnostics = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LanguageServerDynamicRegistration> _dynamicRegistrations = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private IProcessInvocationHandle? _environmentProcess;
    private Stream? _stdin;
    private EnvironmentProcessOutputStream? _stdout;
    private volatile string? _ended;
    private readonly LanguageServerWork _work = new();
    private bool _ready;
    // Its beginning says what failed; what follows is often a stack trace.
    private const int MaxTrouble = 500;
    private volatile string? _trouble;
    private string? _troubleToken;
    // What the server had published about a file before its last change.
    private readonly ConcurrentDictionary<string, LanguageServerDiagnosticSet> _beforeChange = new(StringComparer.Ordinal);
    // The files whose opening the server has not answered yet, and since when.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _opened = new(StringComparer.Ordinal);
    private Task? _readLoop;
    private int _nextRequestId;
    // Counts when the server wants to be asked again: it offers more kinds of diagnostics, or has new ones.
    private int _diagnosticAsks;
    private bool _shutdownStarted;

    public LanguageServerProtocolClient(
        string serverId,
        string root,
        LanguageServerLaunchDescriptor launchDescriptor,
        LanguageServerOptions options,
        LanguageServerInitialization? initialization = null,
        RuntimeProcessExecutionBinding? processExecution = null,
        RuntimeWorkspaceBinding? workspace = null)
    {
        _serverId = serverId;
        _root = root;
        _launchDescriptor = launchDescriptor;
        _options = options;
        _workspaceConfiguration = MergeConfiguration(
            options.WorkspaceConfiguration,
            initialization?.WorkspaceConfiguration);
        _clientCapabilityOverrides = initialization?.ClientCapabilities
            ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        _processExecution = processExecution;
        _workspace = workspace;
    }

    public LanguageServerClientCapabilities Capabilities { get; private set; } = new();

    public bool IsRunning => _environmentProcess is not null && _ended is null;

    /// <summary>Why the server is gone although nobody stopped it; null while it runs.</summary>
    public string? Ended => _ended;

    /// <summary>Why the server cannot check files, in its words; null when it told of nothing (<see cref="LanguageServerTraits.TellsWhenItCannotCheck"/>).</summary>
    public string? Trouble => _trouble;

    public IReadOnlyList<LanguageServerDiagnosticSet> CurrentDiagnostics
        => GetMergedCurrentDiagnostics();

    public IReadOnlyDictionary<string, LanguageServerDynamicRegistration> DynamicRegistrations => _dynamicRegistrations;

    public bool DiagnosticsRefreshRequested { get; private set; }

    internal void AcceptPublishedDiagnosticsForTesting(JsonNode? parameters)
        => HandleNotification("textDocument/publishDiagnostics", parameters);

    internal JsonObject RegisterCapabilityForTesting(JsonNode? parameters)
        => HandleRegisterCapability(parameters);

    internal JsonObject UnregisterCapabilityForTesting(JsonNode? parameters)
        => HandleUnregisterCapability(parameters);

    internal JsonObject CreateInitializeParametersForTesting()
        => CreateInitializeParameters();

    internal JsonArray HandleWorkspaceConfigurationForTesting(JsonNode? parameters)
        => HandleWorkspaceConfiguration(parameters);

    internal IReadOnlyList<LanguageServerDynamicRegistration> GetDiagnosticRegistrationsForTesting(
        bool requireWorkspaceDiagnostics)
        => GetDiagnosticRegistrations(requireWorkspaceDiagnostics);

    internal LanguageServerDiagnosticPullResult ParseDocumentDiagnosticReportForTesting(
        string path,
        string uri,
        JsonNode? result)
        => ParseDocumentDiagnosticReport(path, uri, result);

    internal JsonArray CreateDidChangeContentChangesForTesting(
        LanguageServerTextDocumentSyncKind changeKind,
        string text,
        string previousText)
        => new(CreateDidChangeContentChanges(changeKind, text, previousText)
            .Select(static change => JsonSerializer.SerializeToNode(
                change,
                LspJsonContext.Default.TextDocumentContentChangeEvent))
            .ToArray());

    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        if (_environmentProcess != null)
            return;
        if (_processExecution is null)
        {
            throw new InvalidOperationException(
                $"Language server '{_serverId}' requires an Environment process execution binding.");
        }
        await StartEnvironmentProcessAsync(cancellationToken)
            .ConfigureAwait(false);
        _readLoop = Task.Run(async () =>
        {
            try { await ReadLoopAsync(_disposeCts.Token).ConfigureAwait(false); }
            catch (Exception) when (_disposeCts.IsCancellationRequested) { }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or FormatException) { }
            await NoteEndAsync().ConfigureAwait(false);
        }, CancellationToken.None);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Nothing answers any more: whoever waits is told why.</summary>
    private async Task NoteEndAsync()
    {
        int? exitCode = null;
        if (!_disposeCts.IsCancellationRequested)
        {
            try { exitCode = (await _environmentProcess!.WaitAsync(_disposeCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)).ExitCode; }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException or IOException or InvalidOperationException or NotSupportedException) { }
        }
        _ended = WithErrors(exitCode is { } code ? $"It ended with exit code {code.ToString(CultureInfo.InvariantCulture)}." : "It ended.");
        foreach (var pending in _pendingRequests.Values)
            pending.TrySetException(new InvalidOperationException(_ended));
    }

    private string WithErrors(string text) => _stdout?.Errors is { Length: > 0 } errors ? $"{text} It said: {errors}" : text;

    private async ValueTask StartEnvironmentProcessAsync(
        CancellationToken cancellationToken)
    {
        RuntimeProcessExecutionBinding execution =
            _processExecution!;
        string workingDirectory =
            _launchDescriptor.WorkingDirectory ?? _root;
        if (_workspace is not null &&
            _workspace.Paths.TryFromExecutionPath(
                new EnvironmentExecutionPath(
                    workingDirectory)) is { } logical)
        {
            workingDirectory = _workspace.Paths
                .ToExecutionPath(logical)
                .Value;
        }
        var environment = _launchDescriptor.Environment.ToDictionary(
            pair => pair.Key,
            pair => (string?)pair.Value,
            StringComparer.Ordinal);
        if (!_launchDescriptor.Traits.HasFlag(LanguageServerTraits.KeepsPartsInCache))
            foreach (var (name, value) in await EnvironmentPrograms.VariablesAsync(execution, workingDirectory, cancellationToken).ConfigureAwait(false))
                environment.TryAdd(name, value);
        string[] arguments = [.. _launchDescriptor.Arguments];
        if (arguments.Any(static argument => argument.Contains("{temporary}", StringComparison.Ordinal)))
        {
            var folder = await EnvironmentPrograms.FindTemporaryFolderAsync(execution, workingDirectory, environment, cancellationToken).ConfigureAwait(false);
            arguments = [.. arguments.Where(argument => folder is not null || !argument.Contains("{temporary}", StringComparison.Ordinal))
                .Select(argument => argument.Replace("{temporary}", folder, StringComparison.Ordinal))];
        }
        IProcessInvocationHandle process =
            await execution.ProcessProvider.StartAsync(
                new ProcessInvocationSpec
                {
                    Target = execution.ExecutionTarget,
                    Role = ProcessRole.Sidecar,
                    Command = new ProcessCommandSpec
                    {
                        FileName = _launchDescriptor.FileName,
                        Arguments =
                            arguments,
                        WorkingDirectory = workingDirectory,
                        Environment = environment,
                    },
                    Io = new ProcessIoSpec
                    {
                        StandardInput = new ProcessInputSpec
                        {
                            Kind = ProcessInputKind.Stream,
                        },
                        StandardOutput = new ProcessOutputSpec
                        {
                            Capture = false,
                            Stream = true,
                        },
                        StandardError = new ProcessOutputSpec
                        {
                            Capture = false,
                            Stream = true,
                        },
                        MergeStandardError = false,
                    },
                    Policy = new ProcessInvocationPolicy
                    {
                        AllowBackground = true,
                        StopProcessTree = true,
                        StopOnRunCancellation = false,
                    },
                    Isolation = execution.Isolation,
                    PersistResource = false,
                    ObservationRetention =
                        ObservationRetentionPolicy.None,
                },
                cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        _environmentProcess = process;
        _stdin = new EnvironmentProcessInputStream(process);
        _stdout = new EnvironmentProcessOutputStream(process);
    }

    public async ValueTask DidOpenAsync(LanguageServerDocumentOpenRequest request, CancellationToken cancellationToken)
    {
        if (!Capabilities.OpenClose)
            return;

        _opened[request.Uri] = DateTimeOffset.UtcNow;
        await SendNotificationAsync(
            LanguageProtocolDescriptors.DidOpenTextDocumentNotification.Method,
            JsonSerializer.SerializeToNode(new DidOpenTextDocumentParams
            {
                TextDocument = new TextDocumentItem
                {
                    Uri = request.Uri,
                    LanguageId = new LanguageKind(request.LanguageId),
                    Version = request.Version,
                    Text = request.Text
                }
            }, LspJsonContext.Default.DidOpenTextDocumentParams),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DidChangeAsync(
        LanguageServerDocumentChangeRequest request,
        string previousText,
        CancellationToken cancellationToken)
    {
        if (Capabilities.Change == LanguageServerTextDocumentSyncKind.None)
            return;

        // Some servers lose a change that comes while they still read the project. What they say about the opened file shows that they are done.
        while (!Capabilities.DocumentDiagnostics && _opened.TryGetValue(request.Uri, out var opened) && DateTimeOffset.UtcNow - opened < FirstAnswerLimit)
            await Task.Delay(LookAfter, cancellationToken).ConfigureAwait(false);
        _opened.TryRemove(request.Uri, out _);
        if (_pushDiagnostics.TryGetValue(request.Uri, out var known))
            _beforeChange[request.Uri] = known;

        await SendNotificationAsync(
            LanguageProtocolDescriptors.DidChangeTextDocumentNotification.Method,
            JsonSerializer.SerializeToNode(new DidChangeTextDocumentParams
            {
                TextDocument = new VersionedTextDocumentIdentifier
                {
                    Uri = request.Uri,
                    Version = request.Version
                },
                ContentChanges = CreateDidChangeContentChanges(Capabilities.Change, request.Text, previousText)
            }, LspJsonContext.Default.DidChangeTextDocumentParams),
            cancellationToken).ConfigureAwait(false);
        if (_launchDescriptor.Traits.HasFlag(LanguageServerTraits.AppliesChangesLate))
            await WaitUntilAppliedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The protocol has every server refuse a request it does not know that begins with "$/". It does so after what it got before.</summary>
    private async Task WaitUntilAppliedAsync(CancellationToken cancellationToken)
    {
        try { await SendRequestAsync("$/applied", null, ApplyLimit, cancellationToken).ConfigureAwait(false); }
        catch (LanguageServerRefusedException) { }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    private static List<TextDocumentContentChangeEvent> CreateDidChangeContentChanges(
        LanguageServerTextDocumentSyncKind changeKind,
        string text,
        string previousText)
    {
        var contentChanges = new List<TextDocumentContentChangeEvent>();
        if (changeKind == LanguageServerTextDocumentSyncKind.Incremental)
        {
            var end = GetEndPosition(previousText);
            contentChanges.Add(new TextDocumentContentChangeEvent(ToJsonElement(new JsonObject
            {
                ["range"] = new JsonObject
                {
                    ["start"] = new JsonObject
                    {
                        ["line"] = 0,
                        ["character"] = 0
                    },
                    ["end"] = new JsonObject
                    {
                        ["line"] = end.Line,
                        ["character"] = end.Character
                    }
                },
                ["text"] = text
            })));
            return contentChanges;
        }

        contentChanges.Add(new TextDocumentContentChangeEvent(ToJsonElement(new JsonObject
        {
            ["text"] = text
        })));
        return contentChanges;
    }

    private static JsonElement ToJsonElement(JsonNode node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            node.WriteTo(writer);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static (int Line, int Character) GetEndPosition(string text)
    {
        var line = 0;
        var character = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var current = text[index];
            if (current == '\r')
            {
                line++;
                character = 0;
                if (index + 1 < text.Length && text[index + 1] == '\n')
                    index++;
                continue;
            }

            if (current == '\n')
            {
                line++;
                character = 0;
                continue;
            }

            character++;
        }

        return (line, character);
    }

    /// <summary>See <see cref="LanguageServerTraits.WantsOnlyTheText"/>.</summary>
    public bool WantsOnlyTheText => _launchDescriptor.Traits.HasFlag(LanguageServerTraits.WantsOnlyTheText);

    public async ValueTask DidSaveAsync(LanguageServerDocumentSaveRequest request, CancellationToken cancellationToken)
    {
        if (!Capabilities.Save || WantsOnlyTheText)
            return;

        var parameters = new DidSaveTextDocumentParams
        {
            TextDocument = new TextDocumentIdentifier { Uri = request.Uri },
            Text = Capabilities.IncludeTextOnSave ? request.Text : null
        };
        await SendNotificationAsync(
            LanguageProtocolDescriptors.DidSaveTextDocumentNotification.Method,
            JsonSerializer.SerializeToNode(parameters, LspJsonContext.Default.DidSaveTextDocumentParams),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DidCloseAsync(LanguageServerDocumentCloseRequest request, CancellationToken cancellationToken)
    {
        if (!Capabilities.OpenClose)
            return;

        await SendNotificationAsync(
            LanguageProtocolDescriptors.DidCloseTextDocumentNotification.Method,
            JsonSerializer.SerializeToNode(new DidCloseTextDocumentParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = request.Uri }
            }, LspJsonContext.Default.DidCloseTextDocumentParams),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DidChangeWatchedFilesAsync(
        LanguageServerWatchedFileChangeRequest request,
        CancellationToken cancellationToken)
    {
        // A server that said which files it wants to hear of may take any other for one of those, and read the project again.
        var watches = _dynamicRegistrations.Values.Where(static registration => registration.Watchers is not null).ToArray();
        if (watches.Length > 0 && !watches.Any(registration => Watches(registration.Watchers!, request)))
            return;

        await SendNotificationAsync(
            LanguageProtocolDescriptors.DidChangeWatchedFilesNotification.Method,
            JsonSerializer.SerializeToNode(new DidChangeWatchedFilesParams
            {
                Changes = [new FileEvent { Uri = request.Uri, Type = (uint)request.Kind }]
            }, LspJsonContext.Default.DidChangeWatchedFilesParams),
            cancellationToken).ConfigureAwait(false);
    }

    internal static bool Watches(JsonArray watchers, LanguageServerWatchedFileChangeRequest request)
    {
        var path = LocalPath(new Uri(request.Uri));
        return watchers.Any(watcher =>
            ((watcher?["kind"]?.GetValue<int>() ?? 7) & 1 << (int)request.Kind - 1) != 0 &&
            watcher?["globPattern"] switch
            {
                JsonValue glob => Matches(path, "(^|/)", glob.GetValue<string>()),
                JsonObject relative when relative["pattern"]?.GetValue<string>() is { } pattern => MatchesIn(relative["baseUri"], path, pattern),
                _ => false,
            });
    }

    /// <summary>Whether a file matches a pattern for one folder, which is a URI or a folder of the workspace.</summary>
    private static bool MatchesIn(JsonNode? folder, string path, string pattern)
    {
        if (!Uri.TryCreate((folder is JsonObject workspace ? workspace["uri"] : folder)?.GetValue<string>(), UriKind.Absolute, out var uri))
            return true; // As for a pattern that is none.
        var start = LocalPath(uri).TrimEnd('/') + "/";
        return path.StartsWith(start, StringComparison.OrdinalIgnoreCase) && Matches(path[start.Length..], "^", pattern);
    }

    // Some servers write a drive as /c%3A/, others as /C:/.
    private static string LocalPath(Uri uri) => "/" + Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');

    private static bool Matches(string path, string start, string glob)
    {
        try { return Regex.IsMatch(path, start + GlobExpression(glob.Replace('\\', '/')), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking); }
        catch (ArgumentException) { return true; } // A pattern that is none: better told once too often than never.
    }

    /// <summary>A pattern of the protocol as an expression for the end of a path: <c>**</c>, <c>*</c>, <c>?</c>, <c>{a,b}</c> and <c>[a-z]</c>.</summary>
    private static string GlobExpression(string glob)
    {
        var choices = 0;
        return Regex.Replace(glob.TrimStart('/'), @"\*\*/|\*\*|\*|\?|\{|\}|,|\[!|\[|\]|[^*?{},\[\]]+", part => part.Value switch
        {
            "**/" => "(.*/)?",
            "**" => ".*",
            "*" => "[^/]*",
            "?" => "[^/]",
            "{" when ++choices > 0 => "(",
            "}" when choices-- > 0 => ")",
            "," when choices > 0 => "|",
            "[!" => "[^",
            "[" or "]" => part.Value,
            var text => Regex.Escape(text),
        }) + "$";
    }

    public async ValueTask<IReadOnlyList<LanguageServerDiagnosticSet>> PullDiagnosticsAsync(
        LanguageServerDiagnosticRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Mode == LanguageServerDiagnosticMode.None)
            return GetCurrentDiagnosticsForPath(request.Path);

        var started = DateTimeOffset.UtcNow;
        var asksChanged = -1;
        var askAgainAt = DateTimeOffset.MaxValue;
        var askedAt = started;
        var answeredAt = started;
        var askedForItsOwnWork = false;
        DateTimeOffset? pushedAt = null;
        var pulled = false;
        var unanswered = false;
        while (true)
        {
            var now = DateTimeOffset.UtcNow;
            // What it answered while it still read the project is not its last word. But for some every question is a piece of work: one that began
            // between a question and its answer is a reason to ask again only once.
            var done = _work.Done.Where(work => work.Ended > askedAt).ToArray();
            var other = done.Any(work => work.Began <= askedAt || work.Began > answeredAt);
            var worked = done.Length > 0 && (other || !askedForItsOwnWork) && !IsWorking(request, pulled);
            askedForItsOwnWork |= worked && !other;
            if (Volatile.Read(ref _diagnosticAsks) is var changed && changed != asksChanged || now >= askAgainAt || worked)
            {
                asksChanged = changed;
                askedAt = now;
                var pull = request.Mode == LanguageServerDiagnosticMode.Workspace
                    ? await RequestWorkspaceDiagnosticsAsync(request, cancellationToken).ConfigureAwait(false)
                    : await RequestDocumentDiagnosticsAsync(request, cancellationToken).ConfigureAwait(false);
                pulled |= pull.MatchedRequestedDocument;
                unanswered = pull.Refused;
                now = answeredAt = DateTimeOffset.UtcNow;
                // A server that is still busy with the last change refuses, and is asked again.
                askAgainAt = pull.Refused ? now + AskAgainAfter : DateTimeOffset.MaxValue;
            }

            var pushed = GetFreshPushDiagnostics(request).Length > 0;
            if (pushed)
                pushedAt ??= now;
            var answered = pulled || pushed;
            // What it found while it still works is worth fixing at once; that it found nothing is not worth much yet.
            var working = IsWorking(request, answered);
            var workEnded = _work.Done is [.., var last] ? last.Ended : DateTimeOffset.MinValue;
            var quiet = Quiet(request, pulled, pushedAt);
            if (answered && (!working && !unanswered || HasErrors(request)) && now - Later(workEnded, pulled ? request.StartedAt : pushedAt ?? now) >= quiet)
            {
                _ready |= !working;
                return Answers(request);
            }

            // After its work it has the time again to say what it found, but not without end when it always begins anew.
            var workLimit = _ready ? WorkLimit : FirstWorkLimit;
            var since = working ? started : Later(started, workEnded);
            // The first question may make it read all of its own modules, which takes long in a folder that a container only has mounted.
            var patience = (PausesNow || !_ready && unanswered) && request.Timeout < LongFirstPause ? LongFirstPause : request.Timeout;
            if (now - since >= (working ? workLimit : patience) || now - started >= workLimit + patience)
            {
                _ready |= working || unanswered;
                if (working)
                    _work.Clear(); // It comes back when the server says more about it. What never ends delays no later edit.
                return answered && !working && !unanswered && quiet != TimeSpan.MaxValue ? Answers(request) : Unfinished(request, pulled);
            }
            await Task.Delay(LookAfter, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the server says that it works on something this file has to wait for. Until it was ready once, that is all it does, such as reading
    /// the project. Later only what it began after the change matters to a file it answered for: some read a big project for minutes.
    /// </summary>
    private bool IsWorking(LanguageServerDiagnosticRequest request, bool answered) =>
        _work.Open.Any(began => !_ready || !answered || began >= request.StartedAt);

    /// <summary>How long the server has to be quiet before what it said counts as its last word on this version of the file.</summary>
    private TimeSpan Quiet(LanguageServerDiagnosticRequest request, bool pulled, DateTimeOffset? pushedAt) =>
        !pulled && LastSaysTheSameAsBefore(request) is { } last && OldAnswerQuiet(last, last.ReceivedAt - pushedAt >= request.Debounce) is { } quiet ? quiet
        : HasErrors(request) ? request.Debounce
        : PausesNow ? LongFirstQuiet
        : !_ready ? FirstQuiet
        : pulled || Finds(request) ? request.Debounce
        : NothingFoundQuiet;

    /// <summary>
    /// How long what is the same as before the change is waited for. A server that is known to repeat it first is waited for until it said it twice.
    /// </summary>
    private TimeSpan? OldAnswerQuiet(LanguageServerDiagnosticSet last, bool twice) =>
        _launchDescriptor.Traits.HasFlag(LanguageServerTraits.RepeatsOldDiagnostics) ? twice ? null : TimeSpan.MaxValue
        : last.Diagnostics.Count > 0 ? OldErrorsQuiet
        : null;

    private bool PausesNow => !_ready && _launchDescriptor.Traits.HasFlag(LanguageServerTraits.PausesWhileItLoads);

    private static DateTimeOffset Later(DateTimeOffset one, DateTimeOffset other) => one > other ? one : other;

    /// <summary>
    /// What the server published last, when that is what it had found before the change. It may have sent it before it saw the change, and some send it
    /// again as an answer for the new version, with the truth right after it.
    /// </summary>
    private LanguageServerDiagnosticSet? LastSaysTheSameAsBefore(LanguageServerDiagnosticRequest request) =>
        _beforeChange.TryGetValue(request.Uri, out var before) && _pushDiagnostics.TryGetValue(request.Uri, out var last) &&
        Keys(last).SequenceEqual(Keys(before)) ? last : null;

    private IEnumerable<string> Keys(LanguageServerDiagnosticSet set) => set.Diagnostics.Select(diagnostic => CreateDiagnosticKey(_serverId, set.Path, diagnostic));

    private bool Finds(LanguageServerDiagnosticRequest request) => Answers(request).Any(static set => set.Diagnostics.Count > 0);

    private bool HasErrors(LanguageServerDiagnosticRequest request) =>
        Answers(request).Any(static set => set.Diagnostics.Any(static diagnostic => diagnostic.Severity == LanguageServerDiagnosticSeverity.Error));

    private static readonly TimeSpan LookAfter = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan FirstWorkLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WorkLimit = TimeSpan.FromSeconds(20);
    // While a server reads the project, one piece of work often follows the last after a moment.
    private static readonly TimeSpan FirstQuiet = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LongFirstQuiet = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongFirstPause = TimeSpan.FromSeconds(15);
    // Some publish what they find in steps, the syntax before the types, so nothing found may not be the last word.
    private static readonly TimeSpan NothingFoundQuiet = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OldErrorsQuiet = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ApplyLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FirstAnswerLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AskAgainAfter = TimeSpan.FromMilliseconds(250);

    /// <summary>What the server said about this version of the file. What it published about an earlier one is not given.</summary>
    private IReadOnlyList<LanguageServerDiagnosticSet> Answers(LanguageServerDiagnosticRequest request) =>
        [.. GetCurrentDiagnosticsForPath(request.Path).Where(set => set.Source != LanguageServerDiagnosticSource.Publish || IsFreshDiagnosticSet(set, request))];

    private IReadOnlyList<LanguageServerDiagnosticSet> Unfinished(LanguageServerDiagnosticRequest request, bool pulled) =>
        [
            .. Answers(request).Where(set => pulled || set.Source == LanguageServerDiagnosticSource.Publish),
            new LanguageServerDiagnosticSet
            {
                Path = request.Path,
                ServerId = _serverId,
                Source = LanguageServerDiagnosticSource.Publish,
                Version = request.DocumentVersion,
                ReceivedAt = DateTimeOffset.UtcNow,
                Partial = true
            },
        ];

    public async ValueTask DisposeAsync()
    {
        if (_shutdownStarted)
            return;

        _shutdownStarted = true;
        try
        {
            if (IsRunning)
            {
                using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await SendRequestAsync(LanguageProtocolDescriptors.ShutdownRequest.Method, null, TimeSpan.FromSeconds(2), shutdownCts.Token).ConfigureAwait(false);
                await SendNotificationAsync(LanguageProtocolDescriptors.ExitNotification.Method, null, shutdownCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            _disposeCts.Cancel();
            try
            {
                if (_environmentProcess is not null)
                {
                    await _environmentProcess.StopAsync(
                        new ProcessStopRequest(
                            StopKind.GracefulThenKill,
                            "language server disposal",
                            TimeSpan.FromSeconds(2)))
                        .ConfigureAwait(false);
                }
            }
            catch
            {
            }

            if (_readLoop is not null)
            {
                try { await _readLoop.ConfigureAwait(false); }
                catch { }
            }

            if (_environmentProcess is not null)
            {
                await _environmentProcess.DisposeAsync()
                    .ConfigureAwait(false);
                _environmentProcess = null;
            }
            _stdin?.Dispose();
            _stdout?.Dispose();
            _disposeCts.Dispose();
            _sendLock.Dispose();
        }
    }

    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(45);

    private async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        var parameters = CreateInitializeParameters();
        JsonNode? result;
        try
        {
            result = await SendRequestAsync(
                LanguageProtocolDescriptors.InitializeRequest.Method,
                parameters,
                StartLimit,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(WithErrors($"It did not answer within {StartLimit.TotalSeconds:0} seconds of its start."));
        }

        Capabilities = ParseServerCapabilities(result);
        await SendNotificationAsync(LanguageProtocolDescriptors.InitializedNotification.Method, new JsonObject(), cancellationToken).ConfigureAwait(false);
    }

    private JsonObject CreateInitializeParameters()
    {
        var initializationOptions = new JsonObject();
        foreach (var pair in _launchDescriptor.InitializationOptions)
            initializationOptions[pair.Key] = ToJsonNode(pair.Value);

        foreach (var pair in _workspaceConfiguration)
        {
            if (!initializationOptions.ContainsKey(pair.Key))
                initializationOptions[pair.Key] = ToJsonNode(pair.Value);
        }

        var workspaceFolders = new JsonArray();
        workspaceFolders.Add((JsonNode)new JsonObject
        {
            ["uri"] = ExecutionPaths.ToUri(_root),
            ["name"] = Path.GetFileName(_root)
        });

        return new JsonObject
        {
            // Servers watch this process and end when they do not see it, which in a sandbox they never do. The environment ends them.
            ["processId"] = null,
            ["rootUri"] = ExecutionPaths.ToUri(_root),
            ["workspaceFolders"] = workspaceFolders,
            ["capabilities"] = CreateClientCapabilities(),
            ["initializationOptions"] = initializationOptions
        };
    }

    private JsonObject CreateClientCapabilities()
    {
        var capabilities = new JsonObject
        {
            ["general"] = new JsonObject
            {
                ["positionEncodings"] = new JsonArray("utf-16")
            },
            ["window"] = new JsonObject
            {
                ["workDoneProgress"] = true
            },
            ["textDocument"] = new JsonObject
            {
                ["synchronization"] = new JsonObject
                {
                    ["didSave"] = true
                },
                ["publishDiagnostics"] = new JsonObject
                {
                    ["relatedInformation"] = true,
                    ["versionSupport"] = true
                },
                ["diagnostic"] = new JsonObject
                {
                    ["dynamicRegistration"] = true,
                    ["relatedDocumentSupport"] = true
                }
            },
            ["workspace"] = new JsonObject
            {
                ["configuration"] = true,
                ["workspaceFolders"] = true,
                ["didChangeWatchedFiles"] = new JsonObject
                {
                    ["dynamicRegistration"] = true
                },
                ["diagnostics"] = new JsonObject
                {
                    ["refreshSupport"] = true
                }
            }
        };

        MergeInto(capabilities, _clientCapabilityOverrides);
        return capabilities;
    }

    private async Task<JsonNode?> SendRequestAsync(
        string method,
        JsonNode? parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (_shutdownStarted && method != "shutdown")
            throw new InvalidOperationException("Language server client is shutting down.");

        var id = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = tcs;
        if (_ended is { } ended)
            tcs.TrySetException(new InvalidOperationException(ended));

        await SendMessageAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters
            },
            cancellationToken).ConfigureAwait(false);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        await using (linked.Token.Register(() => tcs.TrySetCanceled(linked.Token)))
        {
            try
            {
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                _pendingRequests.TryRemove(id, out _);
            }
        }
    }

    private ValueTask SendNotificationAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        if (_shutdownStarted && method != "exit")
            return ValueTask.CompletedTask;

        return SendMessageAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = parameters
            },
            cancellationToken);
    }

    private async ValueTask SendMessageAsync(JsonObject message, CancellationToken cancellationToken)
    {
        if (_stdin is null)
            throw new InvalidOperationException("Language server process is not started.");

        var payload = Encoding.UTF8.GetBytes(message.ToJsonString());
        var header = Encoding.ASCII.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"Content-Length: {payload.Length}\r\n\r\n"));

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stdin.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await _stdin.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        if (_stdout is null)
            return;

        while (!cancellationToken.IsCancellationRequested)
        {
            var message = await ReadMessageAsync(_stdout, cancellationToken).ConfigureAwait(false);
            if (message is null)
                return;

            HandleMessage(message);
        }
    }

    private async Task<JsonObject?> ReadMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var contentLength = 0;
        while (true)
        {
            var line = await ReadAsciiLineAsync(stream, cancellationToken).ConfigureAwait(false);
            if (line is null)
                return null;

            if (line.Length == 0)
                break;

            const string contentLengthHeader = "Content-Length:";
            if (line.StartsWith(contentLengthHeader, StringComparison.OrdinalIgnoreCase))
            {
                var value = line.Substring(contentLengthHeader.Length).Trim();
                int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength);
            }
        }

        if (contentLength <= 0)
            return null;

        var buffer = new byte[contentLength];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return null;

            offset += read;
        }

        return JsonNode.Parse(buffer)?.AsObject();
    }

    private static async Task<string?> ReadAsciiLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var buffer = new byte[1];
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());

            if (buffer[0] == (byte)'\n')
            {
                if (bytes.Count > 0 && bytes[^1] == (byte)'\r')
                    bytes.RemoveAt(bytes.Count - 1);

                return Encoding.ASCII.GetString(bytes.ToArray());
            }

            bytes.Add(buffer[0]);
        }
    }

    private void HandleMessage(JsonObject message)
    {
        if (message.TryGetPropertyValue("id", out var idNode) &&
            message.TryGetPropertyValue("method", out var requestMethodNode) &&
            requestMethodNode is not null)
        {
            _ = HandleServerRequestAsync(idNode, requestMethodNode.GetValue<string>(), message["params"]);
            return;
        }

        if (message.TryGetPropertyValue("id", out idNode) &&
            idNode is not null &&
            _pendingRequests.TryRemove(idNode.GetValue<int>(), out var pending))
        {
            if (message.TryGetPropertyValue("error", out var errorNode) && errorNode is not null)
                pending.TrySetException(new LanguageServerRefusedException(errorNode["message"]?.ToString() ?? errorNode.ToJsonString()));
            else
                pending.TrySetResult(message["result"]);

            return;
        }

        if (message.TryGetPropertyValue("method", out var methodNode) && methodNode is not null)
            HandleNotification(methodNode.GetValue<string>(), message["params"]);
    }

    private async Task HandleServerRequestAsync(JsonNode? idNode, string method, JsonNode? parameters)
    {
        var workspaceFolders = new JsonArray();
        workspaceFolders.Add((JsonNode)new JsonObject
        {
            ["uri"] = ExecutionPaths.ToUri(_root),
            ["name"] = Path.GetFileName(_root)
        });

        JsonNode? result = method switch
        {
            var value when value == LanguageProtocolDescriptors.ConfigurationRequest.Method => HandleWorkspaceConfiguration(parameters),
            var value when value == LanguageProtocolDescriptors.WorkspaceFoldersRequest.Method => workspaceFolders,
            var value when value == LanguageProtocolDescriptors.RegistrationRequest.Method => HandleRegisterCapability(parameters),
            var value when value == LanguageProtocolDescriptors.UnregistrationRequest.Method => HandleUnregisterCapability(parameters),
            var value when value == LanguageProtocolDescriptors.DiagnosticRefreshRequest.Method => HandleDiagnosticRefresh(),
            "window/workDoneProgress/create" => HandleAnnouncedWork(parameters),
            _ => null
        };

        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone()
        };

        if (result is null && method is not ("workspace/configuration" or "workspace/workspaceFolders" or "client/registerCapability" or "client/unregisterCapability" or "workspace/diagnostic/refresh" or "window/workDoneProgress/create"))
        {
            response["error"] = new JsonObject
            {
                ["code"] = -32601,
                ["message"] = $"Unsupported request method '{method}'."
            };
        }
        else
        {
            response["result"] = result as JsonArray; // Null for all that asks for nothing. Strict servers end over anything else.
        }

        try
        {
            await SendMessageAsync(response, _disposeCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private JsonArray HandleWorkspaceConfiguration(JsonNode? parameters)
    {
        var result = new JsonArray();
        var items = parameters?["items"]?.AsArray();
        if (items is null)
            return result;

        foreach (var item in items)
        {
            var section = item?["section"]?.GetValue<string>();
            if (section is not null && _workspaceConfiguration.TryGetValue(section, out var value))
                result.Add(ToJsonNode(value));
            else
                result.Add(null);
        }

        return result;
    }

    private JsonObject HandleRegisterCapability(JsonNode? parameters)
    {
        var registrations = parameters?["registrations"]?.AsArray();
        if (registrations is null)
            return new JsonObject();

        var changed = false;
        foreach (var registration in registrations)
        {
            var id = registration?["id"]?.GetValue<string>();
            var method = registration?["method"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(method))
                continue;

            var options = registration?["registerOptions"];
            _dynamicRegistrations[id] = new LanguageServerDynamicRegistration
            {
                Id = id,
                Method = method,
                Identifier = options?["identifier"]?.GetValue<string>(),
                WorkspaceDiagnostics = options?["workspaceDiagnostics"]?.GetValue<bool?>() ?? false,
                Watchers = method == LanguageProtocolDescriptors.DidChangeWatchedFilesNotification.Method ? options?["watchers"]?.DeepClone() as JsonArray : null
            };

            if (method == "textDocument/diagnostic")
                changed = true;
        }

        if (changed)
            Interlocked.Increment(ref _diagnosticAsks);

        return new JsonObject();
    }

    private JsonObject HandleUnregisterCapability(JsonNode? parameters)
    {
        var unregisterations = parameters?["unregisterations"]?.AsArray();
        if (unregisterations is null)
            unregisterations = parameters?["unregistrations"]?.AsArray();
        if (unregisterations is null)
            return new JsonObject();

        var changed = false;
        foreach (var registration in unregisterations)
        {
            var id = registration?["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(id) &&
                _dynamicRegistrations.TryRemove(id, out var removed) &&
                removed.Method == "textDocument/diagnostic")
            {
                changed = true;
            }
        }

        if (changed)
            Interlocked.Increment(ref _diagnosticAsks);

        return new JsonObject();
    }

    private JsonObject HandleDiagnosticRefresh()
    {
        DiagnosticsRefreshRequested = true;
        Interlocked.Increment(ref _diagnosticAsks);
        return new JsonObject();
    }

    private static JsonNode? ToJsonNode(object? value)
        => value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            JsonElement element => JsonNode.Parse(element.GetRawText()),
            string text => JsonValue.Create(text),
            bool boolean => JsonValue.Create(boolean),
            int number => JsonValue.Create(number),
            long number => JsonValue.Create(number),
            double number => JsonValue.Create(number),
            float number => JsonValue.Create(number),
            decimal number => JsonValue.Create(number),
            IReadOnlyDictionary<string, object?> dictionary => DictionaryToJsonObject(dictionary),
            IEnumerable<object?> values => EnumerableToJsonArray(values),
            _ => JsonValue.Create(value.ToString())
        };

    private static JsonObject DictionaryToJsonObject(IReadOnlyDictionary<string, object?> dictionary)
    {
        var result = new JsonObject();
        foreach (var pair in dictionary)
            result[pair.Key] = ToJsonNode(pair.Value);

        return result;
    }

    private static JsonArray EnumerableToJsonArray(IEnumerable<object?> values)
    {
        var result = new JsonArray();
        foreach (var value in values)
            result.Add(ToJsonNode(value));

        return result;
    }

    private JsonNode? HandleAnnouncedWork(JsonNode? parameters)
    {
        if (parameters?["token"]?.ToJsonString() is { } token)
            _work.Announce(token);
        return null;
    }

    private void HandleProgress(JsonNode? parameters)
    {
        if (parameters?["token"]?.ToJsonString() is not { } token || parameters["value"] is not JsonObject value)
            return;
        if (_launchDescriptor.Traits.HasFlag(LanguageServerTraits.ShowsTroubleAsWork))
        {
            if (value["title"]?.ToString().StartsWith("Error", StringComparison.Ordinal) == true)
                _troubleToken = token;
            if (token == _troubleToken)
            {
                _trouble = value["kind"]?.ToString() == "end" ? null : Shortened(value["message"]?.ToString()) ?? _trouble ?? Shortened(value["title"]?.ToString());
                return;
            }
        }
        switch (value["kind"]?.ToString())
        {
            case "begin":
                _work.Begin(token);
                break;
            case "report":
                _work.Report(token);
                break;
            case "end":
                _work.End(token);
                break;
        }
    }

    private void HandleBuild(string method, JsonNode? parameters)
    {
        const string Build = "build";
        if (method == LanguageProtocolDescriptors.LogMessageNotification.Method &&
            parameters?["message"]?.ToString().StartsWith("Starting build", StringComparison.Ordinal) == true)
            _work.Begin(Build);
        else if (method == "telemetry/event" && parameters?["name"]?.ToString() is "build" or "build_error")
        {
            // A build that did not take place, for example without the project's packages, leaves every file without errors.
            _trouble = Shortened(parameters["properties"]?["elixir_ls.build_error"]?.ToString());
            _work.End(Build);
        }
    }

    private static string? Shortened(string? trouble) =>
        trouble?.Trim() is not { Length: > 0 } text ? null : text.Length <= MaxTrouble ? text : text[..MaxTrouble] + "...";

    private void HandleNotification(string method, JsonNode? parameters)
    {
        if (method == "$/progress")
        {
            HandleProgress(parameters);
            return;
        }
        if ((method == LanguageProtocolDescriptors.LogMessageNotification.Method && _launchDescriptor.Traits.HasFlag(LanguageServerTraits.TellsWhenItCannotCheck) ||
             method == LanguageProtocolDescriptors.ShowMessageNotification.Method &&
             (_launchDescriptor.Traits & (LanguageServerTraits.TellsWhenItCannotCheck | LanguageServerTraits.ShowsTroubleAsWork)) != 0) &&
            parameters?["type"]?.GetValue<int>() == 1 /* an error */ &&
            Shortened(parameters["message"]?.ToString()) is { } trouble)
        {
            _trouble = trouble;
            return;
        }
        if (_launchDescriptor.Traits.HasFlag(LanguageServerTraits.TellsOfItsBuilds))
            HandleBuild(method, parameters);
        if (method != LanguageProtocolDescriptors.PublishDiagnosticsNotification.Method)
            return;

        var uri = parameters?["uri"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(uri))
            return;

        var path = ExecutionPaths.FromUri(uri);
        if (path is null)
            return;
        uri = ExecutionPaths.ToUri(path); // as the harness writes it

        _opened.TryRemove(uri, out _);
        var version = parameters?["version"]?.GetValue<int?>();
        var diagnostics = ParseDiagnostics(parameters?["diagnostics"]?.AsArray());
        if (version is not null &&
            _pushDiagnostics.TryGetValue(uri, out var existing) &&
            existing.Version is not null &&
            existing.Version > version)
        {
            return;
        }

        _pushDiagnostics[uri] = new LanguageServerDiagnosticSet
        {
            Path = path,
            ServerId = _serverId,
            Source = LanguageServerDiagnosticSource.Publish,
            Version = version,
            Diagnostics = diagnostics,
            ReceivedAt = DateTimeOffset.UtcNow
        };
    }

    private LanguageServerDiagnosticSet[] GetFreshPushDiagnostics(LanguageServerDiagnosticRequest request)
        => _pushDiagnostics.Values
                .Where(set => IsFreshDiagnosticSet(set, request))
                .ToArray();

    private static bool IsFreshDiagnosticSet(
        LanguageServerDiagnosticSet set,
        LanguageServerDiagnosticRequest request)
    {
        if (!string.Equals(set.Path, request.Path, StringComparison.Ordinal))
            return false;

        if (set.Version is not null)
            return set.Version == request.DocumentVersion;

        return set.ReceivedAt >= request.StartedAt;
    }

    private IReadOnlyList<LanguageServerDiagnosticSet> GetCurrentDiagnosticsForPath(string path)
        => CurrentDiagnostics
            .Where(set => string.Equals(set.Path, path, StringComparison.Ordinal))
            .ToArray();

    private IReadOnlyList<LanguageServerDiagnosticSet> GetMergedCurrentDiagnostics()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<LanguageServerDiagnosticSet>();

        foreach (var set in _pushDiagnostics.Values.Concat(_pullDiagnostics.Values))
        {
            var diagnostics = new List<LanguageServerDiagnostic>();
            foreach (var diagnostic in set.Diagnostics)
            {
                var key = CreateDiagnosticKey(set.ServerId, set.Path, diagnostic);
                if (seen.Add(key))
                    diagnostics.Add(diagnostic);
            }

            result.Add(set with { Diagnostics = diagnostics });
        }

        return result;
    }

    private LanguageServerDynamicRegistration[] GetDiagnosticRegistrations(bool requireWorkspaceDiagnostics)
        => _dynamicRegistrations.Values
            .Where(registration =>
                registration.Method == "textDocument/diagnostic" &&
                (!requireWorkspaceDiagnostics || registration.WorkspaceDiagnostics))
            .ToArray();

    private static string CreateDiagnosticKey(
        string serverId,
        string path,
        LanguageServerDiagnostic diagnostic)
        => string.Join(
            '\u001f',
            serverId,
            path,
            ((int)diagnostic.Severity).ToString(CultureInfo.InvariantCulture),
            diagnostic.Line.ToString(CultureInfo.InvariantCulture),
            diagnostic.Character.ToString(CultureInfo.InvariantCulture),
            diagnostic.Code ?? string.Empty,
            diagnostic.Message);

    private static async ValueTask<LanguageServerDiagnosticPullResult> MergePullResultsAsync(
        string requestedPath,
        IReadOnlyList<Task<LanguageServerDiagnosticPullResult>> tasks)
    {
        if (tasks.Count == 0)
            return LanguageServerDiagnosticPullResult.NotHandled;

        var sets = new List<LanguageServerDiagnosticSet>();
        var handled = false;
        var refused = false;
        var matched = false;
        foreach (var task in tasks)
        {
            var result = await task.ConfigureAwait(false);
            handled |= result.Handled;
            refused |= result.Refused;
            matched |= result.MatchedRequestedDocument;
            sets.AddRange(result.Sets);
        }

        return new LanguageServerDiagnosticPullResult
        {
            Handled = handled,
            Refused = refused,
            MatchedRequestedDocument = matched ||
                sets.Any(set => string.Equals(set.Path, requestedPath, StringComparison.Ordinal)),
            Sets = sets
        };
    }

    private async ValueTask<LanguageServerDiagnosticPullResult> RequestDocumentDiagnosticsAsync(
        LanguageServerDiagnosticRequest request,
        CancellationToken cancellationToken)
    {
        var registrations = GetDiagnosticRegistrations(requireWorkspaceDiagnostics: false);
        if (!Capabilities.DocumentDiagnostics && registrations.Length == 0)
            return LanguageServerDiagnosticPullResult.NotHandled;

        var tasks = new List<Task<LanguageServerDiagnosticPullResult>>();
        if (Capabilities.DocumentDiagnostics)
            tasks.Add(RequestDocumentDiagnosticReportAsync(request, Capabilities.DiagnosticIdentifier, cancellationToken).AsTask());

        foreach (var registration in registrations)
            tasks.Add(RequestDocumentDiagnosticReportAsync(request, registration.Identifier, cancellationToken).AsTask());

        return await MergePullResultsAsync(request.Path, tasks).ConfigureAwait(false);
    }

    private async ValueTask<LanguageServerDiagnosticPullResult> RequestWorkspaceDiagnosticsAsync(
        LanguageServerDiagnosticRequest request,
        CancellationToken cancellationToken)
    {
        var tasks = new List<Task<LanguageServerDiagnosticPullResult>>();
        if (Capabilities.DocumentDiagnostics)
            tasks.Add(RequestDocumentDiagnosticReportAsync(request, Capabilities.DiagnosticIdentifier, cancellationToken).AsTask());

        foreach (var registration in GetDiagnosticRegistrations(requireWorkspaceDiagnostics: false))
            tasks.Add(RequestDocumentDiagnosticReportAsync(request, registration.Identifier, cancellationToken).AsTask());

        if (Capabilities.WorkspaceDiagnostics)
            tasks.Add(RequestWorkspaceDiagnosticReportAsync(request, Capabilities.DiagnosticIdentifier, cancellationToken).AsTask());

        foreach (var registration in GetDiagnosticRegistrations(requireWorkspaceDiagnostics: true))
            tasks.Add(RequestWorkspaceDiagnosticReportAsync(request, registration.Identifier, cancellationToken).AsTask());

        return await MergePullResultsAsync(request.Path, tasks).ConfigureAwait(false);
    }

    /// <summary>A server without an identifier gets none: null is not allowed, and strict servers refuse it.</summary>
    private static JsonObject WithIdentifier(string? identifier, JsonObject parameters)
    {
        if (identifier is not null)
            parameters["identifier"] = identifier;
        return parameters;
    }

    private async ValueTask<LanguageServerDiagnosticPullResult> RequestDocumentDiagnosticReportAsync(
        LanguageServerDiagnosticRequest request,
        string? identifier,
        CancellationToken cancellationToken)
    {
        JsonNode? result;
        try
        {
            result = await SendRequestAsync(
                LanguageProtocolDescriptors.DocumentDiagnosticRequest.Method,
                WithIdentifier(identifier, new JsonObject
                {
                    ["textDocument"] = new JsonObject { ["uri"] = request.Uri }
                }),
                request.RequestTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return LanguageServerDiagnosticPullResult.NotNow;
        }
        catch (LanguageServerRefusedException)
        {
            return LanguageServerDiagnosticPullResult.NotNow;
        }

        return ParseDocumentDiagnosticReport(request.Path, request.Uri, result);
    }

    private async ValueTask<LanguageServerDiagnosticPullResult> RequestWorkspaceDiagnosticReportAsync(
        LanguageServerDiagnosticRequest request,
        string? identifier,
        CancellationToken cancellationToken)
    {
        JsonNode? result;
        try
        {
            result = await SendRequestAsync(
                LanguageProtocolDescriptors.WorkspaceDiagnosticRequest.Method,
                WithIdentifier(identifier, new JsonObject
                {
                    ["previousResultIds"] = new JsonArray()
                }),
                request.RequestTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return LanguageServerDiagnosticPullResult.NotNow;
        }
        catch (LanguageServerRefusedException)
        {
            return LanguageServerDiagnosticPullResult.NotNow;
        }

        return ParseWorkspaceDiagnosticReport(request.Path, result);
    }

    private LanguageServerDiagnosticPullResult ParseDocumentDiagnosticReport(
        string path,
        string uri,
        JsonNode? result)
    {
        if (result is null)
            return LanguageServerDiagnosticPullResult.NotHandled;

        var kind = result["kind"]?.GetValue<string>();
        if (kind == "unchanged")
        {
            if (!_pullDiagnostics.TryGetValue(uri, out var existing))
                return LanguageServerDiagnosticPullResult.NotHandled;

            var unchanged = existing with
            {
                ResultId = result["resultId"]?.GetValue<string>() ?? existing.ResultId,
                ReceivedAt = DateTimeOffset.UtcNow
            };
            _pullDiagnostics[uri] = unchanged;
            return new LanguageServerDiagnosticPullResult
            {
                Handled = true,
                MatchedRequestedDocument = string.Equals(existing.Path, path, StringComparison.Ordinal),
                Sets = [unchanged]
            };
        }

        var sets = new List<LanguageServerDiagnosticSet>();
        if (result["items"] is JsonArray items)
        {
            sets.Add(new LanguageServerDiagnosticSet
            {
                Path = path,
                ServerId = _serverId,
                Source = LanguageServerDiagnosticSource.DocumentPull,
                ResultId = result["resultId"]?.GetValue<string>(),
                Diagnostics = ParseDiagnostics(items),
                ReceivedAt = DateTimeOffset.UtcNow
            });
        }

        var relatedDocuments = result["relatedDocuments"]?.AsObject();
        if (relatedDocuments is not null)
        {
            foreach (var related in relatedDocuments)
            {
                var relatedPath = ExecutionPaths.FromUri(related.Key);
                if (relatedPath is null)
                    continue;

                if (related.Value?["kind"]?.GetValue<string>() == "unchanged")
                {
                    if (_pullDiagnostics.TryGetValue(ExecutionPaths.ToUri(relatedPath), out var existingRelated))
                    {
                        sets.Add(existingRelated with
                        {
                            ResultId = related.Value?["resultId"]?.GetValue<string>() ?? existingRelated.ResultId,
                            ReceivedAt = DateTimeOffset.UtcNow
                        });
                    }

                    continue;
                }

                if (related.Value?["items"] is not JsonArray relatedItems)
                    continue;

                sets.Add(new LanguageServerDiagnosticSet
                {
                    Path = relatedPath,
                    ServerId = _serverId,
                    Source = LanguageServerDiagnosticSource.DocumentPull,
                    ResultId = related.Value?["resultId"]?.GetValue<string>(),
                    Diagnostics = ParseDiagnostics(relatedItems),
                    ReceivedAt = DateTimeOffset.UtcNow
                });
            }
        }

        foreach (var set in sets)
            _pullDiagnostics[ExecutionPaths.ToUri(set.Path)] = set;

        return new LanguageServerDiagnosticPullResult
        {
            Handled = sets.Count > 0,
            MatchedRequestedDocument = sets.Any(set => string.Equals(set.Path, path, StringComparison.Ordinal)),
            Sets = sets
        };
    }

    private LanguageServerDiagnosticPullResult ParseWorkspaceDiagnosticReport(string requestedPath, JsonNode? result)
    {
        var items = result?["items"]?.AsArray();
        if (items is null)
            return LanguageServerDiagnosticPullResult.NotHandled;

        var diagnosticSetsByUri = new Dictionary<string, LanguageServerDiagnosticSet>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var kind = item?["kind"]?.GetValue<string>();
            if (kind == "unchanged")
                continue;

            var uri = item?["uri"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(uri))
                continue;

            var path = ExecutionPaths.FromUri(uri);
            if (path is null)
                continue;

            diagnosticSetsByUri[ExecutionPaths.ToUri(path)] = new LanguageServerDiagnosticSet
            {
                Path = path,
                ServerId = _serverId,
                Source = LanguageServerDiagnosticSource.WorkspacePull,
                ResultId = item?["resultId"]?.GetValue<string>(),
                Diagnostics = ParseDiagnostics(item?["items"]?.AsArray()),
                ReceivedAt = DateTimeOffset.UtcNow
            };
        }

        foreach (var diagnosticSet in diagnosticSetsByUri)
            _pullDiagnostics[diagnosticSet.Key] = diagnosticSet.Value;

        var sets = diagnosticSetsByUri.Values.ToArray();
        return new LanguageServerDiagnosticPullResult
        {
            Handled = true,
            MatchedRequestedDocument = sets.Any(set => string.Equals(set.Path, requestedPath, StringComparison.Ordinal)),
            Sets = sets
        };
    }

    private static IReadOnlyDictionary<string, object?> MergeConfiguration(
        IReadOnlyDictionary<string, object?> baseConfiguration,
        IReadOnlyDictionary<string, object?>? overrideConfiguration)
    {
        if (overrideConfiguration is null || overrideConfiguration.Count == 0)
            return baseConfiguration;

        var merged = new Dictionary<string, object?>(baseConfiguration, StringComparer.Ordinal);
        foreach (var pair in overrideConfiguration)
            merged[pair.Key] = pair.Value;

        return merged;
    }

    private static void MergeInto(JsonObject target, IReadOnlyDictionary<string, object?> values)
    {
        foreach (var pair in values)
        {
            var value = ToJsonNode(pair.Value);
            if (value is JsonObject valueObject &&
                target[pair.Key] is JsonObject existingObject)
            {
                MergeInto(existingObject, valueObject);
                continue;
            }

            target[pair.Key] = value;
        }
    }

    private static void MergeInto(JsonObject target, JsonObject values)
    {
        foreach (var pair in values)
        {
            var value = pair.Value?.DeepClone();
            if (value is JsonObject valueObject &&
                target[pair.Key] is JsonObject existingObject)
            {
                MergeInto(existingObject, valueObject);
                continue;
            }

            target[pair.Key] = value;
        }
    }

    private static IReadOnlyList<LanguageServerDiagnostic> ParseDiagnostics(JsonArray? array)
    {
        if (array is null)
            return [];

        var diagnostics = new List<LanguageServerDiagnostic>();
        foreach (var node in array)
        {
            var range = node?["range"];
            var start = range?["start"];
            diagnostics.Add(new LanguageServerDiagnostic
            {
                Severity = (LanguageServerDiagnosticSeverity)(node?["severity"]?.GetValue<int?>() ?? 1),
                Line = start?["line"]?.GetValue<int?>() ?? 0,
                Character = start?["character"]?.GetValue<int?>() ?? 0,
                Code = node?["code"]?.ToString(),
                Message = node?["message"]?.GetValue<string>() ?? string.Empty
            });
        }

        return diagnostics;
    }

    private static LanguageServerClientCapabilities ParseServerCapabilities(JsonNode? initializeResult)
    {
        var capabilities = initializeResult?["capabilities"];
        var positionEncoding = capabilities?["positionEncoding"]?.GetValue<string>() ?? "utf-16";
        var sync = capabilities?["textDocumentSync"];

        var openClose = false;
        var change = LanguageServerTextDocumentSyncKind.None;
        var save = false;
        var includeText = false;

        if (sync is JsonValue syncValue && syncValue.TryGetValue<int>(out var numericSync))
        {
            openClose = numericSync != 0;
            change = (LanguageServerTextDocumentSyncKind)numericSync;
        }
        else if (sync is JsonObject syncObject)
        {
            openClose = syncObject["openClose"]?.GetValue<bool?>() ?? false;
            change = (LanguageServerTextDocumentSyncKind)(syncObject["change"]?.GetValue<int?>() ?? 0);
            var saveNode = syncObject["save"];
            if (saveNode is JsonValue saveValue && saveValue.TryGetValue<bool>(out var saveBool))
            {
                save = saveBool;
            }
            else if (saveNode is JsonObject saveObject)
            {
                save = true;
                includeText = saveObject["includeText"]?.GetValue<bool?>() ?? false;
            }
        }

        return new LanguageServerClientCapabilities
        {
            OpenClose = openClose,
            Change = change,
            Save = save,
            IncludeTextOnSave = includeText,
            PositionEncoding = positionEncoding,
            DocumentDiagnostics = capabilities?["diagnosticProvider"] is not null,
            DiagnosticIdentifier = (capabilities?["diagnosticProvider"] as JsonObject)?["identifier"]?.GetValue<string>(),
            WorkspaceDiagnostics = capabilities?["diagnosticProvider"]?["workspaceDiagnostics"]?.GetValue<bool?>() ?? false
        };
    }
}

/// <summary>The server answered a request with an error, in its own words.</summary>
internal sealed class LanguageServerRefusedException(string message) : InvalidOperationException(message);

internal sealed record LanguageServerDynamicRegistration
{
    public required string Id { get; init; }
    public required string Method { get; init; }
    public string? Identifier { get; init; }
    public bool WorkspaceDiagnostics { get; init; }

    /// <summary>The files the server wants to hear of when they change on the disk.</summary>
    public JsonArray? Watchers { get; init; }
}

internal sealed record LanguageServerDiagnosticPullResult
{
    public static LanguageServerDiagnosticPullResult NotHandled { get; } = new();

    /// <summary>The server had no answer now, such as while it still reads the project.</summary>
    public static LanguageServerDiagnosticPullResult NotNow { get; } = new() { Refused = true };

    public bool Refused { get; init; }
    public bool Handled { get; init; }
    public bool MatchedRequestedDocument { get; init; }
    public IReadOnlyList<LanguageServerDiagnosticSet> Sets { get; init; } = [];
}
