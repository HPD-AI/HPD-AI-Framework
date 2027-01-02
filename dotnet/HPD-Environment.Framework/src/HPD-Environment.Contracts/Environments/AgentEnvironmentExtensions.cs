using System.Text;

namespace HPD.Environment.Contracts;

/// <summary>Short ways to use what an agent was given of its environment. They work for every environment, also one of your own.</summary>
public static class AgentEnvironmentExtensions
{
    private const int LargestText = 16 * 1024 * 1024, Piece = 2 * 1024 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Runs a program with the rights the agent has, and waits for its end. The program gets the arguments as they are: no shell reads them.
    /// A program that fails, is not there or takes too long is a result and no exception.
    /// </summary>
    /// <exception cref="AgentEnvironmentException">The agent was given no commands.</exception>
    public static async ValueTask<CommandResult> RunAsync(
        this IAgentEnvironmentAccess environment, string program, IReadOnlyList<string> arguments, CommandOptions? options = null, CancellationToken cancellationToken = default)
    {
        var spec = environment.PrepareCommand(program, arguments, options);
        cancellationToken.ThrowIfCancellationRequested();
        var result = await Commands(environment).Processes.RunAsync(spec, output: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return CommandResult.Of(result);
    }

    /// <summary>
    /// Starts a program that stays, such as a server, with the rights the agent has. Dispose it when you are done: that ends it. The token ends
    /// the start and not the program. One that could not start is not an exception: it has ended.
    /// </summary>
    /// <exception cref="AgentEnvironmentException">The agent was given no commands.</exception>
    public static ValueTask<RunningCommand> StartAsync(
        this IAgentEnvironmentAccess environment, string program, IReadOnlyList<string> arguments, CommandOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        if (options.Input is not null)
            throw new ArgumentException($"A program that stays gets its input with {nameof(RunningCommand)}.{nameof(RunningCommand.WriteAsync)}.", nameof(options));
        var spec = environment.PrepareCommand(program, arguments, options with { Timeout = options.Timeout ?? Timeout.InfiniteTimeSpan });
        return RunningCommand.StartAsync(Commands(environment).Processes, spec with
        {
            Io = new ProcessIoSpec
            {
                StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                StandardOutput = new ProcessOutputSpec { Stream = true },
                StandardError = new ProcessOutputSpec { Stream = true },
            },
        }, options.MaxOutputBytes, cancellationToken);
    }

    /// <summary>
    /// What <see cref="RunAsync"/> starts, for the full API: change it with <c>with</c>, and give it to <see cref="EnvironmentCommandAccess.Processes"/>.
    /// </summary>
    /// <exception cref="AgentEnvironmentException">The agent was given no commands.</exception>
    public static ProcessInvocationSpec PrepareCommand(
        this IAgentEnvironmentAccess environment, string program, IReadOnlyList<string> arguments, CommandOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        ArgumentNullException.ThrowIfNull(arguments);
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxOutputBytes);
        var commands = Commands(environment);
        var timeout = options.Timeout ?? DefaultTimeout;
        var output = new ProcessOutputSpec { Capture = true, MaxCapturedBytes = options.MaxOutputBytes };
        return new ProcessInvocationSpec
        {
            Target = commands.Target,
            Isolation = commands.Isolation,
            Command = new ProcessCommandSpec
            {
                FileName = program,
                Arguments = arguments,
                WorkingDirectory = options.WorkingDirectory is { } folder ? environment.ExecutionPath(folder)
                    : environment.Files is { } files ? files.Paths.ToExecutionPath(files.WorkingDirectory).Value : null,
                Environment = options.Variables,
            },
            Io = new ProcessIoSpec
            {
                StandardInput = options.Input is { } input
                    ? new ProcessInputSpec { Kind = ProcessInputKind.InlineBytes, InlineBytes = Encoding.UTF8.GetBytes(input) }
                    : ProcessInputSpec.None,
                StandardOutput = output,
                StandardError = output,
            },
            Policy = ProcessInvocationPolicy.Default with { Timeout = timeout == Timeout.InfiniteTimeSpan ? null : timeout },
        };
    }

