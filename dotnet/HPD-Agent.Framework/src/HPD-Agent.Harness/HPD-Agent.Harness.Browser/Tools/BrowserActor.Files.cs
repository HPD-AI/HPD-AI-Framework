using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

internal sealed partial class BrowserActor
{
    /// <summary>A download is waited for this long by the step that began it. After that the next call has it.</summary>
    private static readonly TimeSpan Downloads = TimeSpan.FromSeconds(30);

    private AgentFolders Folders() => !options.Allowed(AccessClass.Files) ? throw new BrowserException(Refusal.PolicyDenied, "Files are not allowed here.")
        : options.Folders ?? throw new BrowserException(Refusal.FileNotAllowed, "There is no folder here to take files from.");

    private async Task<StepAnswer> GiveAsync(PageActor actor, PageFind thing, FilesField field, CancellationToken cancellationToken)
    {
        var folders = Folders();
        if (field.On.Ref is not null) await actor.SameAsync(thing, cancellationToken).ConfigureAwait(false);
        var (now, _, _) = await actor.HeldAsync(thing, null, cancellationToken).ConfigureAwait(false) ?? throw new BrowserException(Refusal.StaleElement, $"{thing.Ref} is not on the page any more.");
        if (now.Is("disabled")) throw new BrowserException(Refusal.ElementDisabled, $"{now.Said} is switched off.");

        // All are read before the page gets any.
        List<(string Name, ReadOnlyMemory<byte> Content)> files = [];
        foreach (var path in field.Files) files.Add(await folders.ReadAsync(path, cancellationToken).ConfigureAwait(false));
        List<string> paths = [];
        var folder = "";
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, content) in files)
        {
            // Two of one name keep it, each in a folder of its own.
            if (folder.Length == 0 || !names.Add(name)) { folder = await conversation.Downloads.FolderAsync(cancellationToken).ConfigureAwait(false); names = new([name], StringComparer.OrdinalIgnoreCase); }
            paths.Add($"{folder}/{name}");
            await conversation.Downloads.WriteAsync(paths[^1], new MemoryStream(content.ToArray(), writable: false), cancellationToken).ConfigureAwait(false);
        }

        var said = string.Join(", ", files.Select(static f => f.Name));
        if (now.Kind != "file")
        {
            var (pressed, given) = await actor.ChooseFilesAsync(thing, paths, () => PressAsync(actor, thing, "left", 1, KeyModifiers.None, field.On.Ref is not null, cancellationToken), cancellationToken).ConfigureAwait(false);
            var shown = await ComesAsync(actor, given, null, cancellationToken).ConfigureAwait(false);
            return new() { On = pressed.On, Effect = shown.Seen ? Effects.Confirmed : Effects.Unverifiable, Got = Json(said) };
        }

        var mark = await actor.MarkAsync(thing.Place, cancellationToken).ConfigureAwait(false);
        await actor.GiveFilesAsync(thing, paths, cancellationToken).ConfigureAwait(false);
        var came = await ComesAsync(actor, mark, thing, cancellationToken).ConfigureAwait(false);
        var holds = (await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false))?.Value;
        // Many send a file at once and make the field empty again for the next one.
        return new() { On = now.On, Got = Json(said), Effect = holds == said || came.Seen ? Effects.Confirmed : Effects.SuspectedNoop };
    }

    /// <summary>Saves what the pages have given since, and says where. What is not whole yet is told once, and comes with a later step.</summary>
    private async Task SavedAsync(CancellationToken cancellationToken)
    {
        if (!conversation.Downloads.Any || options.Folders is not { } folders) return;
        var until = System.Environment.TickCount64 + (long)Downloads.TotalMilliseconds;
        List<BrowserDownload> late = [];
        while (conversation.Downloads.Take() is { } download)
        {
            while (!download.Done.IsCompleted && System.Environment.TickCount64 < until && !options.PersonWaits() && !download.Late) await Task.WhenAny(download.Done, Task.Delay(200, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!download.Done.IsCompleted)
            {
                if (!download.Late) _notes.Add(new(NoteKinds.Download, $"\"{download.Name}\" is still being downloaded. A later answer says where it is."));
                download.Late = true;
                late.Add(download);
                continue;
            }
            try
            {
                if (await download.Done.ConfigureAwait(false) is not { } file) { _notes.Add(new(NoteKinds.Download, $"\"{download.Name}\" was not downloaded: it was broken off.")); continue; }
                var content = await conversation.Downloads.ReadAsync(file, cancellationToken).ConfigureAwait(false);
                _notes.Add(new(NoteKinds.Download, $"Downloaded, and saved in your folder as {await folders.SaveAsync(download.Name, content, cancellationToken).ConfigureAwait(false)} ({Size(content.Length)})."));
            }
            catch (Exception e) when (e is BrowserException { Refusal: not Refusal.BrowserLost } or IOException or InvalidOperationException) { _notes.Add(new(NoteKinds.Download, $"\"{download.Name}\" was downloaded and could not be saved: {e.Message}")); }
        }
        foreach (var one in late) conversation.Downloads.Back(one);

        static string Size(long bytes) => bytes == 1 ? "1 byte" : bytes < 1000 ? $"{bytes} bytes" : bytes < 1_000_000 ? $"{bytes / 1000.0:0.#} KB" : $"{bytes / 1_000_000.0:0.#} MB";
    }
}
