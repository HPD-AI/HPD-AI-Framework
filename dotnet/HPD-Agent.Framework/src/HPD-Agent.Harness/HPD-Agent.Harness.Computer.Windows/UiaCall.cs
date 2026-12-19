using System.Runtime.Versioning;
using Windows.Win32;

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

    private const uint RPC_E_DISCONNECTED = 0x80010108;
    private const uint RPC_S_SERVER_UNAVAILABLE = 0x800706BA;
    private const uint CO_E_OBJNOTCONNECTED = 0x800401FD;
    private const uint E_NOTIMPL = 0x80004001;
    private const uint E_NOINTERFACE = 0x80004002;
    private const uint COR_E_TIMEOUT = 0x80131505;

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
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Classify<T>(e.HResult);
        }
    }

    internal static Evidence<T> Classify<T>(int hresult) => unchecked((uint)hresult) switch
    {
        PInvoke.UIA_E_ELEMENTNOTAVAILABLE or RPC_E_DISCONNECTED or RPC_S_SERVER_UNAVAILABLE or CO_E_OBJNOTCONNECTED => Evidence<T>.Absent("gone"),
        PInvoke.UIA_E_NOTSUPPORTED or E_NOTIMPL or E_NOINTERFACE => Evidence<T>.Absent("not supported"),
        PInvoke.UIA_E_ELEMENTNOTENABLED => Evidence<T>.Absent("not enabled"),
        PInvoke.UIA_E_INVALIDOPERATION => Evidence<T>.Absent("invalid operation"),
        PInvoke.UIA_E_TIMEOUT or COR_E_TIMEOUT => Evidence<T>.Unknown("timeout"),
        var hr => Evidence<T>.Unknown($"HRESULT 0x{hr:X8}"),
    };
}