    /// <summary>Reads a text file; null when it is not there. A mark at its start that says UTF-8 is left out.</summary>
    /// <param name="environment">What the agent was given.</param>
    /// <param name="path">As in <see cref="ResolvePath"/>.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <exception cref="AgentEnvironmentException">The agent was given no files.</exception>
    /// <exception cref="InvalidDataException">The file is not UTF-8, or larger than 16 MB. <see cref="EnvironmentFileAccess.Store"/> reads such files.</exception>
    public static async ValueTask<string?> ReadTextAsync(this IAgentEnvironmentAccess environment, string path, CancellationToken cancellationToken = default) =>
        (await ReadAsync(environment, path, cancellationToken).ConfigureAwait(false))?.Text;

    /// <summary>Writes a file as UTF-8, whatever is in it now, with the folders it needs. To change a file, use <see cref="EditTextAsync"/>.</summary>
    /// <param name="environment">What the agent was given.</param>
    /// <param name="path">As in <see cref="ResolvePath"/>.</param>
    /// <param name="content">All of the file's text.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <exception cref="AgentEnvironmentException">The agent was given no files.</exception>
    /// <exception cref="UnauthorizedAccessException">The agent may not write there.</exception>
    public static async ValueTask WriteTextAsync(this IAgentEnvironmentAccess environment, string path, string content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var at = environment.ResolvePath(path);
        Demand(await Files(environment).Store.WriteBytesAsync(at, Encoding.UTF8.GetBytes(content), new EnvironmentWriteCondition(), cancellationToken).ConfigureAwait(false), path);
    }

    /// <summary>
    /// Reads a text file, changes it and writes it back. Somebody who changes the file in between is not overwritten, except in the moment of
    /// writing itself. A mark at its start that says UTF-8 stays.
    /// </summary>
    /// <param name="environment">What the agent was given.</param>
    /// <param name="path">As in <see cref="ResolvePath"/>.</param>
    /// <param name="change">Gets the text and returns the new one.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <exception cref="AgentEnvironmentException">The agent was given no files.</exception>
    /// <exception cref="FileNotFoundException">The file is not there.</exception>
    /// <exception cref="IOException">Somebody changed the file in between.</exception>
    /// <exception cref="InvalidDataException">The file is not UTF-8, or larger than 16 MB.</exception>
    /// <exception cref="UnauthorizedAccessException">The agent may not write there.</exception>
    public static async ValueTask EditTextAsync(
        this IAgentEnvironmentAccess environment, string path, Func<string, string> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (text, marked, version) = await ReadAsync(environment, path, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"'{path}' is not there.", path);
        string changed = change(text);
        if (changed == text)
            return;
        byte[] content = Encoding.UTF8.GetBytes(changed);
        Demand(await Files(environment).Store.WriteBytesAsync(
            environment.ResolvePath(path), marked ? [.. Encoding.UTF8.Preamble, .. content] : content,
            new EnvironmentWriteCondition { ExpectedVersion = version, AllowCreate = false }, cancellationToken).ConfigureAwait(false), path);
    }

    /// <summary>Lists a folder. The result says when it is not complete.</summary>
    /// <param name="environment">What the agent was given.</param>
    /// <param name="folder">As in <see cref="ResolvePath"/>; empty for the folder the agent works in.</param>
    /// <param name="options">What to list, and how much. Without them: what is in the folder itself, without hidden and ignored files.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <exception cref="AgentEnvironmentException">The agent was given no files.</exception>
    public static ValueTask<EnvironmentListResultSet> ListAsync(
        this IAgentEnvironmentAccess environment, string folder = "", EnvironmentListOptions? options = null, CancellationToken cancellationToken = default) =>
        Files(environment).Store.ListAsync(environment.ResolvePath(folder), options ?? new(), cancellationToken);

