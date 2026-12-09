using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace HPD.Agent.Channels;

public sealed partial class AgentChannel
{
    // Cancelled when the channel closes or faults: it ends every read and releases input held for the opened hook.
    private readonly CancellationTokenSource _reads = new();

    /// <summary>
    /// Reads the channel's output: every event in its scope as a <see cref="ChannelOutput"/>, from
    /// <paramref name="from"/>, then live. The scope is the channel's session, or the attached thread and its
    /// descendants. Each call is its own observation, opened when this returns.
    /// </summary>
    /// <remarks>
    /// <para>Every output carries <see cref="ChannelOutput.IsLive"/> and a <see cref="ChannelOutput.Cursor"/>. Read
    /// again after a cursor to resume. A cursor never lands inside a message: inside one, it points before the
    /// message's start, so a resumed read gets the message again from its start.</para>
    /// <para>Closing the channel ends every read: the enumeration completes. A fault in reading, or in a package
    /// binding's handler, ends the channel: every read throws it.</para>
    /// </remarks>
    /// <param name="from">Where to start: <see cref="ThreadSetReadStart.Beginning"/>, <see cref="ThreadSetReadStart.Live"/>, or after a cursor.</param>
    /// <param name="cancellationToken">Stops reading.</param>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    /// <exception cref="ThreadSetObservationFellBehindException">
    /// Thrown while reading, after the outputs already buffered, when the reader fell behind the live events. Only
    /// this read ends; read again after the exception's cursor.
    /// </exception>
    public IAsyncEnumerable<ChannelOutput> ReadOutputAsync(
        ThreadSetReadStart from,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(from);
        ThrowIfClosed();
        var observation = _runtime.Observe(Scope switch
        {
            ChannelScope.Thread attached => ThreadSetScope.Thread(attached.Key),
            _ => ThreadSetScope.Session(Scope.SessionId)
        });
        // A read never enumerated still stops observing when the channel closes.
        var stop = _reads.Token.Register(static state => _ = ((ThreadSetObservation)state!).DisposeAsync(), observation);
        return ReadOutputCoreAsync(observation, stop, from, cancellationToken);
    }

    private async IAsyncEnumerable<ChannelOutput> ReadOutputCoreAsync(
        ThreadSetObservation observation,
        CancellationTokenRegistration stop,
        ThreadSetReadStart from,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var observed = observation.ConfigureAwait(false);
        using var stopping = stop;
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _reads.Token);
        var projector = new ChannelOutputProjector(_owner, _runtime.SessionStore, Key, Scope);
        var deliveries = observation.ReadAsync(from, reading.Token).GetAsyncEnumerator(reading.Token);
        await using var enumerator = deliveries.ConfigureAwait(false);
        while (true)
        {
            ChannelOutput output;
            try
            {
                if (!await deliveries.MoveNextAsync().ConfigureAwait(false))
                    yield break;
                output = await projector.ProjectAsync(deliveries.Current, reading.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (_reads.IsCancellationRequested)
            {
                // The channel closed, or faulted: then every reader throws the fault.
                if (Volatile.Read(ref _fault) is { } fault)
                    ExceptionDispatchInfo.Throw(fault);
                yield break;
            }
            catch (ThreadSetObservationFellBehindException behind)
            {
                // Only this read ends; the channel stays open.
                throw new ThreadSetObservationFellBehindException(projector.Hold(behind.Cursor), behind);
            }
            catch (Exception fault)
            {
                await FaultAsync(fault).ConfigureAwait(false);
                throw;
            }
            yield return output;
        }
    }

    /// <summary>Ends every read of the channel's output.</summary>
    private void EndReads() => _reads.Cancel();
}
