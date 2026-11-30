#nullable enable

using System.Diagnostics;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Calls.Tests;

public sealed class AudioCallHostTests
{
    private static readonly TimeSpan Timeout = Wait.Timeout;

    [Fact]
    public async Task StateChanges_ReachEveryReader_AndEachStartsAtTheCurrentState()
    {
        await using var call = new TestCall("c1");
        call.Connect();

        Task<List<AudioCallState>> first = ReadAllAsync(call);
        Task<List<AudioCallState>> second = ReadAllAsync(call);
        await Task.Delay(50);
        call.Degrade();
        await call.HangUpAsync();

        List<AudioCallState> a = await first.WaitAsync(Timeout);
        List<AudioCallState> b = await second.WaitAsync(Timeout);
        AudioCallState[] expected = [AudioCallState.Connected, AudioCallState.Disconnected, AudioCallState.Closed];
        Assert.Equal(expected, a);
        Assert.Equal(expected, b);
    }

    [Fact]
    public async Task StateChanges_AfterClose_YieldClosedAndEnd()
    {
        var call = new TestCall("c1");
        await call.HangUpAsync();

        List<AudioCallState> states = await ReadAllAsync(call).WaitAsync(Timeout);

        Assert.Equal([AudioCallState.Closed], states);
        Assert.Equal(AudioCallEnd.HungUp, call.End);
    }

    [Fact]
    public async Task HandlerReturning_EndsTheCallAsHungUp_AndRemovesIt()
    {
        var returned = new TaskCompletionSource();
        await using var host = new AudioCallHost(async (call, ct) => await returned.Task);

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        Assert.Equal(1, host.ActiveCalls);
        Assert.True(host.TryGetCall("c1", out AudioCall? found));
        Assert.Same(call, found);
        call.Connect();

        returned.SetResult();
        await call.WaitForEndAsync().WaitAsync(Timeout);
        await Wait.UntilAsync(() => host.ActiveCalls == 0);

        Assert.Equal(AudioCallState.Closed, call.State);
        Assert.Equal(AudioCallEnd.HungUp, call.End);
        Assert.True(call.ClosedMedia);
    }

    [Fact]
    public async Task HandlerStart_DefaultsToConnected_AndTheHandlerStartsOnlyOnceTheCallConnects()
    {
        var started = new TaskCompletionSource<AudioCallState>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new AudioCallHost(async (call, ct) =>
        {
            started.TrySetResult(call.State);
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
        });
        Assert.Equal(AudioCallHandlerStart.Connected, host.HandlerStart);
        Assert.Equal(AudioCallHandlerStart.Connected, new AudioCallHostOptions().HandlerStart);

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        await Task.Delay(100);
        Assert.False(started.Task.IsCompleted);

        call.Connect();

        Assert.Equal(AudioCallState.Connected, await started.Task.WaitAsync(Timeout));
    }

    [Fact]
    public async Task HandlerStart_Connected_ACallThatFailsBeforeConnecting_NeverRunsTheHandler_AndRaisesCallEnded()
    {
        bool ran = false;
        var ended = new TaskCompletionSource<AudioCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new AudioCallHost(
            (call, ct) =>
            {
                ran = true;
                return Task.CompletedTask;
            },
            new AudioCallHostOptions { CallEnded = call => ended.TrySetResult(call) });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        call.FailWith(AudioCallFailure.RemoteBusy);

        AudioCall reported = await ended.Task.WaitAsync(Timeout);
        Assert.Same(call, reported);
        Assert.False(ran);
        Assert.Equal(AudioCallState.Closed, call.State);
        Assert.Equal(AudioCallEnd.Failed, call.End);
        Assert.Equal(AudioCallFailure.RemoteBusy, call.Failure);
        Assert.True(call.ClosedMedia);
        await Wait.UntilAsync(() => host.ActiveCalls == 0);
    }

    [Fact]
    public async Task HandlerStart_Connected_ACallEndedBeforeConnecting_IsStillOwnedAndHungUpByTheHost()
    {
        bool ran = false;
        var ended = new TaskCompletionSource<AudioCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new AudioCallHost(
            (call, ct) =>
            {
                ran = true;
                return Task.CompletedTask;
            },
            new AudioCallHostOptions { CallEnded = call => ended.TrySetResult(call) });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        await host.EndAsync("c1", AudioCallEnd.RemoteHungUp).AsTask().WaitAsync(Timeout);

        await ended.Task.WaitAsync(Timeout);
        Assert.False(ran);
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
        Assert.True(call.ClosedMedia);
        Assert.Equal(0, host.ActiveCalls);
    }