    /// <summary>
    /// Finds lines with this text, as it is and not as a pattern, in the files of a folder and below, without hidden and ignored ones. The result
    /// says when it is not complete. <see cref="IEnvironmentFileStore.SearchTextAsync"/> can do more.
    /// </summary>
    /// <param name="environment">What the agent was given.</param>
    /// <param name="text">Capital letters count when it has one.</param>
    /// <param name="folder">As in <see cref="ResolvePath"/>; empty for the folder the agent works in.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <exception cref="AgentEnvironmentException">The agent was given no files.</exception>
    public static ValueTask<EnvironmentSearchResultSet> SearchAsync(
        this IAgentEnvironmentAccess environment, string text, string folder = "", CancellationToken cancellationToken = default) =>
        Files(environment).Store.SearchTextAsync(new EnvironmentSearchRequest { Root = environment.ResolvePath(folder), Query = text, FixedStrings = true }, cancellationToken);

    /// <summary>
    /// The address of a path in the agent's folders, for <see cref="EnvironmentFileAccess.Store"/>: below the folder the agent works in
    /// (<c>src/a.cs</c>), in a folder by its name (<c>@docs/a.md</c>), or a full path as programs there see it.
    /// </summary>
    /// <exception cref="AgentEnvironmentException">The agent was given no files.</exception>
    /// <exception cref="UnauthorizedAccessException">The path is in none of the agent's folders, or has a <c>..</c> in it.</exception>
    public static EnvironmentPath ResolvePath(this IAgentEnvironmentAccess environment, string path) => Files(environment).ResolvePath(path);

