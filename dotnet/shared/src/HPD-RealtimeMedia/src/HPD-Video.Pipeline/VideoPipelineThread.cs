#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// The dedicated background thread of one direction (design section 7): encode and decode calls block for milliseconds,
/// which the thread pool must not see. It sleeps on a signal that <see cref="Signal"/> and a timer of the provider raise,
/// and runs a step's due work. Waking allocates nothing.
/// </summary>
internal sealed class VideoPipelineThread
{
    private readonly IVideoPipelineStep step;
    private readonly TimeProvider time;
    private readonly Action close;
    private readonly Action<Exception> failed;
    private readonly object gate = new();
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread thread;
    private bool signalled;
    private volatile bool stopping;

    /// <param name="step">The work.</param>
    /// <param name="time">The clock of the step's timestamps.</param>
    /// <param name="name">The thread's name.</param>
    /// <param name="close">Runs on the thread after its last step: what the thread owns is disposed there.</param>
    /// <param name="failed">A step threw; the thread goes on.</param>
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

    public void Start() => thread.Start();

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

    private void Run()
    {
        ITimer timer = time.CreateTimer(static state => ((VideoPipelineThread)state!).Signal(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            while (!stopping)
            {
                TimeSpan delay = Timeout.InfiniteTimeSpan;
                try
                {
                    if (step.Step() is { } due)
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
                    failed(exception);
                }

                timer.Change(delay, Timeout.InfiniteTimeSpan);
                lock (gate)
                {
                    while (!signalled && !stopping)
                    {
                        Monitor.Wait(gate);
                    }

                    signalled = false;
                }
            }
        }
        finally
        {
            timer.Dispose();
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
