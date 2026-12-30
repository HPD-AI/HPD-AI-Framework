using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// The files an app's windows name as their documents (AXDocument), and whether one of them asks something in a sheet. No
/// directory is searched: the window gives the full path, and a search would have macOS ask the user about each protected folder.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacDocuments(DocumentScope scope) : IDocumentFiles
{
    public async ValueTask<DocumentWrites> WrittenAsync(int processId, IReadOnlyList<string> titles, TimeSpan since, Deadline deadline, CancellationToken cancellationToken = default)
    {
        var from = DateTime.UtcNow - since;
        var read = await AxCall.Run(() => Read(processId), deadline, cancellationToken).ConfigureAwait(false);
        if (!read.IsKnown) return new([], false, $"the app's windows could not be read: {read}");
        var (documents, asking) = read.Value;
        return new([.. DocumentFiles.Written(documents, from, scope).OrderBy(f => f.Age)], documents.Count > 0, documents.Count > 0 ? null : "the app does not say which file its window shows", asking);
    }

    private static Evidence<(List<string> Documents, bool Asking)> Read(int processId)
    {
        using var app = AxBackend.App(processId);
        var windows = AxBackend.Windows(app);
        if (!windows.IsKnown) return Evidence<(List<string>, bool)>.Unknown(windows.Reason);
        var documents = new List<string>();
        var asking = false;
        foreach (var window in windows.Value!)
            using (window)
            {
                if (AxCall.CopyText(window.Ptr, "AXDocument") is { IsKnown: true } document && FilePath(document.Value!) is { } path) documents.Add(path);
                if (AxCall.Items(window.Ptr, "AXChildren") is not { IsKnown: true } children) continue;
                foreach (var child in children.Value!)
                    using (child) asking |= AxCall.CopyText(child.Ptr, "AXRole") is { IsKnown: true, Value: "AXSheet" };
            }
        return Evidence<(List<string>, bool)>.Known((documents, asking));
    }

    /// <summary>The path of a file URL on this machine; a browser's window names a web address.</summary>
    internal static string? FilePath(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri is { IsFile: true } && (uri.Host.Length == 0 || uri.Host == "localhost") ? Uri.UnescapeDataString(uri.AbsolutePath) : null;
}
