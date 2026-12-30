using System.Collections.Concurrent;
using System.Threading.Channels;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Network;
using HPD.Environment.Sandboxing.Platforms;
using HPD.Environment.Sandboxing.Platforms.Linux;
using HPD.Environment.Sandboxing.Platforms.MacOS;
using HPD.Environment.Sandboxing.Platforms.Windows;
using HPD.Environment.Sandboxing.State;
using Microsoft.Extensions.Logging;

namespace HPD.Environment.Sandboxing;

/// <summary>
/// Puts commands under this machine's operating-system sandbox.
/// </summary>
/// <remarks>
/// Commands with the same rules share what enforces them, such as the filter for internet access. Commands with other rules get their own, and
/// neither ends the other's. What was started stays until the last sandbox that used it closes, or until the manager is disposed when a
/// command belonged to no sandbox. Safe to use from several threads.
/// </remarks>
public sealed class SandboxIsolationManager : IAsyncDisposable
{
    private const string NoSandbox = "";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<SandboxActivationKey, Activation> _active = [];
    private readonly ILogger? _logger;
    private readonly LinuxSandboxHost? _linux;
    private volatile bool _disposed;

    public SandboxIsolationManager(ILogger? logger = null) => _logger = logger;

    /// <param name="linux">What this Linux machine offers, when it is not an ordinary host.</param>
    internal SandboxIsolationManager(LinuxSandboxHost linux, ILogger? logger = null) => (_linux, _logger) = (linux, logger);

    internal ProcessIsolationViolationStore ViolationStore { get; } = new();

    /// <summary>How many sets of rules are being enforced.</summary>
    internal int ActiveCount => _active.Count;

    internal async Task<PreparedSandboxCommand> WrapCommandAsync(
        CommandInvocation invocation,
        SandboxIsolationPlan plan,
        string? sandbox = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(plan);

        var activation = await ActivateAsync(plan, sandbox ?? NoSandbox, cancellationToken).ConfigureAwait(false);
        var wrapped = await activation.Backend.WrapCommandAsync(invocation, plan, cancellationToken).ConfigureAwait(false);

        var environment = new Dictionary<string, string>(wrapped.Environment, StringComparer.Ordinal);
        foreach (var (key, value) in plan.Environment.InjectedVariables)
            environment[key] = value;
        return wrapped with { Environment = environment };
    }

    /// <summary>Ends what only this sandbox used. It starts no more commands.</summary>
    internal async ValueTask CloseSandboxAsync(string sandbox)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var (key, active) in _active)
            {
                if (active.Sandboxes.TryRemove(sandbox, out _) && active.Sandboxes.IsEmpty && _active.TryRemove(key, out _))
                    await active.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<Activation> ActivateAsync(SandboxIsolationPlan plan, string sandbox, CancellationToken cancellationToken)
    {
        var key = plan.CreateActivationKey();
        if (_active.TryGetValue(key, out var active) && active.Sandboxes.ContainsKey(sandbox))
            return active;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_active.TryGetValue(key, out active))
                _active[key] = active = await Activation.StartAsync(plan, ViolationStore, _linux, _logger, cancellationToken).ConfigureAwait(false);
            active.Sandboxes[sandbox] = 0;
            return active;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var active in _active.Values)
                await active.DisposeAsync().ConfigureAwait(false);
            _active.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>What enforces one set of rules.</summary>
    private sealed class Activation(ILogger? logger) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _closing = new();
        private ISocks5ProxyServer? _socksProxy;
        private ISandboxBackend? _backend;
        private Task _violations = Task.CompletedTask;

        /// <summary>The sandboxes that use it. Changed under the manager's gate.</summary>
        public ConcurrentDictionary<string, byte> Sandboxes { get; } = new(StringComparer.Ordinal);

        public IHttpProxyServer? HttpProxy { get; private set; }

        public ISandboxBackend Backend => _backend!;

        public static async Task<Activation> StartAsync(
            SandboxIsolationPlan plan, ProcessIsolationViolationStore violations, LinuxSandboxHost? linux, ILogger? logger,
            CancellationToken cancellationToken)
        {
            var activation = new Activation(logger);
            try
            {
                await activation.StartCoreAsync(plan, violations, linux, cancellationToken).ConfigureAwait(false);
                return activation;
            }
            catch
            {
                await activation.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private async Task StartCoreAsync(
            SandboxIsolationPlan plan, ProcessIsolationViolationStore violations, LinuxSandboxHost? linux, CancellationToken cancellationToken)
        {
            // The proxies start before the backend, so that the Linux sockets and the macOS profile see the ports they got.
            if (plan.Network.Mode == NetworkEgressMode.Filtered)
            {
                string[] allowed = [.. plan.Network.AllowedDomainPatterns()];
                string[] denied = [.. plan.Network.DeniedDomainPatterns()];
                HttpProxy = new HttpProxyServer(
                    allowed, denied, plan.Network.ParentProxy, plan.Network.RequestFilter, logger, eventSink: Record);
                await HttpProxy.StartAsync(cancellationToken).ConfigureAwait(false);
                if (PlatformDetector.Current == PlatformType.Linux)
                {
                    _socksProxy = new Socks5ProxyServer(allowed, denied, plan.Network.ParentProxy, logger, eventSink: Record);
                    await _socksProxy.StartAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            _backend = PlatformDetector.Current switch
            {
                PlatformType.Linux => new LinuxProcessIsolationBackend(plan, HttpProxy, _socksProxy, logger, linux),
                PlatformType.MacOS => new MacOSProcessIsolationBackend(plan, HttpProxy, _socksProxy, logger),
                PlatformType.Windows => new WindowsProcessIsolationBackend(plan, HttpProxy, logger),
                _ => throw new PlatformNotSupportedException(
                    $"Process isolation is not supported on {PlatformDetector.Current}"),
            };
            if (_backend.Violations is { } reader)
                _violations = DrainAsync(reader, violations);

            // After the platform has its real proxies.
            var dependencies = await _backend.GetDependencyCheckAsync(cancellationToken).ConfigureAwait(false);
            foreach (var warning in dependencies.Warnings)
                logger?.LogWarning("Sandbox dependency warning: {Warning}", warning);
            if (!dependencies.IsAvailable)
                throw new InvalidOperationException(
                    $"Process isolation dependencies are missing for {PlatformDetector.Current}: {string.Join("; ", dependencies.Errors)}");
            logger?.LogInformation("Initialized {Platform} process isolation", PlatformDetector.Current);

            void Record(ProcessIsolationProxyEvent proxyEvent) => violations.Add(proxyEvent.ToProcessIsolationViolation());
        }

        private async Task DrainAsync(ChannelReader<ProcessIsolationViolation> reader, ProcessIsolationViolationStore violations)
        {
            try
            {
                await foreach (var violation in reader.ReadAllAsync(_closing.Token).ConfigureAwait(false))
                    violations.Add(violation);
            }
            catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
            catch (Exception error)
            {
                logger?.LogWarning(error, "Process isolation platform violation drain failed");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _closing.CancelAsync().ConfigureAwait(false);
            await _violations.ConfigureAwait(false);
            _closing.Dispose();
            await Close(_socksProxy, "the SOCKS proxy").ConfigureAwait(false);
            await Close(HttpProxy, "the HTTP proxy").ConfigureAwait(false);
            await Close(_backend, "the platform's sandbox").ConfigureAwait(false);

            async ValueTask Close(IAsyncDisposable? part, string name)
            {
                try
                {
                    if (part is not null)
                        await part.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    logger?.LogWarning(error, "Error closing {Part}", name);
                }
            }
        }
    }
}
