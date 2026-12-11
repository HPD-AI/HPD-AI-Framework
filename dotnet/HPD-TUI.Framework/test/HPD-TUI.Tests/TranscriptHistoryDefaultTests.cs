using HPD.TUI.Components;
using HPD.TUI.Transcript;

namespace HPD.TUI.Tests;

public sealed class TranscriptHistoryDefaultTests
{
    [Fact]
    public void HistoryChanges_DefaultToAVisibleEpochBoundary()
    {
        var model = new TranscriptModel();

        Assert.Equal(HistoryChangePolicy.VisibleEpochBoundary, model.HistoryResetPolicy);

        model.Add(new TranscriptEntry("a", new TextCell(new Text("a"))));
        model.ClearAll();

        Assert.Equal(HistoryChangePolicy.VisibleEpochBoundary, model.HistoryResetPolicy);
    }
}