    [Fact]
    public async Task HandlerStart_Connected_DisposingTheHostStopsACallThatNeverConnected()
    {
        bool ran = false;
        var host = new AudioCallHost((call, ct) =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));

        await host.DisposeAsync().AsTask().WaitAsync(Timeout);

        Assert.False(ran);
        Assert.Equal(AudioCallEnd.HostStopped, call.End);
        Assert.Equal(AudioCallState.Closed, call.State);
    }

    [Fact]
    public async Task HandlerStart_Admitted_RunsTheHandlerBeforeConnect_AndCancelsItsTokenWhenTheCallFails()
    {
        var started = new TaskCompletionSource<AudioCallState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource();
        await using var host = new AudioCallHost(
            async (call, ct) =>
            {
                started.TrySetResult(call.State);
                ct.Register(() => cancelled.TrySetResult());
                await Task.Delay(System.Threading.Timeout.Infinite, CancellationToken.None);
            },
            new AudioCallHostOptions { HandlerStart = AudioCallHandlerStart.Admitted });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        Assert.Equal(AudioCallState.New, await started.Task.WaitAsync(Timeout));
        call.FailWith(AudioCallFailure.IceFailed);

        await cancelled.Task.WaitAsync(Timeout);
        await Wait.UntilAsync(() => call.State == AudioCallState.Closed);
        Assert.Equal(AudioCallEnd.Failed, call.End);
        Assert.Equal(AudioCallFailure.IceFailed, call.Failure);
        await Wait.UntilAsync(() => host.ActiveCalls == 0);
    }

    [Fact]
    public async Task HandlerThrowing_IsReported_AndEndsTheCallAsHandlerFaulted()
    {
        var reported = new TaskCompletionSource<(AudioCall, Exception)>();
        await using var host = new AudioCallHost(
            (call, ct) => throw new InvalidOperationException("boom"),
            new AudioCallHostOptions { HandlerFailed = (call, exception) => reported.TrySetResult((call, exception)) });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        call.Connect();

        (AudioCall faulted, Exception exception) = await reported.Task.WaitAsync(Timeout);
        Assert.Same(call, faulted);
        Assert.Equal("boom", exception.Message);
        await call.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(AudioCallEnd.HandlerFaulted, call.End);
    }

    [Fact]
    public async Task HandlerThrowing_WithoutAHook_IsLoggedAtError_WithTheCallScope()
    {
        var logs = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        await using var host = new AudioCallHost(
            (call, ct) => throw new InvalidOperationException("boom"),
            new AudioCallHostOptions { LoggerFactory = factory });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1", new AudioCallIdentity("sip:acme"))));
        call.Connect();
        await call.WaitForEndAsync().WaitAsync(Timeout);
        await Wait.UntilAsync(() => logs.Entries.Any(e => e.EventId.Id == 1002 || e.EventId.Id == 1003));

        CapturingLoggerProvider.Entry failed = Assert.Single(logs.Entries, e => e.EventId.Id == 1004);
        Assert.Equal(LogLevel.Error, failed.Level);
        Assert.Equal("HPD.Audio.Calls.AudioCallHost", failed.Category);
        Assert.Equal("boom", failed.Exception?.Message);
        Assert.Contains(failed.Scope, pair => pair.Key == "CallId" && Equals(pair.Value, "c1"));
    }

    [Fact]
    public async Task Logs_AdmittedConnectedAndEnded_AtInformation_WithoutPhoneNumbers()
    {
        var logs = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        await using var host = new AudioCallHost((call, ct) => Task.CompletedTask, new AudioCallHostOptions { LoggerFactory = factory });
        var identity = new AudioCallIdentity("twilio", new AudioCallParty { Number = "+15551234567" }, new AudioCallParty { Number = "+15557654321" });

        TestCall call = await host.AdmitAsync("CA1", "test", _ => Task.FromResult(new TestCall("CA1", identity)));
        call.Connect();
        await call.WaitForEndAsync().WaitAsync(Timeout);
        await Wait.UntilAsync(() => logs.Entries.Any(e => e.EventId.Id == 1002));

        int[] ids = logs.Entries.Select(e => e.EventId.Id).ToArray();
        Assert.Contains(1000, ids);
        Assert.Contains(1001, ids);
        Assert.Contains(1002, ids);
        Assert.All(logs.Entries.Where(e => e.EventId.Id is 1000 or 1001 or 1002), e => Assert.Equal(LogLevel.Information, e.Level));
        Assert.All(logs.Entries, e => Assert.DoesNotContain("555", e.Message, StringComparison.Ordinal));
        Assert.Contains("twilio", logs.Entries.Single(e => e.EventId.Id == 1000).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_AFailedCall_EndsWithItsFailure()
    {
        var logs = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        await using var host = new AudioCallHost((call, ct) => Task.CompletedTask, new AudioCallHostOptions { LoggerFactory = factory });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        call.FailWith(AudioCallFailure.NoAnswer);
        await Wait.UntilAsync(() => logs.Entries.Any(e => e.EventId.Id == 1003));

        CapturingLoggerProvider.Entry ended = logs.Entries.Single(e => e.EventId.Id == 1003);
        Assert.Contains("NoAnswer", ended.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Entries, e => e.EventId.Id == 1001);
    }

    [Fact]
    public async Task AdmittedConnectedAndEndedLogs_CarryTheCallScope()
    {
        var logs = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        await using var host = new AudioCallHost((call, ct) => Task.CompletedTask, new AudioCallHostOptions { LoggerFactory = factory });

        TestCall call = await host.AdmitAsync("c8", "test", _ => Task.FromResult(new TestCall("c8")));
        call.Connect();
        await call.WaitForEndAsync().WaitAsync(Timeout);
        await Wait.UntilAsync(() => logs.Entries.Any(e => e.EventId.Id is 1002 or 1003));

        foreach (int id in new[] { 1000, 1001 })
        {
            CapturingLoggerProvider.Entry entry = logs.Entries.Single(e => e.EventId.Id == id);
            Assert.Contains(entry.Scope, pair => pair.Key == "CallId" && Equals(pair.Value, "c8"));
        }
    }

    [Fact]
    public async Task HandlerLogs_RunInsideTheCallScope()
    {
        var logs = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        ILogger appLogger = factory.CreateLogger("App");
        await using var host = new AudioCallHost(
            (call, ct) =>
            {
                appLogger.LogInformation("handling");
                return Task.CompletedTask;
            },
            new AudioCallHostOptions { LoggerFactory = factory });

        TestCall call = await host.AdmitAsync("c7", "test", _ => Task.FromResult(new TestCall("c7", new AudioCallIdentity("webrtc"), direction: AudioCallDirection.Outbound)));
        call.Connect();
        await call.WaitForEndAsync().WaitAsync(Timeout);

        CapturingLoggerProvider.Entry entry = logs.Entries.Single(e => e.Category == "App");
        Assert.Contains(entry.Scope, pair => pair.Key == "CallId" && Equals(pair.Value, "c7"));
        Assert.Contains(entry.Scope, pair => pair.Key == "Route" && Equals(pair.Value, "webrtc"));
        Assert.Contains(entry.Scope, pair => pair.Key == "Direction" && Equals(pair.Value, AudioCallDirection.Outbound));
    }

    [Fact]
    public async Task CallEnded_ThatThrows_IsLoggedAndIgnored()
    {
        var logs = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        await using var host = new AudioCallHost(
            (call, ct) => Task.CompletedTask,
            new AudioCallHostOptions { LoggerFactory = factory, CallEnded = _ => throw new InvalidOperationException("hook") });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        call.Connect();
        await Wait.UntilAsync(() => logs.Entries.Any(e => e.EventId.Id == 1006));

        Assert.Equal(0, host.ActiveCalls);
        Assert.Equal(AudioCallEnd.HungUp, call.End);
    }

    [Fact]
    public async Task MaxCalls_RefusesTheNextCallAsBusy_BeforeCreatingIt_AndCountsIt()
    {
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters);
        await using var host = new AudioCallHost(
            (call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct),
            new AudioCallHostOptions { MaxCalls = 1, MeterFactory = meters });
        await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));

        bool created = false;
        AudioCallException refused = await Assert.ThrowsAsync<AudioCallException>(() =>
            host.AdmitAsync("c2", "sip:telnyx", _ =>
            {
                created = true;
                return Task.FromResult(new TestCall("c2"));
            }));

        Assert.Equal(AudioCallFailure.Busy, refused.Reason);
        Assert.False(created);
        MetricCollector.Measurement measurement = Assert.Single(collector.For("hpd.calls.refused"));
        Assert.Equal(AudioCallRefusalReasons.HostFull, measurement.Tags["reason"]);
        Assert.Equal("sip:telnyx", measurement.Tags["route"]);
    }

    [Fact]
    public async Task MaxCalls_IsExposed_SoFrontEndsCanRefuseBeforeSetup()
    {
        await using var limited = new AudioCallHost((call, ct) => Task.CompletedTask, new AudioCallHostOptions { MaxCalls = 3 });
        await using var unlimited = new AudioCallHost((call, ct) => Task.CompletedTask);

        Assert.Equal(3, limited.MaxCalls);
        Assert.Null(unlimited.MaxCalls);
    }

    [Fact]
    public void Options_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioCallHost((_, _) => Task.CompletedTask, new AudioCallHostOptions { MaxCalls = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioCallHost((_, _) => Task.CompletedTask, new AudioCallHostOptions { HandlerStart = (AudioCallHandlerStart)5 }));
        Assert.Throws<ArgumentNullException>(() => new AudioCallHost((AudioCallHandler)null!));
        Assert.Throws<ArgumentNullException>(() => new AudioCallHost((IAudioCallHandler)null!));
        Assert.Throws<ArgumentNullException>(() => new AudioCallHost((Func<AudioCall, (AudioCallHandler, IAsyncDisposable?)>)null!));
    }

    [Fact]
    public async Task Admission_ASlowCreate_DoesNotDelayAnotherAdmission()
    {
        await using var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct), new AudioCallHostOptions { MaxCalls = 10 });
        var release = new TaskCompletionSource();

        Task<TestCall> slow = host.AdmitAsync("slow", "test", async _ =>
        {
            await release.Task;
            return new TestCall("slow");
        });
        Assert.False(slow.IsCompleted);

        TestCall fast = await host.AdmitAsync("fast", "test", _ => Task.FromResult(new TestCall("fast"))).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("fast", fast.Id);
        Assert.True(host.TryGetCall("fast", out _));
        Assert.False(host.TryGetCall("slow", out _));
        release.SetResult();
        await slow.WaitAsync(Timeout);
        Assert.True(host.TryGetCall("slow", out _));
    }

    [Fact]
    public async Task Admission_AReservedId_IsInvisibleUntilCreated_AndRefusedForASecondAdmission()
    {
        await using var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var release = new TaskCompletionSource();
        Task<TestCall> first = host.AdmitAsync("c1", "test", async _ =>
        {
            await release.Task;
            return new TestCall("c1");
        });

        Assert.False(host.TryGetCall("c1", out _));
        Assert.Equal(0, host.ActiveCalls);
        AudioCallException duplicate = await Assert.ThrowsAsync<AudioCallException>(() => host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1"))));
        Assert.Equal(AudioCallFailure.InvalidState, duplicate.Reason);

        release.SetResult();
        await first.WaitAsync(Timeout);
        Assert.True(host.TryGetCall("c1", out _));
    }

    [Fact]
    public async Task Admission_ACreateThatThrows_ReleasesItsReservation()
    {
        await using var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct), new AudioCallHostOptions { MaxCalls = 1 });

        await Assert.ThrowsAsync<IOException>(() => host.AdmitAsync<TestCall>("c1", "test", _ => throw new IOException("no port")));
        await Assert.ThrowsAsync<IOException>(() => host.AdmitAsync<TestCall>("c1", "test", async _ =>
        {
            await Task.Yield();
            throw new IOException("no port");
        }));

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        Assert.Equal("c1", call.Id);
    }

    [Fact]
    public async Task Admission_ACreatedCallWithAnotherId_IsDisposedAndRefused()
    {
        await using var host = new AudioCallHost((call, ct) => Task.CompletedTask, new AudioCallHostOptions { MaxCalls = 1 });
        var wrong = new TestCall("other");

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.AdmitAsync("c1", "test", _ => Task.FromResult(wrong)));

        Assert.True(wrong.ClosedMedia);
        await host.AdmitAsync("c2", "test", _ => Task.FromResult(new TestCall("c2")));
    }

    [Fact]
    public async Task Admission_MaxCallsHolds_Under200ParallelAdmissions()
    {
        const int max = 25;
        await using var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct), new AudioCallHostOptions { MaxCalls = max });
        int concurrentCreates = 0;
        int peakCreates = 0;

        Task<TestCall>[] admissions = Enumerable.Range(0, 200).Select(i => Task.Run(() => host.AdmitAsync($"c{i}", "test", async _ =>
        {
            int now = Interlocked.Increment(ref concurrentCreates);
            InterlockedMax(ref peakCreates, now);
            await Task.Delay(Random.Shared.Next(1, 20));
            Interlocked.Decrement(ref concurrentCreates);
            return new TestCall($"c{i}");
        }))).ToArray();

        int admitted = 0;
        int busy = 0;
        foreach (Task<TestCall> admission in admissions)
        {
            try
            {
                await admission.WaitAsync(Timeout);
                admitted++;
            }
            catch (AudioCallException exception) when (exception.Reason == AudioCallFailure.Busy)
            {
                busy++;
            }
        }

        Assert.Equal(max, admitted);
        Assert.Equal(200 - max, busy);
        Assert.Equal(max, host.ActiveCalls);
        Assert.True(peakCreates <= max, $"{peakCreates} creates ran at once.");
        Assert.True(peakCreates > 1, "Creates ran one at a time; admission holds a lock across create.");
    }

    [Fact]
    public async Task Dispose_DuringACreate_WaitsForIt_AndEndsThatCallWithHostStopped()
    {
        var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Task<TestCall> admission = host.AdmitAsync("c1", "test", async _ =>
        {
            entered.SetResult();
            await release.Task;
            return new TestCall("c1");
        });
        await entered.Task.WaitAsync(Timeout);

        Task disposing = host.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(disposing.IsCompleted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.AdmitAsync("c2", "test", _ => Task.FromResult(new TestCall("c2"))));

        release.SetResult();
        TestCall call = await admission.WaitAsync(Timeout);
        await disposing.WaitAsync(Timeout);

        Assert.Equal(AudioCallEnd.HostStopped, call.End);
        Assert.Equal(AudioCallState.Closed, call.State);
        Assert.Equal(0, host.ActiveCalls);
    }

    [Fact]
    public async Task EndAsync_UsesTheGivenReason_AndDisposingTheHostStopsTheRest()
    {
        var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        TestCall first = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        TestCall second = await host.AdmitAsync("c2", "test", _ => Task.FromResult(new TestCall("c2")));
        first.Connect();
        second.Connect();

        await host.EndAsync("c1", AudioCallEnd.RemoteHungUp).AsTask().WaitAsync(Timeout);
        await host.DisposeAsync().AsTask().WaitAsync(Timeout);

        Assert.Equal(AudioCallEnd.RemoteHungUp, first.End);
        Assert.Equal(AudioCallEnd.HostStopped, second.End);
        Assert.Equal(0, host.ActiveCalls);
        Assert.True(host.IsDisposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.AdmitAsync("c3", "test", _ => Task.FromResult(new TestCall("c3"))));
    }

    [Fact]
    public async Task AdmittingARunningId_IsRefusedAsInvalidState()
    {
        await using var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));

        AudioCallException refused = await Assert.ThrowsAsync<AudioCallException>(() =>
            host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1"))));

        Assert.Equal(AudioCallFailure.InvalidState, refused.Reason);
    }

    [Fact]
    public async Task HandlerFactory_RunsPerCallThatStartsItsHandler_AndItsScopeIsDisposedAfterTheCallAndHandler()
    {
        int created = 0;
        var scopes = new List<TestScope>();
        var handlerReturned = new TaskCompletionSource();
        var host = new AudioCallHost(call =>
        {
            Interlocked.Increment(ref created);
            var scope = new TestScope();
            lock (scopes)
            {
                scopes.Add(scope);
            }

            return (async (c, ct) =>
            {
                try
                {
                    await Task.Delay(System.Threading.Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    Assert.False(scope.Disposed);
                    handlerReturned.TrySetResult();
                }
            }, scope);
        });

        TestCall connected = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        TestCall failed = await host.AdmitAsync("c2", "test", _ => Task.FromResult(new TestCall("c2")));
        failed.FailWith(AudioCallFailure.Declined);
        connected.Connect();
        await Wait.UntilAsync(() => Volatile.Read(ref created) == 1);

        await host.EndAsync("c1", AudioCallEnd.RemoteHungUp);
        await handlerReturned.Task.WaitAsync(Timeout);
        await Wait.UntilAsync(() => scopes[0].Disposed);
        await host.DisposeAsync();

        Assert.Equal(1, created);
        Assert.Single(scopes);
    }

    [Fact]
    public async Task HandlerFactory_ThatThrows_EndsTheCallAsHandlerFaulted()
    {
        var reported = new TaskCompletionSource<Exception>();
        await using var host = new AudioCallHost(
            call => throw new InvalidOperationException("no service"),
            new AudioCallHostOptions { HandlerFailed = (_, exception) => reported.TrySetResult(exception) });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        call.Connect();

        Assert.Equal("no service", (await reported.Task.WaitAsync(Timeout)).Message);
        await Wait.UntilAsync(() => call.State == AudioCallState.Closed);
        Assert.Equal(AudioCallEnd.HandlerFaulted, call.End);
    }

    [Fact]
    public async Task AudioCallHandlerInterface_HandlesEachCall()
    {
        var handler = new CountingHandler();
        await using var host = new AudioCallHost(handler);

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        call.Connect();
        await call.WaitForEndAsync().WaitAsync(Timeout);

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Metrics_RecordActiveAdmittedEndedAndDurations_WithBoundedTags()
    {
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters);
        var clock = new TestTimeProvider();
        var release = new TaskCompletionSource();
        await using var host = new AudioCallHost(
            async (call, ct) => await release.Task,
            new AudioCallHostOptions { MeterFactory = meters, TimeProvider = clock });
        var identity = new AudioCallIdentity("sip:acme", new AudioCallParty { Number = "+15551234567" });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1", identity, direction: AudioCallDirection.Outbound) { Dropped = 7 }));
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        call.Connect();
        await Wait.UntilAsync(() => collector.For("hpd.call.setup.duration").Count == 1);
        clock.Advance(TimeSpan.FromSeconds(10));
        release.SetResult();
        await Wait.UntilAsync(() => collector.For("hpd.calls.ended").Count == 1);

        Assert.Equal([1.0, -1.0], collector.For("hpd.calls.active").Select(m => m.Value));
        MetricCollector.Measurement admitted = Assert.Single(collector.For("hpd.calls.admitted"));
        Assert.Equal("sip:acme", admitted.Tags["route"]);
        Assert.Equal("outbound", admitted.Tags["direction"]);
        MetricCollector.Measurement setup = Assert.Single(collector.For("hpd.call.setup.duration"));
        Assert.Equal(1.5, setup.Value, 3);
        Assert.Equal("connected", setup.Tags["outcome"]);
        MetricCollector.Measurement ended = Assert.Single(collector.For("hpd.calls.ended"));
        Assert.Equal("hung_up", ended.Tags["end"]);
        Assert.Equal("none", ended.Tags["failure"]);
        MetricCollector.Measurement duration = Assert.Single(collector.For("hpd.call.duration"));
        Assert.Equal(11.5, duration.Value, 3);
        Assert.Equal(7, Assert.Single(collector.For("hpd.call.audio.packets.lost")).Value);

        var allowed = new HashSet<string> { "route", "direction", "end", "failure", "outcome", "reason" };
        Assert.All(collector.Measurements, m =>
        {
            Assert.All(m.Tags.Keys, key => Assert.Contains(key, allowed));
            Assert.All(m.Tags.Values, value => Assert.DoesNotContain("555", value?.ToString() ?? string.Empty, StringComparison.Ordinal));
            Assert.All(m.Tags.Values, value => Assert.NotEqual("c1", value));
        });
    }

    [Fact]
    public async Task Metrics_AFailedSetup_RecordsTheFailureAsOutcome()
    {
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters);
        await using var host = new AudioCallHost((call, ct) => Task.CompletedTask, new AudioCallHostOptions { MeterFactory = meters });

        TestCall call = await host.AdmitAsync("c1", "test", _ => Task.FromResult(new TestCall("c1")));
        call.FailWith(AudioCallFailure.RemoteBusy);
        await Wait.UntilAsync(() => collector.For("hpd.calls.ended").Count == 1);

        Assert.Equal("remote_busy", Assert.Single(collector.For("hpd.call.setup.duration")).Tags["outcome"]);
        MetricCollector.Measurement ended = Assert.Single(collector.For("hpd.calls.ended"));
        Assert.Equal("failed", ended.Tags["end"]);
        Assert.Equal("remote_busy", ended.Tags["failure"]);
        Assert.Empty(collector.For("hpd.call.audio.packets.lost"));
    }

    [Fact]
    public void Metrics_TheSameFactory_GivesTheSameInstruments_OnTheNamedMeter()
    {
        using var meters = new TestMeterFactory();

        AudioCallMetrics first = AudioCallMetrics.Get(meters);
        AudioCallMetrics second = AudioCallMetrics.Get(meters);

        Assert.Same(first, second);
        Assert.Equal("HPD.RealtimeMedia", first.Meter.Name);
        Assert.Same(AudioCallMetrics.Get(null), AudioCallMetrics.Get(null));
        Assert.Equal("HPD.RealtimeMedia", AudioCallDiagnostics.GetMeter(null).Name);
        Assert.Equal("HPD.RealtimeMedia", AudioCallDiagnostics.ActivitySource.Name);
    }

    [Theory]
    [InlineData(AudioCallEnd.HungUp, "hung_up")]
    [InlineData(AudioCallEnd.RemoteHungUp, "remote_hung_up")]
    [InlineData(AudioCallEnd.Failed, "failed")]
    [InlineData(AudioCallEnd.HandlerFaulted, "handler_faulted")]
    [InlineData(AudioCallEnd.HostStopped, "host_stopped")]
    [InlineData(AudioCallEnd.Rejected, "rejected")]
    [InlineData(AudioCallEnd.Transferred, "transferred")]
    public void Metrics_EndNames_AreSnakeCase(AudioCallEnd end, string name) => Assert.Equal(name, AudioCallMetrics.EndName(end));

    [Fact]
    public void Metrics_FailureNames_MatchTheWireNames()
    {
        foreach (AudioCallFailure failure in Enum.GetValues<AudioCallFailure>())
        {
            string wire = System.Text.Json.JsonSerializer.Serialize(failure, CallsJsonContext.Default.AudioCallFailure).Trim('"');
            Assert.Equal(wire, AudioCallMetrics.FailureName(failure));
        }
    }

    [Fact]
    public async Task Tracing_StartsACallSetupSpan_AndEndsItWithTheOutcome()
    {
        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AudioCallDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (stopped)
                {
                    stopped.Add(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        string id = "trace-" + Guid.NewGuid().ToString("N");
        await using var host = new AudioCallHost((call, ct) => Task.CompletedTask);

        TestCall call = await host.AdmitAsync(id, "test", _ => Task.FromResult(new TestCall(id, new AudioCallIdentity("twilio"))));
        Assert.NotEqual(default, call.SetupActivityContext);
        Assert.NotEqual(call.SetupActivityContext, Activity.Current?.Context ?? default);
        call.Connect();
        await Wait.UntilAsync(() =>
        {
            lock (stopped)
            {
                return stopped.Any(a => Equals(a.GetTagItem("hpd.call.id"), id));
            }
        });

        Activity setup;
        lock (stopped)
        {
            setup = stopped.Single(a => Equals(a.GetTagItem("hpd.call.id"), id));
        }

        Assert.Equal("call.setup", setup.OperationName);
        Assert.Equal("twilio", setup.GetTagItem("hpd.call.route"));
        Assert.Equal("inbound", setup.GetTagItem("hpd.call.direction"));
        Assert.Equal("connected", setup.GetTagItem("hpd.call.outcome"));
        Assert.Equal(call.SetupActivityContext.SpanId, setup.SpanId);
    }

    [Fact]
    public async Task OutboundAudio_DropsBeforeConnected_AndRefusesAfterClose()
    {
        var call = new TestCall("c1");
        var frame = new AudioFrame { Data = new byte[320], Format = TestCall.Pcm8k, SamplesPerChannel = 160 };

        Assert.True(call.OutboundAudio.TryWrite(frame));
        await call.HangUpAsync();

        Assert.False(call.OutboundAudio.TryWrite(frame));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private static async Task<List<AudioCallState>> ReadAllAsync(AudioCall call)
    {
        var states = new List<AudioCallState>();
        await foreach (AudioCallState state in call.ReadStateChangesAsync())
        {
            states.Add(state);
        }

        return states;
    }

    private sealed class TestScope : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingHandler : IAudioCallHandler
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public Task HandleAsync(AudioCall call, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(AudioCallFailure))]
internal sealed partial class CallsJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