    /// <inheritdoc cref="ResolvePath(IAgentEnvironmentAccess, string)"/>
    public static EnvironmentPath ResolvePath(this EnvironmentFileAccess files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        string asked = path.Trim();
        // Only where the environment runs on Windows is this a separator. Elsewhere it is a part of the name.
        bool windows = !files.Paths.ToExecutionPath(files.WorkingDirectory).Value.StartsWith('/');
        if (asked.StartsWith("//", StringComparison.Ordinal) || asked.StartsWith(@"\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException($"'{path}' is a path of the network, and in none of the agent's folders.");
        if (asked.StartsWith('/') || windows && (asked.StartsWith('\\') || asked.Length > 1 && asked[1] == ':'))
        {
            return files.Paths.TryFromExecutionPath(new EnvironmentExecutionPath(asked))
                ?? throw new UnauthorizedAccessException($"'{path}' is in none of the agent's folders.");
        }

        if (windows)
            asked = asked.Replace('\\', '/');
        var folder = files.WorkingDirectory.RootId;
        List<string> parts = [];
        if (asked.StartsWith('@'))
        {
            int end = asked.IndexOf('/');
            folder = new EnvironmentFolderId(end < 0 ? asked[1..] : asked[1..end]);
            if (!files.Folders.Any(one => one.Id == folder))
                throw new UnauthorizedAccessException(
                    $"The agent has no folder '{folder.Value}'. It has: {string.Join(", ", files.Folders.Select(static one => one.Id.Value))}. A path that begins with '@' itself is written './{asked}'.");
            asked = end < 0 ? "" : asked[(end + 1)..];
        }
        else if (files.WorkingDirectory.RelativePath.Length > 0)
        {
            parts.Add(files.WorkingDirectory.RelativePath);
        }

        foreach (string part in asked.Split('/'))
        {
            if (part == "..")
                throw new UnauthorizedAccessException($"'{path}' has '..' in it. Name the path below the agent's folders.");
            if (part is not ("" or "."))
                parts.Add(part);
        }

        return new EnvironmentPath(folder, string.Join('/', parts));
    }

    /// <summary>The full path as programs in the environment see it, for an argument of a command.</summary>
    /// <param name="environment">What the agent was given.</param>
    /// <param name="path">As in <see cref="ResolvePath"/>.</param>
    /// <exception cref="AgentEnvironmentException">The agent was given no files.</exception>
    /// <exception cref="UnauthorizedAccessException">The path is in none of the agent's folders.</exception>
    public static string ExecutionPath(this IAgentEnvironmentAccess environment, string path) =>
        Files(environment).Paths.ToExecutionPath(environment.ResolvePath(path)).Value;

    /// <summary>
    /// Gets a service of the environment, such as a database, started when it was not. Every agent given it gets the same object.
    /// An agent is given what its harness needs, and what its definition names.
    /// </summary>
    /// <typeparam name="T">What the service's definition starts (<see cref="ServiceDefinition{T}"/>), or a type it has.</typeparam>
    /// <param name="environment">What the agent was given.</param>
    /// <param name="name">The service's name; null when only one of this type was given.</param>
    /// <param name="cancellationToken">A token that stops the start.</param>
    /// <exception cref="AgentEnvironmentException">No such service was given, or several and none was named.</exception>
    public static async ValueTask<T> OpenServiceAsync<T>(
        this IAgentEnvironmentAccess environment, string? name = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(environment);
        var found = environment.Services.Where(service => service.Type.IsAssignableTo(typeof(T)) && (name is null || service.Name == name)).ToArray();
        return found.Length == 1
            ? (T)await found[0].OpenAsync(cancellationToken).ConfigureAwait(false)
            : throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, found.Length > 1
                ? $"Several services of type '{typeof(T).Name}' were given. Name one of them: {string.Join(", ", found.Select(static service => service.Name))}."
                : $"No service of type '{typeof(T).Name}'{(name is null ? "" : $" named '{name}'")} was given. A harness says that it needs one, or the agent's settings name it.");
    }

    private static EnvironmentCommandAccess Commands(IAgentEnvironmentAccess environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.Commands ?? throw new AgentEnvironmentException(EnvironmentErrorCodes.FeatureMissing,
            "No commands were given here. A harness says that it needs them with [UsesEnvironment(EnvironmentFeatureIds.Commands)].");
    }

    private static EnvironmentFileAccess Files(IAgentEnvironmentAccess environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.Files ?? throw new AgentEnvironmentException(EnvironmentErrorCodes.FeatureMissing,
            "No files were given here. A harness says that it needs them with [UsesEnvironment(EnvironmentFeatureIds.Files)].");
    }

    /// <summary>In pieces, because what comes out of a container at once is limited.</summary>
    private static async ValueTask<(string Text, bool Marked, EnvironmentContentVersion Version)?> ReadAsync(
        IAgentEnvironmentAccess environment, string path, CancellationToken cancellationToken)
    {
        var at = environment.ResolvePath(path);
        var store = Files(environment).Store;
        using var content = new MemoryStream();
        EnvironmentContentVersion? version = null;
        while (true)
        {
            var read = await store.ReadBytesAsync(at, new EnvironmentByteReadOptions { Offset = content.Length, MaxBytes = Piece }, cancellationToken).ConfigureAwait(false);
            if (read is null)
                return null;
            if (version is not null && version != read.Version)
                throw new IOException($"'{path}' was changed while it was read.");
            version = read.Version;
            content.Write(read.Content.Span);
            if (!read.Truncated || read.Content.IsEmpty)
                break;
            if (content.Length >= LargestText)
                throw new InvalidDataException($"'{path}' is larger than {LargestText / (1024 * 1024)} MB.");
        }

        var bytes = content.GetBuffer().AsSpan(0, (int)content.Length);
        bool marked = bytes.StartsWith(Encoding.UTF8.Preamble);
        try { return (Utf8.GetString(marked ? bytes[Encoding.UTF8.Preamble.Length..] : bytes), marked, version); }
        catch (DecoderFallbackException error) { throw new InvalidDataException($"'{path}' is not UTF-8 text.", error); }
    }

    private static void Demand(EnvironmentMutationResult result, string path)
    {
        if (result.Outcome is EnvironmentMutationOutcome.Succeeded)
            return;
        string why = $"'{path}' was not written: {result.Message ?? result.Outcome.ToString()}";
        throw result.Outcome switch
        {
            EnvironmentMutationOutcome.NotFound => new FileNotFoundException(why, path),
            EnvironmentMutationOutcome.AccessDenied => new UnauthorizedAccessException(why),
            EnvironmentMutationOutcome.Stale => new IOException($"'{path}' was not written: somebody else changed it in between."),
            _ => new IOException(why),
        };
    }
}
