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

    public static async Task<Evidence<T>> Run<T>(Func<Task<T>> call, Deadline deadline, CancellationToken ct)
    {
        var budget = deadline.Remaining < PerCall ? deadline.Remaining : PerCall;
        if (budget <= TimeSpan.Zero) return Evidence<T>.Unknown("deadline expired");
        try
        {
            return Evidence<T>.Known(await call().WaitAsync(budget, ct).ConfigureAwait(false));
        }
        catch (DBusErrorReplyException e) when (IsAbsence(e.ErrorName))
        {
            return Evidence<T>.Absent(Short(e.ErrorName));
        }
        catch (DBusErrorReplyException e) when (IsGone(e.ErrorName))
        {
            return Evidence<T>.Absent("gone");
        }
        catch (DBusErrorReplyException e)
        {
            return Evidence<T>.Unknown(Short(e.ErrorName));
        }
        catch (TimeoutException)
        {
            return Evidence<T>.Unknown("timeout");
        }
        catch (DBusConnectionClosedException)
        {
            return Evidence<T>.Unknown("connection closed");
        }
    }

    private static bool IsAbsence(string name) => name is
        "org.freedesktop.DBus.Error.UnknownMethod" or
        "org.freedesktop.DBus.Error.UnknownInterface" or
        "org.freedesktop.DBus.Error.UnknownProperty" or
        "org.freedesktop.DBus.Error.NotSupported";

    private static bool IsGone(string name) => name is
        "org.freedesktop.DBus.Error.UnknownObject" or
        "org.freedesktop.DBus.Error.ServiceUnknown" or
        "org.freedesktop.DBus.Error.NameHasNoOwner";

    private static string Short(string errorName) => errorName.StartsWith("org.freedesktop.DBus.Error.", StringComparison.Ordinal)
        ? errorName["org.freedesktop.DBus.Error.".Length..]
        : errorName;
}
