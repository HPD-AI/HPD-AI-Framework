using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Markdown;
using HPD.TUI.Observability;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;
using HPD.TUI.Transcript;

namespace HPD.TUI.Tests;

public sealed class TranscriptViewTests
{
    [Fact]
    public void ViewportMutations_TrackHeightAsLayoutAndPagingAsPaint()
    {
        var model = new TranscriptModel();
        model.Add(Text("revision", string.Join('\n', Enumerable.Repeat("row", 20))));
        var view = CreateView(model, height: 4);
        var layout = view.LayoutRevision;
        var paint = view.PaintRevision;

        view.Height = 5;

        Assert.Equal(5, view.Height);
        Assert.NotEqual(layout, view.LayoutRevision);
        Assert.NotEqual(paint, view.PaintRevision);
        layout = view.LayoutRevision;
        paint = view.PaintRevision;

        Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageUp)));

        Assert.Equal(layout, view.LayoutRevision);
        Assert.NotEqual(paint, view.PaintRevision);
    }

    [Fact]
    public void Render_ReusesPreparedEntryThroughTranscriptLayoutCache()
    {
        var model = new TranscriptModel();
        model.Add(Text("cached", "retained row"));
        var view = CreateView(model, height: 4);

        _ = TuiCapture.RenderToString(view, 40, 4);
        var first = view.LastDiagnostics;
        _ = TuiCapture.RenderToString(view, 40, 4);
        var second = view.LastDiagnostics;

        Assert.Equal(1, first.CacheMisses);
        Assert.Equal(1, second.CacheHits);
        Assert.Equal(0, second.CacheMisses);
    }

    [Fact]
    public void Render_CachePressureRetainsEveryRasterUntilProjectionCompletes()
    {
        const int width = 40;
        using var sizingGrid = new TerminalGrid(width, 1);
        var model = new TranscriptModel();
        model.Add(Text("first", "first"));
        model.Add(Text("second", "second"));
        model.Add(Text("third", "third"));
        var counters = new TuiPerformanceCounters();
        var view = new TranscriptView(model, options: new TranscriptViewOptions
        {
            Height = 12,
            CacheByteBudget = sizingGrid.EstimatedByteSize * 2,
            History = TranscriptHistoryPresentation.TerminalScrollback,
            Counters = counters
        });

        _ = TuiCapture.RenderToString(view, width, 12);
        Assert.True(counters.Snapshot().SurfaceCacheEvictions > 0);
        var context = new RenderContext(width, 12, Theme.Default);
        var pending = view.PrepareScrollback(in context, 64);
        Assert.NotNull(pending);
        view.RollbackScrollback(pending);

        var rendered = TuiCapture.RenderToString(view, width, 12, trimTrailingBlankLines: true);

        Assert.Contains("first", rendered, StringComparison.Ordinal);
        Assert.Contains("second", rendered, StringComparison.Ordinal);
        Assert.Contains("third", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void CommonCounters_TrackActualRetainedSurfaceBytesAndEviction()
    {
        var model = new TranscriptModel();
        model.Add(Text("counter", "retained row"));
        var counters = new TuiPerformanceCounters();
        var view = new TranscriptView(model, options: new TranscriptViewOptions { Height = 4, Counters = counters });

        _ = TuiCapture.RenderToString(view, 40, 4);

        Assert.True(counters.Snapshot().SurfaceCacheBytes > 0);
        view.Dispose();
        var disposed = counters.Snapshot();
        Assert.Equal(0, disposed.SurfaceCacheBytes);
        Assert.Equal(1, disposed.SurfaceCacheEvictions);
    }

    [Fact]
    public void LargeTranscript_RendersVisibleWindowOnlyAndRecapturesOnlyChangedEntries()
    {
        var model = new TranscriptModel();
        for (var i = 0; i < 1_000; i++)
            model.UpsertLive(new TranscriptEntry($"entry-{i:D4}", new TextCell($"row {i:D4}"), $"entry:{i:D4}", Spacing: 0));
        var view = CreateView(model, height: 12);

        Render(view);
        Assert.Equal(12, view.LastDiagnostics.RenderedRows);
        Assert.True(view.LastDiagnostics.RowsCaptured <= 12);
        Assert.True(view.LastDiagnostics.EntriesVisited <= 12);

        Render(view);
        Assert.Equal(0, view.LastDiagnostics.RowsCaptured);
        Assert.Equal(0, view.LastDiagnostics.CacheMisses);

        model.UpsertLive(new TranscriptEntry("entry-0999", new TextCell("updated"), "entry:0999", Spacing: 0));
        Render(view);
        Assert.Equal(1, view.LastDiagnostics.RowsCaptured);
        Assert.True(view.LastDiagnostics.CacheHits >= 11);
    }

    [Fact]
    public void Render_ShowsLatestLiveEntryVersionAndFinalizedEntries()
    {
        var model = new TranscriptModel();
        model.Add(Text("final", "already committed"));
        model.UpsertLive(Notice("live-1", "live", "first draft"));
        model.UpsertLive(Notice("live-2", "live", "second draft"));
        var view = CreateView(model, height: 8);

        var rendered = Render(view);
        Assert.Contains("already committed", rendered, StringComparison.Ordinal);
        Assert.Contains("second draft", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("first draft", rendered, StringComparison.Ordinal);

        model.FinalizeLive("live", Notice("live-2", null, "done"));
        rendered = Render(view);
        Assert.Contains("done", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("second draft", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_DepthIndentsEntries()
    {
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("nested", new TextCell("nested"), Depth: 2));
        var view = CreateView(model, height: 2);

        Assert.StartsWith("    nested", Render(view), StringComparison.Ordinal);
    }

    [Fact]
    public void Render_BuiltInCells()
    {
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("notice", new NoticeCell("Saved", new Text("details"), TranscriptSeverity.Success), Spacing: 0));
        model.Add(new TranscriptEntry("component", new ComponentCell(new Text("widget"), "Label"), Spacing: 0));
        model.Add(new TranscriptEntry("md", new MarkdownCell(MarkdownStreamTests.Completed("md", "**bold** text"), "reasoning"), Spacing: 0));
        var view = CreateView(model, height: 10);

        var lines = Render(view).Split('\n').Select(static line => line.TrimEnd());

        Assert.Equal(["✓ Saved", "  details", "Label", "  widget", "reasoning", "  bold text"], lines);
    }

    [Fact]
    public void Render_UnknownTranscriptCell_UsesGracefulFallback()
    {
        var model = new TranscriptModel();
        model.UpsertLive(new TranscriptEntry("unknown", new UnknownCell(), "unknown:1"));
        var view = CreateView(model, height: 4);

        Assert.Contains(nameof(UnknownCell), Render(view), StringComparison.Ordinal);
    }

    [Fact]
    public void Renderers_AddCustomCellAndReplaceBuiltIn()
    {
        var renderers = new TranscriptRenderers()
            .Add<UnknownCell>(context => new Text($"custom {context.Entry.Id} {context.Indent.Length}"))
            .Add<NoticeCell>(context => new Text($"notice: {context.Cell.Title}"));
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("u", new UnknownCell(), Depth: 1, Spacing: 0));
        model.Add(new TranscriptEntry("n", new NoticeCell("hello"), Spacing: 0));
        var view = new TranscriptView(model, renderers, new TranscriptViewOptions { Height = 4 });

        Assert.Equal(["custom u 2", "notice: hello"], Render(view).Split('\n').Select(static line => line.TrimEnd()));
    }

    [Fact]
    public void Renderers_ChangingRegistrationAfterRenderRecaptures()
    {
        var renderers = new TranscriptRenderers();
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("n", new NoticeCell("hello")));
        var view = new TranscriptView(model, renderers, new TranscriptViewOptions { Height = 2 });
        Assert.Contains("• hello", Render(view), StringComparison.Ordinal);

        renderers.Add<NoticeCell>(context => new Text($"replaced {context.Cell.Title}"));

        Assert.Contains("replaced hello", Render(view), StringComparison.Ordinal);
    }

    [Fact]
    public void Renderers_UseMarkdownThemeSelectsPalettePerCell()
    {
        var red = new Style(Color.Red, Color.Default);
        var renderers = new TranscriptRenderers()
            .UseMarkdownTheme(context => context.Cell.Title is null ? null : MarkdownTheme.Default with { Body = red });
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("plain", new MarkdownCell(MarkdownStreamTests.Completed("a", "plain")), Spacing: 0));
        model.Add(new TranscriptEntry("titled", new MarkdownCell(MarkdownStreamTests.Completed("b", "muted"), "t"), Spacing: 0));
        var view = new TranscriptView(model, renderers, new TranscriptViewOptions { Height = 3 });

        using var grid = TuiCapture.RenderToGrid(view, 20, 3);

        Assert.NotEqual(Color.Red, grid.GetCell(0, 0).Style.Foreground);
        Assert.Equal(Color.Red, grid.GetCell(2, 2).Style.Foreground);
    }

    [Fact]
    public void MarkdownStreamAppend_RedrawsAttachedTranscriptView()
    {
        var renders = 0;
        var stream = new MarkdownStream("live");
        var model = new TranscriptModel();
        model.UpsertLive(new TranscriptEntry("live", new MarkdownCell(stream), "live"));
        var view = CreateView(model, height: 6);
        var surface = new ComponentSurface(() => renders++);
        surface.ReplaceRoot(view);
        Assert.DoesNotContain("streamed", Render(view), StringComparison.Ordinal);
        var layout = view.LayoutRevision;
        var before = renders;

        stream.Append("streamed **words**\n");

        Assert.NotEqual(layout, view.LayoutRevision);
        Assert.True(renders > before);
        Assert.Contains("streamed words", Render(view), StringComparison.Ordinal);

        layout = view.LayoutRevision;
        stream.Complete();
        Assert.NotEqual(layout, view.LayoutRevision);
        model.FinalizeLive("live", new TranscriptEntry("live", new MarkdownCell(stream)));
        Assert.Contains("streamed words", Render(view), StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownStreamAppend_StopsRedrawingAfterTheEntryIsRemoved()
    {
        var stream = new MarkdownStream("live");
        var model = new TranscriptModel();
        model.UpsertLive(new TranscriptEntry("live", new MarkdownCell(stream), "live"));
        var view = CreateView(model, height: 6);
        var surface = new ComponentSurface(() => { });
        surface.ReplaceRoot(view);
        Render(view);

        model.RemoveLive("live");
        Render(view);
        var layout = view.LayoutRevision;
        stream.Append("ignored");

        Assert.Equal(layout, view.LayoutRevision);
    }

    [Fact]
    public void ClipboardText_CopiesMarkdownWithoutDecoration()
    {
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("assistant-1", new MarkdownCell(MarkdownStreamTests.Completed("a", "- hello"))));
        var view = CreateView(model, height: 4);

        Assert.False(view.TryGetClipboardText("assistant-1", new(0, 0, 0, 80), out _));
        Render(view);

        Assert.True(view.TryGetClipboardText("assistant-1", new(0, 0, 0, 80), out var copied));
        Assert.Equal("hello", copied);
        Assert.False(view.TryGetClipboardText("missing", new(0, 0, 0, 80), out _));
    }

    [Fact]
    public void TranscriptPagingPersistsAcrossRecaptureAndClipboardTracksVisiblePage()
    {
        var source = string.Concat(Enumerable.Range(0, 8_200).Select(static index => $"item-{index:D5}\n\n"));
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("paged-entry", new MarkdownCell(MarkdownStreamTests.Completed("paged", source))));
        var view = CreateView(model, height: 5);

        var first = TuiCapture.RenderToString(view, 40, 5, trimTrailingBlankLines: true);
        Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageDown)));
        var second = TuiCapture.RenderToString(view, 40, 5, trimTrailingBlankLines: true);
        var recaptured = TuiCapture.RenderToString(view, 40, 5, trimTrailingBlankLines: true);

        Assert.Equal(recaptured, second);
        Assert.Contains("item-08199", second, StringComparison.Ordinal);
        Assert.DoesNotContain("item-08199", first, StringComparison.Ordinal);
        Assert.True(view.TryGetClipboardText("paged-entry", new(0, 0, 100, 80), out var copied));
        Assert.Contains("item-08192", copied, StringComparison.Ordinal);
        Assert.Contains("item-08199", copied, StringComparison.Ordinal);
        Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageUp)));
        Assert.Equal(first, TuiCapture.RenderToString(view, 40, 5, trimTrailingBlankLines: true));
    }

    [Fact]
    public void HandleInput_PageUpAndPageDown_NavigateAndClampHistory()
    {
        var model = new TranscriptModel();
        for (var i = 0; i < 8; i++) model.Add(Text($"row-{i}", $"row {i}"));
        var view = CreateView(model, height: 3);

        Assert.Contains("row 7", Render(view), StringComparison.Ordinal);
        Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageUp)));
        Assert.DoesNotContain("row 7", Render(view), StringComparison.Ordinal);

        for (var i = 0; i < 20; i++) Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageUp)));
        Assert.Contains("row 0", Render(view), StringComparison.Ordinal);
        Assert.True(view.ScrollOffset > 0);

        for (var i = 0; i < 20; i++) Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageDown)));
        Assert.Contains("row 7", Render(view), StringComparison.Ordinal);
        Assert.Equal(0, view.ScrollOffset);
        Assert.False(view.HandleInput(new KeyEvent(KeyCode.Home)));
    }

    [Fact]
    public void Render_Viewport_DoesNotEmitHistoryBeyondViewportHeight()
    {
        var model = new TranscriptModel();
        for (var i = 0; i < 8; i++) model.Add(Text($"row-{i}", $"row {i}"));
        var view = CreateView(model, height: 3);

        var rendered = TuiCapture.RenderToString(view, 80, 20, trimTrailingBlankLines: true);

        Assert.Contains("row 7", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("row 0", rendered, StringComparison.Ordinal);
        Assert.Null(view.PrepareScrollback(new RenderContext(80, 3, Theme.Default), 64));
    }

    [Fact]
    public void Scrollback_TerminalMode_PreparesFinalPrefixAndRemovesItFromLiveProjection()
    {
        var model = new TranscriptModel();
        for (var i = 0; i < 8; i++) model.Add(Text($"row-{i}", $"row {i}"));
        var view = CreateView(model, height: 3, TranscriptHistoryPresentation.TerminalScrollback);
        var context = new RenderContext(80, 3, Theme.Default);

        var batch = view.PrepareScrollback(in context, 64);
        var rendered = Render(view);

        Assert.NotNull(batch);
        Assert.Contains("row 0", RowsText(batch.Rows), StringComparison.Ordinal);
        Assert.DoesNotContain("row 0", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("row 7", rendered, StringComparison.Ordinal);
        view.CommitScrollback(batch);
        Assert.Equal(8, model.CommittedCount);
        Assert.False(view.HandleInput(new KeyEvent(KeyCode.PageUp)));
    }

    [Fact]
    public void Scrollback_NewPresentationReleasesPendingBatchAndReplaysAtNewWidth()
    {
        var model = new TranscriptModel();
        model.Add(new TranscriptEntry("row", new TextCell("abcdefgh"), Depth: 1));
        var view = CreateView(model, height: 3, TranscriptHistoryPresentation.TerminalScrollback);
        var stale = view.PrepareScrollback(new RenderContext(10, 3, Theme.Default), 64)!;

        var narrow = new RenderContext(4, 3, Theme.Default);
        view.ResetPresentation(9, in narrow);
        var reflowed = view.PrepareScrollback(in narrow, 64)!;

        Assert.Equal(9, reflowed.PresentationEpoch);
        Assert.Equal(0, reflowed.FirstSequence);
        Assert.True(reflowed.Rows.Count > stale.Rows.Count);
        Assert.Equal([" ", " ", "a", "b", " ", " ", "c", "d", " ", " ", "e", "f", " ", " ", "g", "h"],
            reflowed.Rows.SelectMany(row => row.Cells).Select(cell => cell.Grapheme));
        Assert.Throws<InvalidOperationException>(() => view.CommitScrollback(stale));
    }

    [Fact]
    public void Scrollback_PublishesStableMarkdownBeforeCompletionAndFinalizesWithoutDuplicates()
    {
        var model = new TranscriptModel();
        var stream = new MarkdownStream("stream");
        stream.Append("Stable paragraph.\n\nMutable paragraph");
        model.UpsertLive(new TranscriptEntry("stream", new MarkdownCell(stream), "stream", Spacing: 0), HistoryChangePolicy.Reject);
        var view = CreateView(model, 8, TranscriptHistoryPresentation.TerminalScrollback);
        var context = new RenderContext(80, 8, Theme.Default);

        var first = view.PrepareScrollback(in context, 64);

        Assert.NotNull(first);
        Assert.Contains("Stable paragraph.", RowsText(first.Rows), StringComparison.Ordinal);
        Assert.DoesNotContain("Mutable paragraph", RowsText(first.Rows), StringComparison.Ordinal);
        view.CommitScrollback(first);
        Assert.Equal(0, model.CommittedCount);
        var rendered = Render(view);
        Assert.Contains("Mutable paragraph", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("Stable paragraph.", rendered, StringComparison.Ordinal);

        stream.Append(" completed.");
        stream.Complete();
        Assert.Equal(TranscriptMutationStatus.Applied, model.FinalizeLive("stream",
            new TranscriptEntry("stream", new MarkdownCell(stream), Spacing: 0), HistoryChangePolicy.Reject).Status);
        var last = view.PrepareScrollback(in context, 64);

        Assert.NotNull(last);
        Assert.Contains("Mutable paragraph completed.", RowsText(last.Rows), StringComparison.Ordinal);
        Assert.DoesNotContain("Stable paragraph.", RowsText(last.Rows), StringComparison.Ordinal);
        view.CommitScrollback(last);
        Assert.Equal(1, model.CommittedCount);
        Assert.Null(view.PrepareScrollback(in context, 64));
    }

    [Fact]
    public void Scrollback_FinalEntryWithStreamingMarkdownPublishesOnlyItsStablePrefix()
    {
        var model = new TranscriptModel();
        var stream = new MarkdownStream("stream");
        stream.Append("Stable paragraph.\n\nMutable paragraph");
        model.Add(new TranscriptEntry("stream", new MarkdownCell(stream), Spacing: 0));
        var view = CreateView(model, 8, TranscriptHistoryPresentation.TerminalScrollback);
        var context = new RenderContext(80, 8, Theme.Default);

        var first = view.PrepareScrollback(in context, 64)!;
        view.CommitScrollback(first);

        Assert.DoesNotContain("Mutable", RowsText(first.Rows), StringComparison.Ordinal);
        Assert.Equal(0, model.CommittedCount);
        stream.Complete();
        var last = view.PrepareScrollback(in context, 64)!;
        view.CommitScrollback(last);
        Assert.Contains("Mutable paragraph", RowsText(last.Rows), StringComparison.Ordinal);
        Assert.Equal(1, model.CommittedCount);
    }

    [Fact]
    public void Scrollback_ReplacedMarkdownRendererWaitsForFinalEntry()
    {
        var renderers = new TranscriptRenderers()
            .Add<MarkdownCell>(context => new MarkdownStreamView(context.Cell.Stream));
        var model = new TranscriptModel();
        var stream = new MarkdownStream("stream");
        stream.Append("Stable paragraph.\n\nMutable paragraph");
        model.UpsertLive(new TranscriptEntry("stream", new MarkdownCell(stream), "stream", Spacing: 0));
        var view = new TranscriptView(model, renderers,
            new TranscriptViewOptions { Height = 8, History = TranscriptHistoryPresentation.TerminalScrollback });
        var context = new RenderContext(80, 8, Theme.Default);

        Assert.Null(view.PrepareScrollback(in context, 64));
        Assert.Contains("Stable paragraph.", Render(view), StringComparison.Ordinal);

        stream.Append(" more");
        Assert.Contains("Mutable paragraph more", Render(view), StringComparison.Ordinal);
        stream.Complete();
        model.FinalizeLive("stream", new TranscriptEntry("stream", new MarkdownCell(stream), Spacing: 0));
        var batch = view.PrepareScrollback(in context, 64)!;
        Assert.Contains("Stable paragraph.", RowsText(batch.Rows), StringComparison.Ordinal);
        Assert.Contains("Mutable paragraph more", RowsText(batch.Rows), StringComparison.Ordinal);
    }

    [Fact]
    public void Scrollback_TableStaysMutableAndRollbackDoesNotProtectUnpublishedRows()
    {
        var model = new TranscriptModel();
        var stream = new MarkdownStream("table");
        stream.Append("Stable prose.\n\n| Name | Value |\n| --- | --- |\n| first | 1 |\n");
        model.UpsertLive(new TranscriptEntry("table", new MarkdownCell(stream), "table"), HistoryChangePolicy.Reject);
        var view = CreateView(model, 12, TranscriptHistoryPresentation.TerminalScrollback);
        var context = new RenderContext(80, 12, Theme.Default);

        var pending = view.PrepareScrollback(in context, 64)!;
        Assert.Contains("Stable prose.", RowsText(pending.Rows), StringComparison.Ordinal);
        Assert.DoesNotContain("Name", RowsText(pending.Rows), StringComparison.Ordinal);
        view.RollbackScrollback(pending);
        var rendered = Render(view);
        Assert.Contains("Stable prose.", rendered, StringComparison.Ordinal);
        Assert.Contains("Name", rendered, StringComparison.Ordinal);
        Assert.Equal(0, model.CommittedCount);

        pending = view.PrepareScrollback(in context, 64)!;
        view.CommitScrollback(pending);
        Assert.Equal(TranscriptMutationStatus.CannotRetract, model.RemoveWhere(_ => true, HistoryChangePolicy.Reject).Status);
        Assert.Equal(TranscriptMutationStatus.RequiresPresentationReset, model.ClearAll(HistoryChangePolicy.ClearAndReplay).Status);
        Assert.Equal(ManagedTerminalRecoveryPolicy.ClearAndReplay, view.HistoryResetPolicy);
        Assert.Equal(model.HistoryEpoch, view.HistoryRevision);
    }

    [Fact]
    public void Scrollback_OversizedFinalEntryIsBoundedAndRetryableAcrossResize()
    {
        var model = new TranscriptModel();
        var source = string.Join('\n', Enumerable.Range(0, 25).Select(i => $"unique-{i:D2}-abcdefghijk"));
        model.Add(Text("large", source));
        var view = CreateView(model, 5, TranscriptHistoryPresentation.TerminalScrollback);
        var context = new RenderContext(80, 5, Theme.Default);

        var first = view.PrepareScrollback(in context, 3)!;
        Assert.Equal(3, first.Rows.Count);
        view.RollbackScrollback(first);
        var retry = view.PrepareScrollback(in context, 3)!;
        Assert.Equal(RowsText(first.Rows), RowsText(retry.Rows));
        Assert.Equal(first.Rows.Select(static row => row.Id), retry.Rows.Select(static row => row.Id));
        view.CommitScrollback(retry);
        Assert.Equal(TranscriptMutationStatus.CannotRetract, model.RemoveWhere(_ => true, HistoryChangePolicy.Reject).Status);

        var accepted = new List<ScrollbackRow>(retry.Rows);
        context = new RenderContext(10, 5, Theme.Default);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var batch = view.PrepareScrollback(in context, 3);
            if (batch is null) break;
            Assert.InRange(batch.Rows.Count, 1, 3);
            Assert.All(batch.Rows, row => Assert.True(row.Cells.Sum(cell => cell.DisplayWidth) <= 10));
            accepted.AddRange(batch.Rows);
            view.CommitScrollback(batch);
        }
        Assert.Equal(1, model.CommittedCount);
        var text = string.Concat(accepted.SelectMany(row => row.Cells).Select(cell => cell.Grapheme));
        foreach (var index in Enumerable.Range(0, 25))
            Assert.Equal(2, text.Split($"unique-{index:D2}-abcdefghijk").Length);
        Assert.Null(view.PrepareScrollback(in context, 3));
    }

    [Fact]
    public void Scrollback_MutableTailRemainsNavigableBeforeItCanPublish()
    {
        var model = new TranscriptModel();
        model.UpsertLive(new TranscriptEntry("mutable", new TextCell(string.Join('\n', Enumerable.Range(0, 20).Select(i => $"line {i}"))), "mutable"),
            HistoryChangePolicy.Reject);
        var view = CreateView(model, 3, TranscriptHistoryPresentation.TerminalScrollback);

        Assert.Contains("line 19", Render(view), StringComparison.Ordinal);
        Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageUp)));
        Assert.DoesNotContain("line 19", Render(view), StringComparison.Ordinal);
        Assert.Null(view.PrepareScrollback(new RenderContext(80, 3, Theme.Default), 3));
    }

    [Fact]
    public void Scrollback_NeverCommitEntryHoldsBackLaterEntries()
    {
        var model = new TranscriptModel();
        model.Add(Text("a", "first"));
        model.Add(new TranscriptEntry("pinned", new TextCell("pinned"), Commit: TranscriptCommitPolicy.Never));
        model.Add(Text("b", "after"));
        var view = CreateView(model, 6, TranscriptHistoryPresentation.TerminalScrollback);
        var context = new RenderContext(80, 6, Theme.Default);

        var batch = view.PrepareScrollback(in context, 64)!;
        view.CommitScrollback(batch);

        Assert.Equal(1, model.CommittedCount);
        Assert.Null(view.PrepareScrollback(in context, 64));
        var rendered = Render(view);
        Assert.Contains("pinned", rendered, StringComparison.Ordinal);
        Assert.Contains("after", rendered, StringComparison.Ordinal);
    }

    private static TranscriptView CreateView(TranscriptModel model, int height,
        TranscriptHistoryPresentation history = TranscriptHistoryPresentation.Viewport)
        => new(model, new TranscriptRenderers(), new TranscriptViewOptions { Height = height, History = history });

    private static string Render(TranscriptView view)
        => TuiCapture.RenderToString(view, width: 80, height: view.Height, trimTrailingBlankLines: true);

    private static string RowsText(IEnumerable<ScrollbackRow> rows)
        => string.Join("\n", rows.Select(row => string.Concat(row.Cells.Select(cell => cell.Grapheme))));

    private static TranscriptEntry Text(string id, string text) => new(id, new TextCell(text));

    private static TranscriptEntry Notice(string id, string? key, string title) => new(id, new NoticeCell(title), key);

    private sealed record UnknownCell : TranscriptCell;
}
