using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>One agent's work in one thread: what it was told of a desktop is kept for it alone.</summary>
internal readonly record struct ConversationKey(string? SessionId, string? ThreadId, string? AgentId);

/// <summary>
/// What every agent on one desktop shares: the helper, the lock on its input, the refs, the results of calls that already ran, and the apps that
/// were opened. The desktop owns it (<see cref="IOpenDesktop.AttachAsync"/>), so it ends with the desktop and not with an agent, and it knows no
/// agent's settings: those come with each call. A helper that ended is replaced by the next call, and all else stays: an earlier ref is looked up
/// again by its element's identity, as every ref is before use.
/// </summary>
internal sealed class DesktopConnection : IAsyncDisposable
{
    /// <summary>Conversations beyond this many are forgotten once they are idle, and beyond <see cref="Most"/> in any case.</summary>
    internal const int Kept = 64, Most = 4096;

    internal static readonly TimeSpan Idle = TimeSpan.FromMinutes(30);

    private readonly Func<CancellationToken, Task<RemoteDesktop>> _start;
    private readonly Func<string, CancellationToken, ValueTask<IProcessInvocationHandle>>? _startApp;
    private readonly TimeProvider _time;
    private readonly OrderedDictionary<ConversationKey, (ObserveState State, long UsedAt)> _conversations = [];
    private readonly HashSet<IProcessInvocationHandle> _opened = [];
    private readonly CancellationTokenSource _closing = new();
    private readonly object _gate = new();
    private Task<RemoteDesktop>? _helper;
    private Task? _closed;

    internal DesktopConnection(Func<CancellationToken, Task<RemoteDesktop>> start,
        Func<string, CancellationToken, ValueTask<IProcessInvocationHandle>>? startApp = null, RefNumbers? numbers = null, TimeProvider? time = null)
    {
        _start = start;
        _startApp = startApp;
        _time = time ?? TimeProvider.System;
        Refs = new(numbers ?? RefNumbers.Shared);
        Act = new ActState { Opened = Opened };
    }

    /// <summary>The connection of a desktop. Making it starts nothing.</summary>
    /// <param name="services">The application's, the same for every agent of a runtime.</param>
    public static ValueTask<DesktopConnection> OfAsync(IOpenDesktop desktop, IServiceProvider? services, CancellationToken ct)
    {
        var options = services?.GetService(typeof(ComputerHostOptions)) as ComputerHostOptions ?? new ComputerHostOptions();
        return desktop.AttachAsync((d, _) => new ValueTask<DesktopConnection>(
            new DesktopConnection(stop => HelperProcess.StartAsync(d, options, stop), d.StartAppAsync)), ct);
    }

    /// <summary>The short refs (<c>w1</c>, <c>e12</c>) the model sees.</summary>
    internal RefTable Refs { get; }

    internal DesktopPicture Picture { get; } = new();

    /// <summary>Act's input lock, replay store and last input time.</summary>
    internal ActState Act { get; }

    /// <summary>The helper while it runs; null before its first use and after it ended.</summary>
    public RemoteDesktop? Running
    {
        get { lock (_gate) return _helper is { IsCompletedSuccessfully: true, Result: { Closed: null } running } ? running : null; }
    }

    /// <summary>
    /// The desktop's accessibility, input and capture, starting the helper when none runs. Fails with the reason when it cannot start; a later
    /// call tries again.
    /// </summary>
    public async Task<RemoteDesktop> HelperAsync(CancellationToken cancellationToken = default)
    {
        Task<RemoteDesktop> helper;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing.IsCancellationRequested, this);
            if (_helper is null or { IsFaulted: true } or { IsCanceled: true } or { IsCompletedSuccessfully: true, Result.Closed: not null })
                // Not the caller's token: others may be waiting for the same helper.
                _helper = Task.Run(StartAsync);
            helper = _helper;
        }
        return await helper.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<RemoteDesktop> StartAsync()
    {
        var helper = await _start(_closing.Token).ConfigureAwait(false);
        Picture.ListenTo(helper.Accessibility);
        // Once it has ended by itself, its handles on this side are released.
        _ = helper.Ended.ContinueWith(async _ =>
        {
            try { await helper.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { /* it is gone already */ }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return helper;
    }

    /// <summary>
    /// What one conversation keeps. When there are many, those that were idle longest are forgotten and start afresh; one in use is not, however
    /// many other sessions there are.
    /// </summary>
    internal ObserveState Conversation(ConversationKey key)
    {
        lock (_conversations)
        {
            var state = _conversations.Remove(key, out var kept) ? kept.State : new ObserveState { Refs = Refs, Picture = Picture };
            _conversations.Add(key, (state, _time.GetTimestamp()));
            while (_conversations.Count > Kept)
            {
                var (oldest, usedAt) = _conversations.GetAt(0).Value;
                if (_conversations.Count <= Most && _time.GetElapsedTime(usedAt) < Idle) break;
                _conversations.RemoveAt(0);
                if (oldest.Watch is { } watch) _ = watch.DisposeAsync().AsTask();
            }
            return state;
        }
    }

    /// <summary>Starts one of the desktop's apps; null where nothing can.</summary>
    internal Func<string, CancellationToken, ValueTask<IProcessInvocationHandle>>? StartApp => _startApp;

    /// <summary>An app an agent opened (Act's open): it runs until it ends or the desktop does, whatever becomes of the helper or the agent.</summary>
    private void Opened(IProcessInvocationHandle process)
    {
        lock (_gate)
            if (_closed is null) _opened.Add(process);
        _ = WatchAsync();

        async Task WatchAsync()
        {
            try { await process.WaitAsync(_closing.Token).ConfigureAwait(false); }
            catch (Exception) { return; /* the desktop closes and stops it, or nothing can tell when it ends */ }
            lock (_gate) if (!_opened.Remove(process)) return;
            await StopAsync(process).ConfigureAwait(false);
        }
    }

    private static async Task StopAsync(IProcessInvocationHandle process)
    {
        try { await process.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* the unit already stopped it */ }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_closed ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        // Under the lock up to the first await: no helper starts and no app is added after this.
        var cancelled = _closing.CancelAsync();
        var helper = _helper;
        IProcessInvocationHandle[] apps = [.. _opened];
        _opened.Clear();
        await Task.Yield();
        await cancelled.ConfigureAwait(false);
        foreach (var app in apps) await StopAsync(app).ConfigureAwait(false);
        if (helper is null) return;
        try { await (await helper.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* it never started, or is gone already */ }
    }
}
