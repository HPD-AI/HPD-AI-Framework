namespace HPD.Agent.ToolHarness.Computer;

/// <summary>A file written lately, and how long ago by the clock of the machine it is on.</summary>
public sealed record DocumentWrite(string Path, TimeSpan Age);

/// <param name="Complete">Every directory was looked at. When false, <paramref name="Reason"/> says what was not.</param>
public sealed record DocumentWrites(IReadOnlyList<DocumentWrite> Files, bool Complete, string? Reason);

/// <summary>
/// The files apps save, as the machine the apps run on sees them. It reads names and times only, never content.
/// </summary>
public interface IDocumentFiles
{
    /// <summary>
    /// The files one of <paramref name="titles"/> names that were written within <paramref name="since"/>, best match
    /// first: the longest name, then the latest write.
    /// </summary>
    /// <param name="processId">The app that shows the titles.</param>
    ValueTask<DocumentWrites> WrittenAsync(int processId, IReadOnlyList<string> titles, TimeSpan since, Deadline deadline, CancellationToken cancellationToken = default);
}
