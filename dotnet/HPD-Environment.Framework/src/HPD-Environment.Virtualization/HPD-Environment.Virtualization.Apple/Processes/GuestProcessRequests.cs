namespace HPD.Environment.Virtualization.Apple.Processes;

using System.Globalization;
using HPD.Environment.Contracts;
using HPD.Environment.Virtualization.Apple.Protocol;

/// <summary>What everything has in common that has the guest agent run a process.</summary>
internal static class GuestProcessRequests
{
    /// <summary>What the agent answers when a process has not read its earlier input yet.</summary>
    private const string InputFull = "AppleVirtualization.GuestAgentProcessStdinFull";

    /// <summary>One request is one line to the helper, which takes 128 KiB.</summary>
    private const int MaxInputBytes = 48 * 1024;

    private static readonly TimeSpan LongestPause = TimeSpan.FromMilliseconds(200);

    /// <summary>The guest in which a host runs now, so that nothing reaches the one before a restart.</summary>
    public static AppleVirtualizationProcessHostRoute Route(ResourceRef<RuntimeHost> host, RuntimeHostGenerationStatus generations)
    {
        var (bootId, boot) = ParseGuestBoot(generations.GuestBootGeneration);
        return new AppleVirtualizationProcessHostRoute
        {
            HostId = host.Id.Value,
            HostStartGeneration = checked((ulong)(generations.HostStartGeneration?.Value ?? 0)),
            GuestBootId = bootId,
            GuestBootGeneration = boot,
            GuestAgentGeneration = checked((ulong)(generations.GuestAgentGeneration?.Value ?? 0)),
        };
    }

    /// <summary>Sends input in pieces that fit, and waits while the process does not read. Returns the answer to the last piece, or the first error.</summary>
    public static async ValueTask<AppleVirtualizationHelperEnvelope> SendInputAsync(
        ReadOnlyMemory<byte> bytes, bool close,
        Func<ReadOnlyMemory<byte>, bool, CancellationToken, ValueTask<AppleVirtualizationHelperEnvelope>> send, CancellationToken cancellationToken)
    {
        while (true)
        {
            var piece = bytes[..Math.Min(bytes.Length, MaxInputBytes)];
            bytes = bytes[piece.Length..];
            AppleVirtualizationHelperEnvelope answer;
            for (var pause = new Pause(); ; await pause.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                answer = await send(piece, close && bytes.IsEmpty, cancellationToken).ConfigureAwait(false);
                if (answer.Error?.Code != InputFull)
                    break;
            }

            if (bytes.IsEmpty || answer.ResponseStatus == AppleVirtualizationHelperResponseStatus.Error)
                return answer;
        }
    }

    private static (string? Id, ulong Generation) ParseGuestBoot(GuestBootGeneration? generation)
    {
        string? value = generation?.Value;
        if (string.IsNullOrWhiteSpace(value))
            return (null, 0);
        int separator = value.LastIndexOf(':');
        return ulong.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed)
            ? (separator > 0 ? value[..separator] : null, parsed)
            : (null, 0);
    }

    /// <summary>
    /// Waits a little longer each time. The helper answers one request after the other, so a request must not wait in the guest: every other
    /// process would wait with it.
    /// </summary>
    internal struct Pause()
    {
        private TimeSpan _next = TimeSpan.FromMilliseconds(5);

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            var now = _next;
            _next = now * 1.5 < LongestPause ? now * 1.5 : LongestPause;
            return Task.Delay(now, cancellationToken);
        }
    }
}
