namespace HPD.Agent.Voice.Providers;

/// <summary>
/// A speech client that can open its connection to its provider ahead of its first request (decision D20 (c)): DNS,
/// TCP and TLS are done while nothing waits for them, so the first piece of a call's first reply is not slowed by them.
/// </summary>
/// <remarks>
/// <para>
/// Providers expose it through <c>GetService(typeof(ISpeechConnectionWarmup))</c> on their text-to-speech or
/// speech-to-text client. A call warms its text-to-speech client when the call opens and again when the caller starts
/// speaking after a long quiet, so the connection pool still holds an open connection when the reply is spoken. A
/// client without it is used as it is.
/// </para>
/// <para>
/// A warm-up sends nothing that costs: an HTTP client opens a connection in the same pool its requests use (for example a
/// request the provider answers at once); a client with one socket per call connects it. It never throws for a failed
/// warm-up: the next real request connects as usual.
/// </para>
/// </remarks>
public interface ISpeechConnectionWarmup
{
    /// <summary>Opens (or refreshes) the client's connection to its provider; completes when done or given up.</summary>
    ValueTask WarmUpAsync(CancellationToken cancellationToken);
}
