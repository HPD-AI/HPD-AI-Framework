#nullable enable

using System.Collections.Concurrent;
using System.Globalization;
using HPD.Media.Sip.Tests.Transport;
using Xunit.Abstractions;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>Runs the stress tests alone: their quiescence checks read the shared thread pool.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SipStressCollection
{
    public const string Name = "SIP stress";
}

/// <summary>
/// The stress test of design section 15, risk 2: thousands of calls between two full stacks over the loop network with
/// random loss, reordering, and duplication on fake time. Every session must terminate, and afterwards no transaction,
/// dialog, session, or timer may be left. The calls mix the shapes real traffic has: answered calls ended by either side
/// after a hold time, calls answered at once, calls rejected before any session, and calls the caller cancels while
/// ringing. Impairments are drawn from each packet's identity (<see cref="SipLoopNetwork.ImpairByPacketIdentity"/>), so a
/// seed fixes the fate of every packet whatever order the executors send in; which retransmissions exist still depends
/// on how pool threads interleave within one fake-time step. Set <c>HPD_SIP_STRESS_CALLS</c> to run a bigger version.
/// </summary>
[Collection(SipStressCollection.Name)]
public sealed class SipStackStressTests(ITestOutputHelper output)
{
    private const int DefaultCalls = 10_000;

    [Fact]
    public async Task TenThousandImpairedCallsAllTerminateAndLeaveNothingBehind()
    {
        int calls = int.TryParse(Environment.GetEnvironmentVariable("HPD_SIP_STRESS_CALLS"), NumberStyles.None, CultureInfo.InvariantCulture, out int configured) && configured > 0
            ? configured
            : DefaultCalls;
        long wallStart = Environment.TickCount64;
        StressResult result = await StressRun.RunAsync(seed: 20261129, calls);
        output.WriteLine($"{result} in {Environment.TickCount64 - wallStart} ms");

        Assert.Equal(calls, result.CallerSessions);
        Assert.True(result.Connected > calls / 2, $"Only {result.Connected} of {calls} calls connected.");
        Assert.True(result.Cancelled > 0 && result.Rejected > 0, result.ToString());
    }

    private sealed record StressResult(
        int CallerSessions,
        int CalleeSessions,
        int Connected,
        int Cancelled,
        int Rejected,
        long DroppedPackets,
        string CallerCauses);

    /// <summary>One stress run: launches the calls, drives fake time, and checks the stacks are empty afterwards.</summary>
    private sealed class StressRun
    {
        private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(20);
        private static readonly TimeSpan LaunchInterval = TimeSpan.FromMilliseconds(2);

        private readonly StackPairHarness h;
        private readonly int calls;
        private readonly object actionsGate = new();
        private readonly PriorityQueue<Action, TimeSpan> actions = new();
        private readonly ConcurrentBag<SipInviteSession> callerSessions = [];
        private readonly ConcurrentBag<SipInviteSession> calleeSessions = [];
        private readonly ConcurrentQueue<Exception> faults = new();
        private readonly ConcurrentDictionary<Task, byte> operations = new();
        private int launched;
        private int connected;
        private int cancelledOutcomes;
        private int rejectedOutcomes;

        private StressRun(int seed, int calls)
        {
            this.calls = calls;
            h = new StackPairHarness(seed, Configure)
            {
                WallClockLimit = TimeSpan.FromMinutes(5)
            };
            h.Network.KeepLog = false;
            h.Network.ImpairByPacketIdentity = true;
            h.Network.Impairment = new SipLoopImpairment(
                LossRate: 0.05,
                DuplicateRate: 0.05,
                ReorderRate: 0.05,
                Latency: TimeSpan.FromMilliseconds(5),
                ReorderDelay: TimeSpan.FromMilliseconds(40));
            h.Callee.IncomingInvite = OnIncomingInvite;
        }

        private enum Shape
        {
            CallerHangsUp,
            CalleeHangsUp,
            AnsweredAndEndedAtOnce,
            Rejected,
            CancelledWhileRinging
        }

        public static async Task<StressResult> RunAsync(int seed, int calls)
        {
            var run = new StressRun(seed, calls);
            await using (run.h)
            {
                return await run.RunCoreAsync();
            }
        }

