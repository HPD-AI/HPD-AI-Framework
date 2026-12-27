using System.Reflection;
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
        _root = combined.Build();
    }

    /// <summary>The shared files with the user secrets and environment variables of this moment over them.</summary>
    private IConfigurationRoot ForOneRuntime()
    {
        var combined = new ConfigurationBuilder();
        combined.AddConfiguration(_root, shouldDisposeConfiguration: false);
        if (Assembly.GetEntryAssembly() is { } entryAssembly)
            AddSource(combined, "user secrets", static (builder, assembly) =>
                builder.AddUserSecrets(assembly, optional: true, reloadOnChange: false), entryAssembly);
        return combined.AddEnvironmentVariables().Build();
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
            return new Lease(shared, shared.ForOneRuntime(), loggerFactory);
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
            var watched = Watch(path, files);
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
            var failed = false;
            var builder = new ConfigurationBuilder();
            builder.SetFileLoadExceptionHandler(context => { failed = true; Unreadable(source, context); });
            add(builder, state);
            combined.AddConfiguration(builder.Build(), shouldDisposeConfiguration: true);
            if (!failed)
                Recovered(source);
            return true;
        }
        catch (Exception exception)
        {
            Report(NotRead(source, exception));
            return false;
        }
    }

    private IConfigurationRoot Watch(string path, PhysicalFileProvider files)
    {
        var failed = false;
        var builder = new ConfigurationBuilder();
        builder.SetFileLoadExceptionHandler(context => { failed = true; Unreadable(path, context); });
        var root = builder.AddJsonFile(files, "appsettings.json", optional: true, reloadOnChange: true).Build();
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
        Report(NotRead(source, context.Exception));
    }

    private static Problem NotRead(string source, Exception exception) => new(
        LogLevel.Error, "The application configuration {Path} could not be read, so secrets are not resolved from it.", source, exception);

    private void Report(Problem problem)
    {
        ILogger[] loggers;
        lock (_reportGate)
        {
            // Each runtime reads the user secrets, and a file can be saved broken twice: the same problem is logged once.
            if (_problems.Exists(known => known.IsSameAs(problem)))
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
            _problems.RemoveAll(known => known.Source == source);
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
        public bool IsSameAs(Problem other) =>
            Source == other.Source && Message == other.Message && Describe(Exception) == Describe(other.Exception);

        private static string Describe(Exception exception) => $"{exception.Message} {exception.InnerException?.Message}";

#pragma warning disable CA2254 // The two templates above are constants.
        public void Log(ILogger logger) => logger.Log(Level, Exception, Message, Source);
#pragma warning restore CA2254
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
