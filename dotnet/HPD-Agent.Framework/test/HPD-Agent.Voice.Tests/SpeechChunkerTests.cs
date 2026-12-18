using HPD.Agent.Voice.Pipeline.Outbound;

namespace HPD.Agent.Voice.Tests;

public class SpeechChunkerTests
{
    private static List<string> Texts(IEnumerable<HPD.Agent.Voice.Pipeline.SpeechChunk> chunks) => [.. chunks.Select(c => c.Text)];

    [Fact]
    public void EachSentence_IsReleasedAtItsEndMark_WithNoMinimum_AndWithoutWaitingForTheNextSentence()
    {
        var chunker = new SpeechChunker(new VoiceOutputSettings());

        // A short first sentence is a piece of its own (D20 (d)): no minimum length.
        Assert.Equal(["Hi."], Texts(chunker.Append("Hi. ")));
        Assert.Empty(chunker.Append("Thanks for calling"));
        // "!" and "?" after a word end the sentence as they arrive: the next sentence is not waited for.
        Assert.Equal(["Thanks for calling us!"], Texts(chunker.Append(" us!")));
        Assert.Equal(["How can I help?"], Texts(chunker.Append(" How can I help?")));
        // "." waits for the next character: "3." may be "3.5".
        Assert.Empty(chunker.Append(" It costs 3."));
        Assert.Empty(chunker.Append("5 dollars."));
        Assert.Equal(["It costs 3.5 dollars."], Texts(chunker.Append(" Bye")));
        Assert.Equal(["Bye"], Texts(chunker.Complete()));
    }

    [Fact]
    public void ClosingQuotesAndSecondMarks_AfterAReleasedSentence_AreNotPiecesOfTheirOwn()
    {
        var chunker = new SpeechChunker(new VoiceOutputSettings());
        var chunks = new List<HPD.Agent.Voice.Pipeline.SpeechChunk>();
        foreach (var delta in new[] { "He said \"stop!", "\" Really?", "! See https://x.example/a?", "b=1 now." })
            chunks.AddRange(chunker.Append(delta));
        chunks.AddRange(chunker.Complete());

        // A "?" inside a URL is not an end mark, even as the last character received.
        Assert.Equal(["He said \"stop!", "Really?", "See x.example now."], Texts(chunks));
    }

    [Fact]
    public void ShortText_IsSpokenWhole_WhenComplete()
    {
        var chunker = new SpeechChunker(new VoiceOutputSettings());
        Assert.Empty(chunker.Append("Hello."));
        Assert.Equal(["Hello."], Texts(chunker.Complete()));
    }

    [Fact]
    public void Sentence_CutsAtSentenceEndsAndLineBreaks_Phrase_AlsoAtCommas()
    {
        const string text = "Your order shipped today, and it arrives Friday. Anything else; perhaps returns?\nLet me know.";
        Assert.Equal(
            ["Your order shipped today, and it arrives Friday.", "Anything else; perhaps returns?", "Let me know."],
            Texts(AsyncChunks.Cut(text)));
        Assert.Equal(
            ["Your order shipped today,", "and it arrives Friday.", "Anything else;", "perhaps returns?", "Let me know."],
            Texts(AsyncChunks.Cut(text, new VoiceOutputSettings { Chunking = VoiceTextChunking.Phrase })));
    }

    [Fact]
    public void AbbreviationsInitialsDecimalsEllipsesAndListNumbers_DoNotEndASentence()
    {
        var chunks = AsyncChunks.Cut("Dr. Smith and J. Doe paid 3.50 dollars... e.g. for parking. Then:\n1. First item here.\n2. Second.");
        Assert.Equal(
            ["Dr. Smith and J. Doe paid 3.50 dollars... e.g. for parking.", "Then:", "1. First item here.", "2. Second."],
            Texts(chunks));
    }