        private static SipStackOptions Configure(SipStackOptions options) => options with
        {
            Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(100), T2 = TimeSpan.FromMilliseconds(400), T4 = TimeSpan.FromMilliseconds(500) },
            Limits = new SipLimits
            {
                MaxServerTransactions = 100_000,
                MaxClientTransactions = 100_000,
                MaxDialogs = 100_000,
                NewRequestsPerSecondPerSource = 1_000_000,
                NewRequestBurstPerSource = 10_000_000,
                StatelessErrorsPerSecondPerSource = 1_000_000,
                InboundQueueCapacity = 100_000
            }
        };

        private static Shape ShapeOf(int call) => (call % 10) switch
        {
            <= 4 => Shape.CallerHangsUp,
            5 or 6 => Shape.CalleeHangsUp,
            7 => Shape.AnsweredAndEndedAtOnce,
            8 => Shape.Rejected,
            _ => Shape.CancelledWhileRinging
        };

        private static TimeSpan HoldOf(int call) => TimeSpan.FromMilliseconds(200 + (call * 7919 % 1000));

        private async Task<StressResult> RunCoreAsync()
        {
            int baselineTimers = h.Clock.ArmedTimerCount;
            TimeSpan start = h.Clock.Elapsed;
            await h.RunUntilAsync(
                () => launched == calls && operations.IsEmpty && AllTerminated(),
                TimeSpan.FromSeconds(calls * LaunchInterval.TotalSeconds + 120),
                Step,
                eachStep: () =>
                {
                    LaunchDue(start);
                    RunDueActions();
                });

            // Let every transaction, lingering dialog, and Timer D run out (Timer D is at least 32 s on UDP).
            await h.RunAsync(TimeSpan.FromSeconds(40), TimeSpan.FromMilliseconds(250));
            await h.RunUntilAsync(() => operations.IsEmpty && AllTerminated(), TimeSpan.FromSeconds(30), Step);

            Assert.True(faults.IsEmpty, string.Join(Environment.NewLine, faults.Take(10)));
            foreach (SipStack stack in new[] { h.Caller, h.Callee })
            {
                SipStackStatistics statistics = stack.Statistics;
                Assert.Equal(0, statistics.SessionsActive);
                Assert.Equal(0, statistics.ServerTransactions);
                Assert.Equal(0, statistics.ClientTransactions);
                Assert.Equal(0, statistics.DialogsActive);
                Assert.Equal(statistics.SessionsCreated, Enum.GetValues<SipSessionEndCause>().Sum(statistics.GetSessionsEnded));
            }

            Assert.Equal(calls, h.Caller.Statistics.SessionsCreated);
            Assert.Equal(calleeSessions.Count, h.Callee.Statistics.SessionsCreated);

            // Only the stacks' own housekeeping timers remain armed.
            Assert.Equal(baselineTimers, h.Clock.ArmedTimerCount);

            string causes = string.Join(", ", Enum.GetValues<SipSessionEndCause>()
                .Select(cause => (cause, count: h.Caller.Statistics.GetSessionsEnded(cause)))
                .Where(pair => pair.count > 0)
                .Select(pair => $"{pair.cause}={pair.count}"));
            var result = new StressResult(
                callerSessions.Count,
                calleeSessions.Count,
                connected,
                cancelledOutcomes,
                rejectedOutcomes,
                h.Network.DroppedCount,
                causes);

            await h.DisposeAsync();
            Assert.Equal(0, h.Clock.ArmedTimerCount);
            return result;
        }

        private bool AllTerminated()
        {
            foreach (SipInviteSession session in callerSessions)
            {
                if (session.State != SipInviteSessionState.Terminated)
                {
                    return false;
                }
            }

            foreach (SipInviteSession session in calleeSessions)
            {
                if (session.State != SipInviteSessionState.Terminated)
                {
                    return false;
                }
            }

            return true;
        }

        private void LaunchDue(TimeSpan start)
        {
            while (launched < calls && start + (LaunchInterval * launched) <= h.Clock.Elapsed)
            {
                int call = launched++;
                Shape shape = ShapeOf(call);
                SipInviteSession session = h.Call(
                    FixedDescriptions.Instance,
                    user: $"{shape}-{call.ToString(CultureInfo.InvariantCulture)}",
                    adjust: options => options with { CallId = $"stress-{call.ToString(CultureInfo.InvariantCulture)}@192.0.2.1" });
                callerSessions.Add(session);
                Track(CallAsync(session, call, shape));
                if (shape == Shape.CancelledWhileRinging)
                {
                    After(TimeSpan.FromMilliseconds(150), () => Track(session.CancelAsync(new SipReason("SIP", 487, "Stress cancel")).AsTask()));
                }
            }
        }

