using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// Runs one D-Bus call within the deadline and classifies the result as evidence:
/// an interface or method the object does not have is Absent (an answer); a
/// destroyed object is Absent("gone"); a timeout, a lost connection or anything
/// unclassified is Unknown, never a guess (lessons ledger E1, P2).
/// </summary>
internal static class AtspiCall
{
    /// <summary>Upper bound for a single call, inside any longer deadline.</summary>
    public static readonly TimeSpan PerCall = TimeSpan.FromSeconds(3);

    /// <summary>The reason of an unknown that was not answered in time.</summary>
    public const string TimedOut = "timeout";

    private static long _timeouts;

    /// <summary>How many calls, to any app, were waited for the whole of <see cref="PerCall"/> in vain. When it grows, an app may have stopped answering.</summary>
    public static long Timeouts => Volatile.Read(ref _timeouts);

    public static async Task<Evidence<T>> Run<T>(Func<Task<T>> call, Deadline deadline, CancellationToken ct)
    {
        var budget = deadline.Remaining < PerCall ? deadline.Remaining : PerCall;
        if (budget <= TimeSpan.Zero) return Evidence<T>.Unknown("deadline expired");
        try
        {
            return Evidence<T>.Known(await call().WaitAsync(budget, ct).ConfigureAwait(false));
        }
        catch (DBusErrorReplyException e)
        {
            // How a D-Bus error reads as evidence comes from the spec (errors.atspi).
            return Evidence.FromNativeError<T>(NativeErrors.Atspi(e.ErrorName), Short(e.ErrorName));
        }
        catch (TimeoutException)
        {
            if (budget == PerCall) Interlocked.Increment(ref _timeouts);
            return Evidence<T>.Unknown(TimedOut);
        }
        catch (DBusConnectionClosedException)
        {
            return Evidence<T>.Unknown("connection closed");
        }
    }

    private static string Short(string errorName) => errorName.StartsWith("org.freedesktop.DBus.Error.", StringComparison.Ordinal)
        ? errorName["org.freedesktop.DBus.Error.".Length..]
        : errorName;
}
