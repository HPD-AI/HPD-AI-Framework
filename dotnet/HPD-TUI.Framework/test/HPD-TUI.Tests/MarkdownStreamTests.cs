using HPD.TUI.Core;
using HPD.TUI.Markdown;
using HPD.TUI.Models;
using HPD.TUI.Rendering;

namespace HPD.TUI.Tests;

public sealed class MarkdownStreamTests
{
    private static readonly MarkdownLayoutOptions Options40 = new(40, MarkdownTheme.FromTheme(Theme.Default));

    [Fact]
    public void NewStream_IsStreamingWithDefaultOptions()
    {
        var stream = new MarkdownStream("m1");

        Assert.Equal("m1", stream.Id);
        Assert.Equal(MarkdownMessageState.Streaming, stream.State);
        Assert.Equal(MarkdownIncompleteLinePolicy.StreamRich, stream.Options.IncompleteLines);
        Assert.Equal(4 * 1024 * 1024, stream.Options.MaxSourceLength);
        Assert.Equal(string.Empty, stream.Document.Source);
        Assert.Throws<ArgumentException>(() => new MarkdownStream(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MarkdownStream("bad",
            new MarkdownStreamOptions { IncompleteLines = (MarkdownIncompleteLinePolicy)int.MaxValue }));
    }

    [Fact]
    public void Append_RaisesChangedAndAdvancesRevision()
    {
        var stream = new MarkdownStream("m1");
        var changes = new List<ModelChange>();
        stream.Changed += changes.Add;

        stream.Append("hello ");
        stream.Append("");
        stream.Append("world");

        Assert.Equal([ModelChange.Layout, ModelChange.Layout], changes);
        Assert.Equal("hello world", stream.Document.Source);
        Assert.Equal(2, stream.Document.Revision);
        Assert.Equal("m1", stream.Document.Id);
    }

    [Fact]
    public void Append_CoalescesParsingUntilDocumentIsRead()
    {
        var stream = new MarkdownStream("m1");
        for (var index = 0; index < 100; index++) stream.Append($"{index}\n");

        var document = stream.Document;

        Assert.Equal(string.Concat(Enumerable.Range(0, 100).Select(static index => $"{index}\n")), document.Source);
        Assert.Equal(1, stream.Session.Diagnostics.ParseCount);
        Assert.Equal(99, stream.Session.Diagnostics.DeltasCoalesced);
        Assert.Same(document, stream.Document);
    }

    [Theory]
    [InlineData(MarkdownMessageState.Completed)]
    [InlineData(MarkdownMessageState.Interrupted)]
    [InlineData(MarkdownMessageState.Cancelled)]
    [InlineData(MarkdownMessageState.Failed)]
    public void TerminalTransitions_KeepExactSourceAndRejectAppends(MarkdownMessageState state)
    {
        const string source = "first\r\n\r\n[link][id]\r\n\r\n[id]: https://example.com";
        var stream = new MarkdownStream("m1");
        stream.Append(source);
        var changes = 0;
        stream.Changed += _ => changes++;

        switch (state)
        {
            case MarkdownMessageState.Completed: stream.Complete(); break;
            case MarkdownMessageState.Interrupted: stream.Interrupt(); break;
            case MarkdownMessageState.Cancelled: stream.Cancel(); break;
            default: stream.Fail("boom"); break;
        }

        Assert.Equal(1, changes);
        Assert.Equal(state, stream.State);
        Assert.Equal(state, stream.Document.State);
        Assert.Equal(source, stream.Document.Source);
        Assert.Equal(source.Length, stream.Document.StableSourceLength);
        Assert.Equal(state == MarkdownMessageState.Failed ? "boom" : null, stream.Document.FailureDetail);
        Assert.Throws<InvalidOperationException>(() => stream.Append("late"));
        Assert.Throws<InvalidOperationException>(() => stream.Complete());
    }

    [Fact]
    public void Complete_ParsesUnterminatedTailWithoutSyntheticNewline()
    {
        var stream = new MarkdownStream("m1");
        stream.Append("final");

        stream.Complete();

        Assert.Equal("final", stream.Document.Parsed.Source);
        Assert.Empty(stream.Document.UnparsedTail);
        Assert.True(stream.Session.Diagnostics.FinalizationDuration > TimeSpan.Zero);
    }

    [Fact]
    public void CompleteLineWithLiteralTail_DoesNotParseIncompletePhysicalLine()
    {
        var stream = new MarkdownStream("m1",
            new MarkdownStreamOptions { IncompleteLines = MarkdownIncompleteLinePolicy.CompleteLineWithLiteralTail });
        stream.Append("# partial");

        var document = stream.Document;

        Assert.Equal(string.Empty, document.Parsed.Source);
        Assert.Equal("# partial", document.UnparsedTail);
        Assert.Equal("# partial", document.Source);
        Assert.Equal("# partial", VisibleText(stream.Projection.ResolveLayout(document, Options40, new MarkdownLayoutEngine())));
    }

    [Theory]
    [InlineData("#", " heading", "heading")]
    [InlineData("##", " heading", "heading")]
    [InlineData("-", " item", "• item")]
    [InlineData("```", "text\nvalue\n```", "code")]
    public void StreamRich_HoldsAmbiguousPrefixThenPublishesRecognizedStructure(
        string prefix, string continuation, string expectedVisible)
    {
        var stream = new MarkdownStream("prefix");
        var options = new MarkdownLayoutOptions(80, MarkdownTheme.FromTheme(Theme.Default));
        var engine = new MarkdownLayoutEngine();
        stream.Append(prefix);
        var held = stream.Document;

        Assert.Equal(0, held.Parsed.SourceLength);
        Assert.Empty(VisibleText(stream.Projection.ResolveLayout(held, options, engine)));
        Assert.Equal(prefix, held.Source);

        stream.Append(continuation);
        var published = stream.Document;

        Assert.Contains(expectedVisible, VisibleText(stream.Projection.ResolveLayout(published, options, engine)),
            StringComparison.Ordinal);
        Assert.Equal(prefix + continuation, published.Source);
    }

    [Fact]
    public void StreamRich_HoldsAmbiguousInlineEmphasisMarkerWithoutLosingSource()
    {
        var stream = new MarkdownStream("emphasis");
        stream.Append("text **");

        var held = stream.Document;

        Assert.Equal("text ", held.Parsed.Source);
        Assert.Equal("**", held.UnparsedTail);
        Assert.Equal("text **", held.Source);
    }

    [Fact]
    public void StreamRich_ParsesRecognizedIncompleteHeadingWithoutShowingMarkers()
    {
        var stream = new MarkdownStream("rich-heading");
        stream.Append("## partial");

        var visible = VisibleText(stream.Projection.ResolveLayout(stream.Document, Options40, new MarkdownLayoutEngine()));

        Assert.Equal("## partial", stream.Document.Parsed.Source);
        Assert.Contains("partial", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("##", visible, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamRich_TerminalPublicationAtSameRevisionDoesNotReuseHeldLayout()
    {
        var stream = new MarkdownStream("terminal-prefix");
        var engine = new MarkdownLayoutEngine();
        stream.Append("[");
        var streaming = stream.Document;
        var streamingLayout = stream.Projection.Prepare(streaming, Options40, engine);

        stream.Complete();
        var terminal = stream.Document;
        var terminalLayout = stream.Projection.Prepare(terminal, Options40, engine);

        Assert.Equal(streaming.Revision, terminal.Revision);
        Assert.Empty(streamingLayout.Rows);
        Assert.NotSame(streamingLayout, terminalLayout);
        Assert.Equal("[", VisibleText(terminalLayout));
    }

    [Fact]
    public void Refresh_HoldsFinalParsedBlockMutable()
    {
        var session = new MarkdownStreamSession("m1");
        session.Append("first\n\nsecond\n");

        var update = session.Refresh();

        Assert.Equal(update.Document.Parsed.Blocks[^1].SourceStart, update.StableSourceLength);
        Assert.Equal(MarkdownInvalidationKind.StableAppendAndMutableTail, update.Invalidation);
    }

    [Fact]
    public void ReferenceDefinitions_RevokeStablePrefixAndAdvanceEpoch()
    {
        var session = new MarkdownStreamSession("m1");
        session.Append("first\n\nsecond\n");
        var local = session.Refresh();
        session.Append("\n[id]: https://example.com\n");

        var global = session.Refresh();

        Assert.True(local.StableSourceLength > 0);
        Assert.Equal(0, global.StableSourceLength);
        Assert.Equal(local.Document.Epoch + 1, global.Document.Epoch);
        Assert.Equal(MarkdownInvalidationKind.FullMessage, global.Invalidation);
    }

    [Fact]
    public void SeparateStreamsWithTheSameIdDoNotShareProjection()
    {
        var first = new MarkdownStream("same");
        var second = new MarkdownStream("same");

        Assert.NotEqual(first.Document.LineageId, second.Document.LineageId);
        Assert.NotSame(first.Projection, second.Projection);
    }

    [Theory]
    [InlineData("# Heading\n\nparagraph with [link](https://example.com)\n")]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\n")]
    [InlineData("> quote\n> continued\n\n- [x] task\n")]
    [InlineData("```csharp\npublic record Value(int X);\n```")]
    [InlineData("café 👨‍👩‍👧‍👦\r\n\r\nfinal")]
    public void CharacterPartition_FinalLayoutEqualsColdOneShot(string source)
    {
        var streamed = new MarkdownStream("streamed");
        foreach (var character in source)
        {
            streamed.Append(character.ToString());
            _ = streamed.Document;
        }
        streamed.Complete();
        var cold = Completed("cold", source);
        var options = new MarkdownLayoutOptions(32, MarkdownTheme.FromTheme(Theme.Default));
        var engine = new MarkdownLayoutEngine();

        Assert.Equal(source, streamed.Document.Source);
        Assert.Equal(
            LayoutFingerprint(cold.Projection.ResolveLayout(cold.Document, options, engine)),
            LayoutFingerprint(streamed.Projection.ResolveLayout(streamed.Document, options, engine)));
    }

    [Fact]
    public void ClipboardSelection_ExcludesDecorativeListMarkerAndNeutralizesControls()
    {
        var stream = Completed("selection", "- safe\u001b[31m text");
        var layout = stream.Projection.Prepare(stream.Document, Options40, new MarkdownLayoutEngine());

        var copied = stream.Projection.GetSafeClipboardText(layout, new(0, 0, layout.Height - 1, 40));

        Assert.DoesNotContain('•', copied);
        Assert.DoesNotContain('\u001b', copied);
        Assert.Contains("safe�[", copied);
        Assert.Equal("- safe�[31m text", stream.GetDisplayText());
        Assert.Equal("- safe\u001b[31m text", stream.Document.Source);
    }

    [Fact]
    public void Prepare_IdenticalRevisionAndSemanticKeyReturnsSameLayout()
    {
        var stream = Completed("memo", "# retained");
        var engine = new MarkdownLayoutEngine();

        Assert.Same(
            stream.Projection.Prepare(stream.Document, Options40, engine),
            stream.Projection.Prepare(stream.Document, Options40, engine));
    }

    [Fact]
    public void AppendOnlyGrowth_RetainsPreviouslyProvenStableBlockLayout()
    {
        var stream = new MarkdownStream("stable");
        var engine = new MarkdownLayoutEngine();
        stream.Append("first\n\nsecond\n");
        var firstLayout = stream.Projection.ResolveLayout(stream.Document, Options40, engine);
        stream.Append("\nthird\n");
        var secondLayout = stream.Projection.ResolveLayout(stream.Document, Options40, engine);

        Assert.Same(firstLayout.Blocks[0], secondLayout.Blocks[0]);
        Assert.True(stream.Projection.Diagnostics.CacheHits > 0);
    }

    [Fact]
    public void RepresentativeTokenStreamMeetsParseCoalescingAndStableReuseCounters()
    {
        var source = string.Join("\n\n", Enumerable.Range(0, 40)
            .Select(index => $"paragraph {index} {new string('x', 40)}")) + "\n";
        var stream = new MarkdownStream("guardrail");
        var engine = new MarkdownLayoutEngine();
        for (var offset = 0; offset < source.Length; offset += 4)
        {
            stream.Append(source.Substring(offset, Math.Min(4, source.Length - offset)));
            // A frame reads the document only every few deltas, as a render loop would.
            if (offset % 32 == 0) _ = stream.Projection.Prepare(stream.Document, Options40, engine);
        }
        stream.Complete();
        _ = stream.Projection.Prepare(stream.Document, Options40, engine);

        var diagnostics = stream.Session.Diagnostics;
        Assert.True(diagnostics.ParseCount * 5 <= diagnostics.DeltasAccepted,
            $"Expected at least 80% parse reduction; parses={diagnostics.ParseCount}, deltas={diagnostics.DeltasAccepted}.");
        Assert.True(stream.Projection.Diagnostics.StableBlocksReused > 0);
    }

    [Fact]
    public void ExcessiveNestingFallsBackToLiteralCanonicalTailWithoutLosingSource()
    {
        var source = string.Concat(Enumerable.Repeat("> ", 140)) + "deep";
        var stream = Completed("deep", source);

        Assert.Equal(source, stream.Document.Source);
        Assert.Equal(source, stream.Document.UnparsedTail);
        Assert.True(stream.Session.Diagnostics.ParseFallbacks > 0);
    }

    [Fact]
    public void AnsiOscAndStringTerminatorPayloadsAreSafeAcrossEveryDeltaBoundary()
    {
        const string source = "left\u001b[31mred\u001b]8;;https://evil.example\u0007label\u001b\\right‮rlo\0";
        for (var split = 0; split <= source.Length; split++)
        {
            var stream = new MarkdownStream($"security-{split}");
            stream.Append(source[..split]);
            stream.Append(source[split..]);
            stream.Complete();
            var layout = stream.Projection.ResolveLayout(stream.Document,
                new(80, MarkdownTheme.FromTheme(Theme.Default)), new MarkdownLayoutEngine());
            var visible = VisibleText(layout);
            Assert.Equal(source, stream.Document.Source);
            Assert.DoesNotContain('\u001b', visible);
            Assert.DoesNotContain('\u0007', visible);
            Assert.DoesNotContain('‮', visible);
            Assert.DoesNotContain('\0', visible);
            Assert.DoesNotContain('\u001b', stream.GetDisplayText());
            var copied = stream.Projection.GetSafeClipboardText(layout, new(0, 0, Math.Max(0, layout.Height - 1), 200));
            Assert.DoesNotContain('\u001b', copied);
            Assert.DoesNotContain('\u0007', copied);
        }
    }

    [Fact]
    public void MaxSourceLength_RejectsBeforeMutationAndPreservesAcceptedPrefix()
    {
        var stream = new MarkdownStream("bounded", new MarkdownStreamOptions { MaxSourceLength = 4 });
        stream.Append("safe");

        Assert.Throws<ArgumentException>(() => stream.Append("x"));
        stream.Complete();
        Assert.Equal("safe", stream.Document.Source);
    }

    [Fact]
    public void MarkdownStreamView_RendersStreamAndRedrawsWhenAttachedStreamChanges()
    {
        var renders = 0;
        var stream = new MarkdownStream("view");
        var view = new MarkdownStreamView(stream, MarkdownTheme.Default);
        var surface = new ComponentSurface(() => renders++);
        surface.ReplaceRoot(view);
        var layout = view.LayoutRevision;
        var before = renders;

        stream.Append("# Title\n\nbody text");

        Assert.NotEqual(layout, view.LayoutRevision);
        Assert.True(renders > before);
        var rendered = TuiCapture.RenderToString(view, 40, 5, trimTrailingBlankLines: true);
        Assert.Contains("Title", rendered, StringComparison.Ordinal);
        Assert.Contains("body text", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("#", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownStreamView_PagesThroughOversizedMessage()
    {
        var source = string.Concat(Enumerable.Range(0, 8_200).Select(static index => $"item-{index:D5}\n\n"));
        var stream = Completed("paged", source);
        var view = new MarkdownStreamView(stream);

        var first = TuiCapture.RenderToString(view, 40, 5, trimTrailingBlankLines: true);
        Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageDown)));
        var second = TuiCapture.RenderToString(view, 40, 5, trimTrailingBlankLines: true);
        Assert.True(view.HandleInput(new KeyEvent(KeyCode.PageUp)));
        var restored = TuiCapture.RenderToString(view, 40, 5, trimTrailingBlankLines: true);

        Assert.NotEqual(first, second);
        Assert.Equal(first, restored);
    }

    internal static MarkdownStream Completed(string id, string source)
    {
        var stream = new MarkdownStream(id);
        stream.Append(source);
        stream.Complete();
        return stream;
    }

    private static IReadOnlyList<string> LayoutFingerprint(MarkdownLayout layout) => layout.Rows
        .SelectMany(static row => row.Line.Runs.Length == 0
            ? new[] { $"{row.Kind}|{row.BlockOrdinal}|{row.SourceStart}|{row.SourceEndExclusive}|{row.IsDecorative}" }
            : row.Line.Runs.Select(run =>
                $"{row.Kind}|{row.BlockOrdinal}|{row.SourceStart}|{row.SourceEndExclusive}|{row.IsDecorative}|{run.Text}|{run.Style}|{run.Hyperlink?.Destination}"))
        .ToArray();

    private static string VisibleText(MarkdownLayout layout) => string.Concat(
        layout.Rows.SelectMany(static row => row.Line.Runs).Select(static run => run.Text));
}