        private async Task CallAsync(SipInviteSession session, int call, Shape shape)
        {
            SipInviteOutcome outcome = await session.InviteAsync().ConfigureAwait(false);
            switch (outcome.Kind)
            {
                case SipInviteOutcomeKind.Connected:
                    Interlocked.Increment(ref connected);
                    if (shape == Shape.CallerHangsUp)
                    {
                        After(HoldOf(call), () => Track(session.EndAsync().AsTask()));
                    }
                    else if (shape is Shape.AnsweredAndEndedAtOnce or Shape.CancelledWhileRinging)
                    {
                        // A 2xx that crossed the CANCEL is acknowledged and ended by the session itself; ending again is a no-op.
                        await session.EndAsync().ConfigureAwait(false);
                    }

                    break;
                case SipInviteOutcomeKind.Cancelled:
                    Interlocked.Increment(ref cancelledOutcomes);
                    break;
                case SipInviteOutcomeKind.Rejected:
                    Interlocked.Increment(ref rejectedOutcomes);
                    await session.EndAsync().ConfigureAwait(false);
                    break;
                default:
                    await session.EndAsync().ConfigureAwait(false);
                    break;
            }
        }

        private ValueTask OnIncomingInvite(SipIncomingInvite invite, CancellationToken token)
        {
            string user = invite.Request.RequestUri.User ?? string.Empty;
            int dash = user.LastIndexOf('-');
            Shape shape = Enum.Parse<Shape>(user[..dash]);
            int call = int.Parse(user.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture);
            if (shape == Shape.Rejected)
            {
                Track(invite.RejectAsync(486).AsTask());
                return ValueTask.CompletedTask;
            }

            SipInviteSession session = invite.Accept(FixedDescriptions.Instance);
            calleeSessions.Add(session);
            h.Watch(session);
            Track(AnswerAsync(session, call, shape));
            return ValueTask.CompletedTask;
        }

        private async Task AnswerAsync(SipInviteSession session, int call, Shape shape)
        {
            if (shape == Shape.AnsweredAndEndedAtOnce)
            {
                await session.AcceptAsync().ConfigureAwait(false);
                return;
            }

            await session.SendProvisionalAsync(180).ConfigureAwait(false);
            if (shape == Shape.CancelledWhileRinging)
            {
                // Ring until the caller cancels; the caller ends the session if the CANCEL loses the race.
                After(TimeSpan.FromSeconds(3), () => Track(session.AcceptAsync().AsTask()));
                return;
            }

            await session.AcceptAsync().ConfigureAwait(false);
            if (shape == Shape.CalleeHangsUp)
            {
                After(HoldOf(call), () => Track(session.EndAsync().AsTask()));
            }
        }

        /// <summary>Runs <paramref name="action"/> on the driver once protocol time reaches now + <paramref name="delay"/>.</summary>
        private void After(TimeSpan delay, Action action)
        {
            lock (actionsGate)
            {
                actions.Enqueue(action, h.Clock.Elapsed + delay);
            }
        }

        private void RunDueActions()
        {
            while (true)
            {
                Action? action;
                lock (actionsGate)
                {
                    if (!actions.TryPeek(out action, out TimeSpan due) || due > h.Clock.Elapsed)
                    {
                        return;
                    }

                    actions.Dequeue();
                }

                action();
            }
        }

        private void Track(Task operation)
        {
            operations[operation] = 0;
            _ = operation.ContinueWith(
                completed =>
                {
                    operations.TryRemove(completed, out _);
                    if (completed.Exception?.InnerException is { } failure && !IsExpected(failure))
                    {
                        faults.Enqueue(failure);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Failures the protocol allows under loss: a session ended before the operation ran (cancelled, ACK timeout, a
        /// timeout), or an operation that no longer applies (accepting a cancelled INVITE).
        /// </summary>
        private static bool IsExpected(Exception failure) =>
            failure is SipSessionException or InvalidOperationException or ObjectDisposedException or OperationCanceledException;
    }
}
