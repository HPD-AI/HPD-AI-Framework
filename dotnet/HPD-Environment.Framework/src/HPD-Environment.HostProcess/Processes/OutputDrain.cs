namespace HPD.Environment.HostProcess;

/// <summary>Waits for the rest of a program's output once it has ended.</summary>
internal static class OutputDrain
{
    private const int Turns = 10;

    /// <summary>
    /// Whether all of it was read in this time. Something the program started can keep its output open for ever, so the wait has an end. It is
    /// counted in turns and not by the clock: an application that stands still, or has no thread free, for longer than the whole time has not
    /// read what is there yet, and would lose it.
    /// </summary>
    public static async Task<bool> WaitAsync(Task read, TimeSpan time, TimeProvider? clock = null)
    {
        if (time != Timeout.InfiniteTimeSpan)
        {
            // In whole milliseconds, as a wait is, and not less than was asked for.
            var turn = TimeSpan.FromMilliseconds(Math.Ceiling(time.TotalMilliseconds / Turns));
            for (int i = 0; i < Turns && !read.IsCompleted; i++)
                await Task.WhenAny(read, Task.Delay(turn, clock ?? TimeProvider.System)).ConfigureAwait(false);
            if (!read.IsCompleted)
                return false;
        }

        await read.ConfigureAwait(false);
        return true;
    }
}
