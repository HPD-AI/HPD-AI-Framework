#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// The dedicated background thread of one direction (design section 7): encode and decode calls block for milliseconds,
/// which the thread pool must not see. It sleeps on a signal that <see cref="Signal"/> and a timer of the provider raise,
/// and runs a step's due work. Waking allocates nothing.
/// </summary>
internal sealed class VideoPipelineThread
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan LastRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ToldAgainAfter = TimeSpan.FromSeconds(10);

    private readonly IVideoPipelineStep step;
    private readonly TimeProvider time;
    private readonly Action close;
    private readonly Action<Exception> failed;
    private readonly object gate = new();
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread thread;
    private ITimer? timer;
    private bool signalled;
    private bool expired;
    private volatile bool stopping;

    /// <param name="step">The work.</param>
    /// <param name="time">The clock of the step's timestamps.</param>
    /// <param name="name">The thread's name.</param>
    /// <param name="close">Runs on the thread after its last step: what the thread owns is disposed there.</param>
    /// <param name="failed">
    /// A step threw; the thread goes on, and tries the step again after 10 ms, doubling up to a second while it keeps
    /// throwing. A signal tries it at once after one failure; after more, only the time does, so that a step that always
    /// throws cannot spin. It is called at most once in ten seconds.
    /// </param>
    public VideoPipelineThread(IVideoPipelineStep step, TimeProvider time, string name, Action close, Action<Exception> failed)
    {
        this.step = step;
        this.time = time;
        this.close = close;
        this.failed = failed;
        thread = new Thread(Run) { IsBackground = true, Name = name };
    }

    /// <summary>Completes when the thread has done everything.</summary>
    public Task Ended => ended.Task;

    /// <summary>Gets a value indicating whether the caller is this thread.</summary>
    public bool IsCurrent => Thread.CurrentThread == thread;

    /// <summary>Starts the thread. What can fail, fails here, on the caller's thread.</summary>
    public void Start()
    {
        timer = time.CreateTimer(static state => ((VideoPipelineThread)state!).Expire(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            thread.Start();
        }
        catch
        {
            timer.Dispose();
            throw;
        }
    }

    /// <summary>Makes the thread look at its work.</summary>
    public void Signal()
    {
        lock (gate)
        {
            signalled = true;
            Monitor.Pulse(gate);
        }
    }

    /// <summary>Makes the thread end after the step it is in.</summary>
    public void Stop()
    {
        stopping = true;
        Signal();
    }

    private void Expire()
    {
        lock (gate)
        {
            expired = true;
            Monitor.Pulse(gate);
        }
    }

    private void Run()
    {
        TimeSpan retry = TimeSpan.Zero;
        int failures = 0;
        long? told = null;
        try
        {
            while (!stopping)
            {
                TimeSpan delay = Timeout.InfiniteTimeSpan;
                try
                {
                    long? next = step.Step();
                    failures = 0;
                    if (next is { } due)
                    {
                        long now = time.GetTimestamp();
                        if (due <= now)
                        {
                            continue;
                        }

                        // Timers count in milliseconds: rounded up, so that the step is not called early and again.
                        delay = TimeSpan.FromMilliseconds(Math.Ceiling(time.GetElapsedTime(now, due).TotalMilliseconds));
                    }
                }
                catch (Exception exception)
                {
                    // Not by the run of failures: a step with nothing due yet ends a run without anything having come right.
                    if (told is not { } last || time.GetElapsedTime(last) >= ToldAgainAfter)
                    {
                        told = time.GetTimestamp();
                        failed(exception);
                    }

                    retry = failures == 0 ? FirstRetry : retry + retry < LastRetry ? retry + retry : LastRetry;
                    failures++;
                    delay = retry;
                }

                lock (gate)
                {
                    expired = false;
                }

                timer!.Change(delay, Timeout.InfiniteTimeSpan);
                lock (gate)
                {
                    while (!stopping && !expired && !(signalled && failures < 2))
                    {
                        Monitor.Wait(gate);
                    }

                    signalled = false;
                }
            }
        }
        finally
        {
            timer!.Dispose();
            try
            {
                close();
            }
            catch (Exception exception)
            {
                failed(exception);
            }

            ended.SetResult();
        }
    }
}
