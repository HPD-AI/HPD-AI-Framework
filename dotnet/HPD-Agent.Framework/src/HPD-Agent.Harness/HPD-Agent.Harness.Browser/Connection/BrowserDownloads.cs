using System.Collections.Concurrent;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>A file that a page gives.</summary>
/// <param name="Name">What the site calls it.</param>
internal sealed record BrowserDownload(string Id, string Name)
{
    private readonly TaskCompletionSource<string?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Its name in the browser's folder when it is whole; null when it was given up.</summary>
    public Task<string?> Done => _done.Task;

    public void End(string? file) => _done.TrySetResult(file);

    /// <summary>The agent has been told that it takes long.</summary>
    public bool Late { get; set; }
}

/// <summary>The files of a conversation: the folder its pages save to, and those that were given to them, which stay until it ends, as a page reads them when it likes.</summary>
internal sealed class BrowserDownloads(BrowserHub hub, BrowserConversation conversation)
{
    private readonly ConcurrentDictionary<string, BrowserDownload> _all = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<BrowserDownload> _new = new();
    private readonly ConcurrentBag<string> _folders = [];
    private int _begun;

    /// <summary>Where pages save to; null while nothing may be downloaded.</summary>
    public string? Folder { get; private set; }

    /// <summary>How many there were, those that were not let through among them.</summary>
    public int Begun => Volatile.Read(ref _begun);

    private IBrowserFiles Files => hub.Browser.Files ?? throw new BrowserException(Refusal.ActionUnsupported, "Nothing can be given to this browser or taken from it.");

    public async Task AllowAsync(CancellationToken cancellationToken)
    {
        if (Folder is not null || hub.Browser.Files is null) return;
        var folder = await FolderAsync(cancellationToken).ConfigureAwait(false);
        await new BrowserSteps(hub).RunAsync(SessionWork.DownloadsAllowed, new() { ["context"] = conversation.Id, ["folder"] = folder }, cancellationToken).ConfigureAwait(false);
        Folder = folder;
    }

    public async Task<string> FolderAsync(CancellationToken cancellationToken)
    {
        var folder = await Files.CreateFolderAsync(cancellationToken).ConfigureAwait(false);
        _folders.Add(folder);
        return folder;
    }

    public ValueTask WriteAsync(string path, Stream content, CancellationToken cancellationToken) => Files.WriteAsync(path, content, cancellationToken);

    public async Task<byte[]> ReadAsync(string file, CancellationToken cancellationToken)
    {
        using var into = new MemoryStream();
        await Files.ReadAsync($"{Folder}/{file}", into, cancellationToken).ConfigureAwait(false);
        return into.ToArray();
    }

    public void Begins(string id, string name)
    {
        Interlocked.Increment(ref _begun);
        if (Folder is null) return;
        var download = new BrowserDownload(id, name);
        if (_all.TryAdd(id, download)) _new.Enqueue(download);
    }

    /// <param name="path">What the browser says of where it is. Its last part counts, and it is looked for in our folder alone.</param>
    public void Ends(string id, bool whole, string? path)
    {
        if (_all.TryRemove(id, out var download)) download.End(whole ? (path ?? id).Split('/', '\\')[^1] : null);
    }

    public bool Any => !_new.IsEmpty;
    public BrowserDownload? Take() => _new.TryDequeue(out var next) ? next : null;
    public void Back(BrowserDownload download) => _new.Enqueue(download);

    public async Task DeleteAsync()
    {
        foreach (var download in _all.Values) download.End(null);
        if (hub.Browser.Files is not { } files) return;
        while (_folders.TryTake(out var folder))
            try { await files.DeleteFolderAsync(folder).ConfigureAwait(false); }
            catch (Exception) { /* it goes with the browser's sandbox */ }
    }
}
