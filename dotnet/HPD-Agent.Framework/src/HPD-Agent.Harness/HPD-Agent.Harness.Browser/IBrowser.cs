using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>What a browser is spoken to with.</summary>
public enum BrowserProtocol
{
    /// <summary>Chrome DevTools Protocol: Chrome, Edge and other Chromium browsers.</summary>
    Cdp,

    /// <summary>WebDriver BiDi: Firefox.</summary>
    Bidi,
}

/// <summary>Whose browser it is.</summary>
public enum BrowserOwner
{
    /// <summary>Started for the agents. Each conversation gets cookies, storage and tabs of its own in it.</summary>
    Agents,

    /// <summary>A person's own, with their logins and tabs.</summary>
    User,
}

/// <summary>
/// A browser that agents' tools can use, whoever provides it: started and connected. An environment has one as a service
/// (<see cref="ServiceDefinition{T}"/> of this type), and every agent that was given it gets the same object, so there is one connection.
/// It carries whole messages and understands none of them; tabs, conversations and actions are the harness's.
/// </summary>
/// <remarks>When it ends, its service does too (<see cref="IEndingService.Ended"/>), and the next run gets a new one.</remarks>
public interface IBrowser : IEndingService, IAsyncDisposable
{
    BrowserProtocol Protocol { get; }

    BrowserOwner Owner { get; }

    /// <summary>Gives the browser files and takes those it saved. Null when nothing can: then there are no uploads and no downloads.</summary>
    IBrowserFiles? Files { get; }

    /// <summary>Sends one message, which is JSON. The harness sends the next when this has returned.</summary>
    /// <exception cref="IOException">The browser cannot be reached any more.</exception>
    ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default);

    /// <summary>
    /// What the browser sends, one whole message at a time, until it ends. The harness reads it once, all the time. A message may be
    /// overwritten when the next one is asked for.
    /// </summary>
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The files of the place a browser runs in. It is rarely where the agent's are: a browser in a sandbox of its own sees none of them.
/// Paths are the browser's.
/// </summary>
public interface IBrowserFiles
{
    /// <summary>Makes a new empty folder that the browser can read and save to.</summary>
    /// <returns>Its path. A file in it has the path <c>folder/name</c>.</returns>
    ValueTask<string> CreateFolderAsync(CancellationToken cancellationToken = default);

    /// <summary>Writes a file into a folder that was made here.</summary>
    ValueTask WriteAsync(string path, Stream content, CancellationToken cancellationToken = default);

    /// <summary>Copies a file out of a folder that was made here.</summary>
    /// <exception cref="FileNotFoundException">There is none.</exception>
    ValueTask ReadAsync(string path, Stream into, CancellationToken cancellationToken = default);

    /// <summary>Deletes a folder that was made here, with what is in it.</summary>
    ValueTask DeleteFolderAsync(string folder, CancellationToken cancellationToken = default);
}
