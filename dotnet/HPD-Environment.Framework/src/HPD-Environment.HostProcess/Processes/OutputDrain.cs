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
        for (int turn = 0; turn < Turns && !read.IsCompleted; turn++)
            await Task.WhenAny(read, Task.Delay(time / Turns, clock ?? TimeProvider.System)).ConfigureAwait(false);
        if (!read.IsCompleted)
            return false;
        await read.ConfigureAwait(false);
        return true;
    }
}
