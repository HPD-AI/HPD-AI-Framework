#nullable enable

namespace HPD.Calls;

/// <summary>
/// The calls one front end admits into a <see cref="CallHost"/> (<see cref="CallHost.CreateGroup"/>), so that stopping the
/// front end ends exactly its calls and returns once the host has reported each of them.
/// </summary>
/// <remarks>
/// A call stays in its group until the host has reported its end (<see cref="CallHostOptions.CallEnded"/>), also after it
/// has left the host's running calls, so a front end keeps no list of its own for this. The host's
/// <see cref="CallHostOptions.MaxCalls"/>, ids, and handler apply to a group's calls as to any other.
/// </remarks>
public sealed class CallGroup
{
    private readonly CallHost host;

    internal CallGroup(CallHost host) => this.host = host;

    // Guarded by the host's lock.
    internal bool Closed { get; set; }

    internal int Creating { get; set; }

    internal TaskCompletionSource? Created { get; set; }

    /// <summary>Gets the number of the group's calls in progress.</summary>
    public int ActiveCalls => host.CountActive(this);

    /// <summary>
    /// Admits a call into the host as part of this group; see
    /// <see cref="CallHost.AdmitAsync{TCall}(string, string, Func{CancellationToken, Task{TCall}}, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The group has been ended, or the host disposed.</exception>
    public Task<TCall> AdmitAsync<TCall>(string id, string route, Func<CancellationToken, Task<TCall>> create, CancellationToken cancellationToken = default)
        where TCall : Call =>
        host.AdmitAsync(id, route, create, handler: null, this, cancellationToken);

    /// <summary>
    /// Admits a call into the host as part of this group, with its own handler; see
    /// <see cref="CallHost.AdmitAsync{TCall}(string, string, Func{CancellationToken, Task{TCall}}, CallHandler, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The group has been ended, or the host disposed.</exception>
    public Task<TCall> AdmitAsync<TCall>(string id, string route, Func<CancellationToken, Task<TCall>> create, CallHandler? handler, CancellationToken cancellationToken = default)
        where TCall : Call =>
        host.AdmitAsync(id, route, create, handler, this, cancellationToken);

    /// <summary>
    /// Ends the group: it admits no more calls, and each of its calls ends with <paramref name="reason"/>. Calls still being
    /// created are waited for and ended the same way. It returns once the host has reported the end of every call of the
    /// group, including calls that were already ending, which keep their reason.
    /// </summary>
    public ValueTask EndAsync(CallEnd reason) => host.EndAsync(this, reason);
}
