using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>
/// Runs UI Automation work within the deadline and classifies the result as evidence:
/// an unsupported property or pattern is Absent (an answer); an element that no longer
/// exists is Absent("gone"); a timeout or anything unclassified is Unknown, never a guess
/// (lessons ledger E1, P2). UIA's own connection and transaction timeouts bound the
/// worker thread that a timed-out call leaves behind.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static class UiaCall
{
    /// <summary>Upper bound for one call, inside any longer deadline.</summary>
    public static readonly TimeSpan PerCall = TimeSpan.FromSeconds(3);


    public static async Task<Evidence<T>> Run<T>(Func<T> call, Deadline deadline, CancellationToken ct)
    {
        var budget = deadline.Remaining < PerCall ? deadline.Remaining : PerCall;
        if (budget <= TimeSpan.Zero) return Evidence<T>.Unknown("deadline expired");
        try
        {
            // Thread-pool threads are MTA on Windows, as UIA clients should be.
            return Evidence<T>.Known(await Task.Run(call, ct).WaitAsync(budget, ct).ConfigureAwait(false));
        }
        catch (TimeoutException)
        {
            return Evidence<T>.Unknown("timeout");
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Classify<T>(e.HResult);
        }
    }

    /// <summary>A call that stays in this process: a cached answer.</summary>
    public static Evidence<T> Now<T>(Func<T> call)
    {
        try { return Evidence<T>.Known(call()); }
        catch (Exception e) { return Classify<T>(e.HResult); }
    }

    /// <summary>How an HRESULT reads as evidence comes from the spec (errors.uia); unlisted is Unknown.</summary>
    internal static Evidence<T> Classify<T>(int hresult) =>
        Evidence.FromNativeError<T>(NativeErrors.Uia(unchecked((uint)hresult)), $"HRESULT 0x{unchecked((uint)hresult):X8}");
}
