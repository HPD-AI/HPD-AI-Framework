using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Secrets;

/// <summary>
/// The application configuration secrets fall back to: <c>appsettings.json</c> from the output and current
/// directories, the entry assembly's user secrets, and environment variables. Runtimes that are open at the same time
/// share one per current directory, and the last one to close releases it.
/// </summary>
/// <remarks>
/// Every watched file holds an operating-system file-notification handle: an inotify instance on Linux, of which a
/// user has 128 by default. One configuration per runtime used them up, and the runtimes after that had no
/// application configuration. A file that cannot be watched is read once, and one that cannot be read is left out;
/// both are logged, once for each logger factory that uses the configuration.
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
    private readonly IConfigurationRoot _root;
    private int _users;

    private SharedApplicationConfiguration(string key, string baseDirectory, string? currentDirectory)
    {
        _key = key;
        var combined = new ConfigurationBuilder();
        AddAppSettings(combined, baseDirectory);
        if (currentDirectory is not null &&
            !string.Equals(WithoutSeparator(baseDirectory), WithoutSeparator(currentDirectory), StringComparison.Ordinal))
            AddAppSettings(combined, currentDirectory);
        if (Assembly.GetEntryAssembly() is { } entryAssembly)
            AddSource(combined, "the user secrets", static (builder, assembly) =>
                builder.AddUserSecrets(assembly, optional: true, reloadOnChange: false), entryAssembly);
        _root = combined.AddEnvironmentVariables().Build();
    }

    /// <summary>
    /// The configuration of the application, loaded unless another runtime has it open. Dispose the lease when the
    /// runtime closes.
    /// </summary>
    public static Lease Acquire(ILoggerFactory? loggerFactory)
    {
        var baseDirectory = AppContext.BaseDirectory;
        var currentDirectory = CurrentDirectory();
        var key = currentDirectory ?? baseDirectory;
        SharedApplicationConfiguration shared;
        lock (Gate)
        {
            if (!Open.TryGetValue(key, out shared!))
                Open.Add(key, shared = new SharedApplicationConfiguration(key, baseDirectory, currentDirectory));
            shared._users++;
        }
        try
        {
            shared.AddLogger(loggerFactory);
        }
        catch
        {
            shared.Release(loggerFactory);
            throw;
        }
        return new Lease(shared, loggerFactory);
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
        (_root as IDisposable)?.Dispose();
        foreach (var resource in _owned)
            resource.Dispose();
    }

    private void AddAppSettings(ConfigurationBuilder combined, string directory)
    {
        var path = Path.Combine(directory, "appsettings.json");
        // The configuration root does not dispose a file provider it was given, so this does.
        PhysicalFileProvider? files = null;
        try
        {
            files = new PhysicalFileProvider(directory);
            var watched = Build(path, files, reload: true);
            _owned.Add(files);
            combined.AddConfiguration(watched, shouldDisposeConfiguration: true);
            return;
        }
        catch (Exception watching)
        {
            files?.Dispose();
            if (!AddSource(combined, path, (builder, at) => builder.AddJsonFile(at, optional: true, reloadOnChange: false), path))
                return;
            if (File.Exists(path))
                Report(new Problem(LogLevel.Warning,
                    "The changes of {Path} cannot be watched, so it was read once. On Linux, raise fs.inotify.max_user_instances.", path, watching));
        }
    }

    /// <summary>Adds one source, or reports why it cannot be read. The other sources are kept either way.</summary>
    private bool AddSource<TState>(
        ConfigurationBuilder combined, string source, Action<IConfigurationBuilder, TState> add, TState state)
    {
        try
        {
            var builder = new ConfigurationBuilder();
            builder.SetFileLoadExceptionHandler(context => Unreadable(source, context));
            add(builder, state);
            combined.AddConfiguration(builder.Build(), shouldDisposeConfiguration: true);
            return true;
        }
        catch (Exception exception)
        {
            Report(NotRead(source, exception));
            return false;
        }
    }

    private IConfigurationRoot Build(string path, PhysicalFileProvider files, bool reload)
    {
        var builder = new ConfigurationBuilder();
        builder.SetFileLoadExceptionHandler(context => Unreadable(path, context));
        return builder.AddJsonFile(files, "appsettings.json", optional: true, reloadOnChange: reload).Build();
    }

    private void Unreadable(string source, FileLoadExceptionContext context)
    {
        context.Ignore = true;
        Report(NotRead(source, context.Exception));
    }

    private static Problem NotRead(string source, Exception exception) => new(
        LogLevel.Error, "The application configuration {Path} could not be read, so secrets are not resolved from it.", source, exception);

    private void Report(Problem problem)
    {
        ILogger[] loggers;
        lock (_reportGate)
        {
            // A file that is broken again after each save is one problem to a runtime that opens later.
            _problems.RemoveAll(known => known.Message == problem.Message && known.Source == problem.Source);
            _problems.Add(problem);
            loggers = [.. _loggers.Values.Select(static entry => entry.Logger)];
        }
        foreach (var logger in loggers)
            problem.Log(logger);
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

    private sealed record Problem(LogLevel Level, string Message, string Source, Exception Exception)
    {
#pragma warning disable CA2254 // The two templates above are constants.
        public void Log(ILogger logger) => logger.Log(Level, Exception, Message, Source);
#pragma warning restore CA2254
    }

    /// <summary>One runtime's use of the shared configuration.</summary>
    internal sealed class Lease(SharedApplicationConfiguration shared, ILoggerFactory? loggerFactory) : IDisposable
    {
        private int _released;

        public IConfiguration Configuration => shared._root;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                shared.Release(loggerFactory);
        }
    }
}
