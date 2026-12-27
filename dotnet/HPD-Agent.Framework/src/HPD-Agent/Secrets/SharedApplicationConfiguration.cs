using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace HPD.Agent.Secrets;

/// <summary>
/// The application configuration secrets fall back to: <c>appsettings.json</c> from the output and current
/// directories, the entry assembly's user secrets, and environment variables. Runtimes that are open at the same time
/// share the watched files, one set per current directory, and the last one to close releases them. User secrets and
/// environment variables are not watched, so each runtime reads them when it opens.
/// </summary>
/// <remarks>
/// Every watched file holds an operating-system file-notification handle: an inotify instance on Linux, of which a
/// user has 128 by default. One configuration per runtime used them up, and the runtimes after that had no
/// application configuration. A file that cannot be watched is read once, and one that cannot be read is left out;
/// both are logged, once for each logger factory that uses the configuration. The next runtime that opens tries again to
/// read a file that could not be read.
/// </remarks>
internal sealed class SharedApplicationConfiguration
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, SharedApplicationConfiguration> Open = new(StringComparer.Ordinal);

    private readonly string _key;
    private readonly List<IDisposable> _owned = [];
    private readonly Lock _reportGate = new();
    private readonly List<Problem> _problems = [];
    private readonly Dictionary<ILoggerFactory, (ILogger Logger, int Users)> _loggers = new(ReferenceEqualityComparer.Instance);
    private readonly (string Directory, IConfigurationRoot? Root)[] _files; // the lowest first; null is left out
    private readonly Func<string, PhysicalFileProvider> _watch;
    private int _users;
    private int _failures;

    private SharedApplicationConfiguration(
        string key, string baseDirectory, string? currentDirectory, Func<string, PhysicalFileProvider>? watch)
    {
        _key = key;
        _watch = watch ?? (static directory => new PhysicalFileProvider(directory));
        _files = currentDirectory is null ||
            string.Equals(WithoutSeparator(baseDirectory), WithoutSeparator(currentDirectory), StringComparison.Ordinal)
                ? [(baseDirectory, null)]
                : [(baseDirectory, null), (currentDirectory, null)];
    }

    /// <summary>Reads the files that have not been read yet, or not successfully. Called under <see cref="Gate"/>.</summary>
    private void ReadMissing()
    {
        foreach (ref var file in _files.AsSpan())
        {
            var path = Path.Combine(file.Directory, "appsettings.json");
            if (file.Root is null)
                file.Root = ReadAppSettings(file.Directory, path);
            else if (IsUnread(path))
            {
                // Not every load is announced, so this does not leave it to the watch to notice that the file is fine.
                try
                {
                    var failures = Volatile.Read(ref _failures);
                    foreach (var provider in file.Root.Providers)
                        provider.Load();
                    if (Volatile.Read(ref _failures) == failures)
                        Recovered(path);
                }
                catch (Exception exception) { Report(NotRead(path, exception)); }
            }
        }
    }

    /// <summary>The shared files with the user secrets and environment variables of this moment over them.</summary>
    private IConfigurationRoot ForOneRuntime(IConfigurationRoot?[] files)
    {
        var combined = new ConfigurationBuilder();
        foreach (var file in files)
            if (file is not null)
                combined.Add(new Layer(file, owned: false));
        if (Assembly.GetEntryAssembly() is { } entryAssembly &&
            Read("user secrets", static (builder, assembly) =>
                builder.AddUserSecrets(assembly, optional: true, reloadOnChange: false), entryAssembly) is { } userSecrets)
            combined.Add(new Layer(userSecrets, owned: true));
        return combined.AddEnvironmentVariables().Build();
    }

    /// <summary>
    /// The configuration of the application, loaded unless another runtime has it open. Dispose the lease when the
    /// runtime closes.
    /// </summary>
    public static Lease Acquire(ILoggerFactory? loggerFactory) =>
        Acquire(loggerFactory, AppContext.BaseDirectory, CurrentDirectory());

    internal static Lease Acquire(
        ILoggerFactory? loggerFactory, string baseDirectory, string? currentDirectory, Func<string, PhysicalFileProvider>? watch = null)
    {
        var key = $"{baseDirectory}\n{currentDirectory}";
        SharedApplicationConfiguration shared;
        IConfigurationRoot?[] files;
        lock (Gate)
        {
            if (!Open.TryGetValue(key, out shared!))
                Open.Add(key, shared = new SharedApplicationConfiguration(key, baseDirectory, currentDirectory, watch));
            shared.ReadMissing();
            files = [.. shared._files.Select(static file => file.Root)];
            shared._users++;
        }
        try
        {
            shared.AddLogger(loggerFactory);
            return new Lease(shared, shared.ForOneRuntime(files), loggerFactory);
        }
        catch
        {
            shared.Release(loggerFactory);
            throw;
        }
    }

    private void Release(ILoggerFactory? loggerFactory)
    {
        RemoveLogger(loggerFactory);
        lock (Gate)
        {
            if (--_users > 0)
                return;
            Open.Remove(_key);
        }
        foreach (var file in _files)
            (file.Root as IDisposable)?.Dispose();
        foreach (var resource in _owned)
            resource.Dispose();
    }

    private IConfigurationRoot? ReadAppSettings(string directory, string path)
    {
        // The configuration root does not dispose a file provider it was given, so this does.
        PhysicalFileProvider? files = null;
        try
        {
            files = _watch(directory);
            return Watch(path, files);
        }
        catch (Exception watching)
        {
            files?.Dispose();
            var root = Read(path, static (builder, at) => builder.AddJsonFile(at, optional: true, reloadOnChange: false), path);
            if (root is not null && File.Exists(path))
                Report(new Problem(LogLevel.Warning,
                    "The changes of {Path} cannot be watched, so it was read once: {Reason}. On Linux, raise fs.inotify.max_user_instances.",
                    path, Reason(watching)));
            return root;
        }
    }

    /// <summary>Reads one source, or reports why it cannot be read. The other sources are kept either way.</summary>
    private IConfigurationRoot? Read<TState>(string source, Action<IConfigurationBuilder, TState> add, TState state)
    {
        try
        {
            var failed = false;
            var builder = new ConfigurationBuilder();
            builder.SetFileLoadExceptionHandler(context => { failed = true; Unreadable(source, context); });
            add(builder, state);
            var root = builder.Build();
            if (!failed)
                Recovered(source);
            return root;
        }
        catch (Exception exception)
        {
            Report(NotRead(source, exception));
            return null;
        }
    }

    private IConfigurationRoot Watch(string path, PhysicalFileProvider files)
    {
        var failed = false;
        var builder = new ConfigurationBuilder();
        builder.SetFileLoadExceptionHandler(context => { failed = true; Unreadable(path, context); });
        var root = builder.AddJsonFile(files, "appsettings.json", optional: true, reloadOnChange: true).Build();
        if (!failed)
            Recovered(path);
        // A reload is announced whether or not the file could be read, after the handler ran on the same thread.
        failed = false;
        _owned.Add(ChangeToken.OnChange(root.GetReloadToken, () =>
        {
            if (!failed)
                Recovered(path);
            failed = false;
        }));
        _owned.Add(files);
        return root;
    }

    private void Unreadable(string source, FileLoadExceptionContext context)
    {
        context.Ignore = true;
        Interlocked.Increment(ref _failures);
        Report(NotRead(source, context.Exception));
    }

    private static Problem NotRead(string source, Exception exception) => new(
        LogLevel.Error, "The application configuration {Path} could not be read, so secrets are not resolved from it: {Reason}.", source, Reason(exception));

    /// <summary>
    /// What went wrong, without the text of the exception unless it is about the file itself: a parser's message can
    /// quote the rest of a line, with the secrets on it.
    /// </summary>
    private static string Reason(Exception exception)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is JsonException { LineNumber: { } line, BytePositionInLine: { } position })
                return $"invalid JSON at line {line + 1}, byte {position + 1}";
            if (cause is FormatException && cause.InnerException is null)
                return "its JSON is not a configuration, for example because a key appears twice";
            if (cause is IOException or UnauthorizedAccessException)
                return cause.Message;
        }
        return exception.GetBaseException().GetType().Name;
    }

    private void Report(Problem problem)
    {
        ILogger[] loggers;
        lock (_reportGate)
        {
            // Each runtime reads the user secrets, and a file can be saved broken twice: the same problem is logged once.
            if (_problems.Exists(known => known == problem))
                return;
            _problems.RemoveAll(known => known.Source == problem.Source && known.Message == problem.Message);
            _problems.Add(problem);
            loggers = [.. _loggers.Values.Select(static entry => entry.Logger)];
        }
        foreach (var logger in loggers)
            problem.Log(logger);
    }

    /// <summary>The source was read, so a runtime that opens later is not told of an error it had before.</summary>
    private void Recovered(string source)
    {
        lock (_reportGate)
            _problems.RemoveAll(known => known.Source == source && known.Level == LogLevel.Error); // one that is not watched stays so
    }

    private bool IsUnread(string source)
    {
        lock (_reportGate)
            return _problems.Exists(known => known.Source == source && known.Level == LogLevel.Error);
    }

    private void AddLogger(ILoggerFactory? loggerFactory)
    {
        if (loggerFactory is null)
            return;
        Problem[] known;
        ILogger logger;
        lock (_reportGate)
        {
            if (_loggers.TryGetValue(loggerFactory, out var entry))
            {
                _loggers[loggerFactory] = entry with { Users = entry.Users + 1 };
                return;
            }
            logger = loggerFactory.CreateLogger<AgentRuntimeBuilder>();
            _loggers.Add(loggerFactory, (logger, 1));
            known = [.. _problems];
        }
        foreach (var problem in known)
            problem.Log(logger);
    }

    private void RemoveLogger(ILoggerFactory? loggerFactory)
    {
        if (loggerFactory is null)
            return;
        lock (_reportGate)
        {
            if (!_loggers.TryGetValue(loggerFactory, out var entry))
                return;
            if (entry.Users > 1)
                _loggers[loggerFactory] = entry with { Users = entry.Users - 1 };
            else
                _loggers.Remove(loggerFactory);
        }
    }

    private static string? CurrentDirectory()
    {
        try { return Directory.GetCurrentDirectory(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; } // deleted
    }

    private static string WithoutSeparator(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private sealed record Problem(LogLevel Level, string Message, string Source, string Reason)
    {
#pragma warning disable CA2254 // The two templates above are constants.
        public void Log(ILogger logger)
        {
            try { logger.Log(Level, Message, Source, Reason); }
            catch { } // A logger that fails must not keep the others from being told, or the runtime from opening.
        }
#pragma warning restore CA2254
    }

    /// <summary>
    /// One configuration as a layer of another. <c>AddConfiguration</c> takes a key that is null for a missing one, and
    /// then a null in a file would not hide the value of the file below.
    /// </summary>
    private sealed class Layer(IConfigurationRoot root, bool owned) : IConfigurationSource, IConfigurationProvider, IDisposable
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public bool TryGet(string key, out string? value)
        {
            foreach (var provider in root.Providers.Reverse())
                if (provider.TryGet(key, out value))
                    return true;
            value = null;
            return false;
        }

        public IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) =>
            root.Providers.Aggregate(earlierKeys, (keys, provider) => provider.GetChildKeys(keys, parentPath));

        public IChangeToken GetReloadToken() => root.GetReloadToken();

        public void Set(string key, string? value) => throw new NotSupportedException("The application configuration is only read.");

        /// <summary>Does nothing: the configuration is loaded already, and others may share it.</summary>
        public void Load() { }

        public void Dispose()
        {
            if (owned)
                (root as IDisposable)?.Dispose();
        }
    }

    /// <summary>One runtime's use of the shared configuration.</summary>
    internal sealed class Lease(
        SharedApplicationConfiguration shared, IConfigurationRoot configuration, ILoggerFactory? loggerFactory) : IDisposable
    {
        private int _released;

        public IConfiguration Configuration => configuration;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            (configuration as IDisposable)?.Dispose();
            shared.Release(loggerFactory);
        }
    }
}