    [Fact]
    public void NoPiece_IsLongerThanTheMaximum_ALongSentenceIsCutAtAPhraseOrASpace()
    {
        var config = new VoiceOutputSettings { MaxChunkCharacters = 40 };
        var text = "This sentence runs on, and it keeps going with many words and never stops for breath at all";
        var chunks = AsyncChunks.Cut(text, config);

        Assert.All(chunks, chunk => Assert.True(chunk.SourceEnd - chunk.SourceStart <= 40, chunk.Text));
        Assert.Equal("This sentence runs on,", chunks[0].Text);
        Assert.Equal(text, string.Join(" ", chunks.Select(c => c.Text)));

        var unbroken = new string('x', 100);
        var hard = AsyncChunks.Cut(unbroken, config);
        Assert.Equal([40, 40, 20], hard.Select(c => c.Text.Length));
    }

    [Fact]
    public void Markdown_IsStripped_CodeTablesAndEmojiDropped_LinksKeepTheirText()
    {
        const string text =
            "# Your answer\n" +
            "**Bold** and _soft_ text with `code`, a [docs link](https://docs.example.com/a) and https://www.example.com/path?q=1 too.\n" +
            "```csharp\nvar x = 1;\n```\n" +
            "| a | b |\n|---|---|\n| 1 | 2 |\n" +
            "> Quoted line here 😀 done.\n" +
            "- bullet point_name stays\n";
        var chunks = AsyncChunks.Cut(text, new VoiceOutputSettings());

        Assert.Equal(
            [
                "Your answer",
                "Bold and soft text with code, a docs link and example.com too.",
                "Quoted line here done.",
                "bullet point_name stays"
            ],
            Texts(chunks));
    }

    [Fact]
    public void MarkdownKept_WhenStrippingIsOff()
    {
        var chunks = AsyncChunks.Cut("**Bold**   text\tnow.", new VoiceOutputSettings { StripMarkdown = false });
        Assert.Equal(["**Bold** text now."], Texts(chunks));
    }

    [Fact]
    public void ACodeBlockSpanningDeltas_IsNeverCutInside_AndNeverSpoken()
    {
        var chunker = new SpeechChunker(new VoiceOutputSettings());
        var chunks = new List<HPD.Agent.Voice.Pipeline.SpeechChunk>();
        foreach (var delta in new[] { "Here is code.\n```\nx = 1. ", "Done = 2.\n", "```\nAll set. Bye." })
            chunks.AddRange(chunker.Append(delta));
        chunks.AddRange(chunker.Complete());

        Assert.Equal(["Here is code.", "All set.", "Bye."], Texts(chunks));
    }

    [Fact]
    public void EachPiece_MapsItsTextBackToTheMessage()
    {
        const string text = "Say **hello** to [Ann](http://a.b) now. Then go.";
        var chunks = AsyncChunks.Cut(text, new VoiceOutputSettings());

        Assert.Equal(["Say hello to Ann now.", "Then go."], Texts(chunks));
        foreach (var chunk in chunks)
        {
            for (var i = 0; i < chunk.Text.Length; i++)
            {
                if (chunk.Text[i] != ' ')
                    Assert.Equal(chunk.Text[i], text[chunk.SourceMap[i]]);
            }
        }
        Assert.Equal(0, chunks[0].SourceStart);
        Assert.Equal(text.IndexOf("Then", StringComparison.Ordinal), chunks[1].SourceMap[0]);
        Assert.Equal([0, 1], chunks.Select(c => c.Index));
    }

    [Fact]
    public void Rewind_RecutsFromTheSpokenPart_WithTheNewText()
    {
        var chunker = new SpeechChunker(new VoiceOutputSettings());
        var first = chunker.Append("One. Two. Three.");
        Assert.Equal(["One.", "Two."], Texts(first));

        var rewound = chunker.Rewind("One. Four. Five.", from: first[0].SourceEnd, nextIndex: 1);
        rewound = [.. rewound, .. chunker.Complete()];

        Assert.Equal(["Four.", "Five."], Texts(rewound));
        Assert.Equal([1, 2], rewound.Select(c => c.Index));
    }
}
