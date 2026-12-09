namespace HPD.Agent.Voice;

/// <summary>Why a call ended, as <see cref="CallEndedContext"/> and <see cref="CallEndedEvent"/> give it.</summary>
public enum CallEndReason
{
    /// <summary>The caller or this side hung up.</summary>
    HungUp,

    /// <summary>The call was handed to another party with <see cref="ICallControl.TransferAsync"/>.</summary>
    Transferred,

    /// <summary>The runtime or the call host stopped.</summary>
    Shutdown,

    /// <summary>The call failed: media, signalling, or the voice session.</summary>
    Failed
}
