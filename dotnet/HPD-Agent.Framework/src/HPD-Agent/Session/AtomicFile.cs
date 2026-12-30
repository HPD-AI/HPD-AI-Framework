namespace HPD.Agent;

/// <summary>Replaces a file by moving a finished one over it.</summary>
internal static class AtomicFile
{
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);

    // Under a second in all.
    private static readonly int[] RetryDelaysMilliseconds = [10, 20, 50, 100, 200, 400];

    /// <summary>
    /// Moves <paramref name="temporary"/> over <paramref name="path"/>, or deletes it when that fails. Windows refuses
    /// the move while anything has the target open, such as a virus scanner looking at the last write, so there it is
    /// tried again a few times.
    /// </summary>
    public static Task ReplaceAsync(string temporary, string path, CancellationToken cancellationToken) =>
        ReplaceAsync(
            temporary,
            path,
            static (from, to) => File.Move(from, to, overwrite: true),
            OperatingSystem.IsWindows(),
            cancellationToken);

    internal static async Task ReplaceAsync(
        string temporary,
        string path,
        Action<string, string> move,
        bool retry,
        CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    move(temporary, path);
                    return;
                }
                catch (Exception exception) when (
                    retry && attempt < RetryDelaysMilliseconds.Length &&
                    (exception is UnauthorizedAccessException or IOException) &&
                    (exception.HResult is AccessDenied or SharingViolation))
                {
                }

                await Task.Delay(RetryDelaysMilliseconds[attempt], cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>Deletes a file nothing needs any more; a failure doesn't hide the one that led here.</summary>
    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
