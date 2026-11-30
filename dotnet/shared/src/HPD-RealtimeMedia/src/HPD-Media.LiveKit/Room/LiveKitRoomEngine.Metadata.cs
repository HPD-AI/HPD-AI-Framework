using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit;

internal sealed partial class LiveKitRoomEngine
{
    // ---- loop state: the metadata updates waiting for the server's answer, by request id ----
    private readonly Dictionary<uint, TaskCompletionSource<bool>> metadataRequests = [];
    private uint nextMetadataRequestId;

    /// <summary>
    /// Updates this side's attributes (and name or metadata when given) with <c>UpdateParticipantMetadata</c>, and waits for
    /// the server's <c>RequestResponse</c>: the server answers every such request, refusing it without the
    /// <c>canUpdateOwnMetadata</c> grant or above its size limits.
    /// </summary>
    public async Task UpdateLocalParticipantAsync(IReadOnlyDictionary<string, string>? attributes, string? name, string? metadata, CancellationToken cancellationToken)
    {
        Task<bool> answered = await InvokeAsync(async () =>
        {
            uint requestId = ++nextMetadataRequestId;
            var update = new UpdateParticipantMetadata { RequestId = requestId, Name = name ?? "", Metadata = metadata ?? "" };
            if (attributes is not null)
            {
                foreach ((string key, string value) in attributes)
                {
                    update.Attributes[key] = value;
                }
            }

            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            metadataRequests[requestId] = pending;
            LiveKitLog.MetadataUpdateRequested(logger, requestId, attributes?.Count ?? 0);
            await signal.SendAsync(new SignalRequest { UpdateMetadata = update }).ConfigureAwait(false);
            return pending.Task;
        }, cancellationToken, whenConnected: true).ConfigureAwait(false);

        await answered.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fails the updates still waiting for the server's answer when the membership ends.</summary>
    private void FailMetadataRequests()
    {
        foreach (TaskCompletionSource<bool> pending in metadataRequests.Values)
        {
            pending.TrySetException(new ObjectDisposedException(nameof(LiveKitRoomConnection), "The room membership ended before the server answered the update."));
        }

        metadataRequests.Clear();
    }

    /// <summary>Completes the metadata update a request response answers; false when the response is for another request.</summary>
    private bool TryCompleteMetadataUpdate(RequestResponse response)
    {
        if (response.RequestCase != RequestResponse.RequestOneofCase.UpdateMetadata ||
            !metadataRequests.Remove(response.RequestId, out TaskCompletionSource<bool>? pending))
        {
            return false;
        }

        if (response.Reason == RequestResponse.Types.Reason.Ok)
        {
            pending.TrySetResult(true);
            return true;
        }

        var error = (LiveKitRequestError)response.Reason;
        LiveKitLog.RequestFailed(logger, response.RequestCase.ToString(), error, response.Message);
        pending.TrySetException(new LiveKitRequestException(error, $"The server refused to update this participant ({error}): {response.Message}"));
        return true;
    }
}
