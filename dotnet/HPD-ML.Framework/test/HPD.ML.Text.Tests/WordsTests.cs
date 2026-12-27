namespace HPD.ML.Text.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;

public class WordsTests
{
    internal static IDataHandle Texts(params string?[] texts) => InMemoryDataHandle.FromColumns(("Review", texts));

    internal static int[][] Lists(IDataHandle data, string column = "Words")
    {
        var lists = new List<int[]>();
        using var cursor = data.GetCursor([column]);
        while (cursor.MoveNext())
            lists.Add(cursor.Current.GetValue<int[]>(column));
        return [.. lists];
    }

    private static string[] WordsOf(string text)
    {
        var words = Assert.IsType<WordList>(ILearner.Words("Review", max: 1000).Fit(Texts(text)).Parameters).Words;
        return [.. words.Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void TheMostFrequentWords_GetTheFirstNumbers()
    {
        var model = ILearner.Words("Review", max: 5).Fit(Texts("good film, good actors", "bad film; GOOD music", "a zoo"));
        // 2: good (3 times), 3: film (2), 4: a, the first in the alphabet of those that occur once. 1: not in the list.
        Assert.Equal(["good", "film", "a"], ((WordList)model.Parameters).Words);
        Assert.Equal([[2, 3], [4, 1, 2], []], Lists(model.Apply(Texts("Good film!", "A new good...", "?"))));
    }

    [Fact]
    public void NoWordIsDropped_BelowTheLimit()
        => Assert.Equal([[2, 3, 4], [5]], Lists(ILearner.Words("Review", max: 6).Fit(Texts("a b c", "d")).Apply(Texts("a b c", "d"))));

    [Theory]
    [InlineData("Don't stop. It’s 'fine' rock'n'roll", "don't", "fine", "it's", "rock'n'roll", "stop")]
    [InlineData("a-b_c/d 3.5 x2", "3", "5", "a", "b", "c", "d", "x2")]
    [InlineData("Ça ÉTÉ e\u0301te\u0301", "ça", "été")] // the accent as a sign of its own is the same letter
    [InlineData("हिन्दी में", "में", "हिन्दी")] // vowels that are signs of their own
    [InlineData("\U00010400 😀 ok", "ok", "\U00010428")] // letters of two chars, and a picture
    [InlineData("half \uD83D '' x' 'y", "half", "x", "y")]
    public void AWord_IsLettersAndDigits(string text, params string[] words) => Assert.Equal(words, WordsOf(text));

    [Fact]
    public void ATextThatIsNull_HasNoWords()
        => Assert.Equal([[], [2]], Lists(ILearner.Words("Review", max: 3).Fit(Texts(null, "a")).Apply(Texts(null, "a"))));

    [Fact]
    public void TheNewColumn_IsAListOfWholeNumbers_AndTheOthersStay()
    {
        var learner = ILearner.Words("Review", max: 10, output: "Ids");
        var data = Texts("a b");
        foreach (var schema in new[] { learner.GetOutputSchema(data.Schema), learner.Fit(data).Apply(data).Schema })
            Assert.Equal([("Review", typeof(string)), ("Ids", typeof(int[]))], schema.Columns.Select(c => (c.Name, c.Type.ClrType)));

        // Also in the place of the texts.
        var same = ILearner.Words("Review", max: 10, output: "Review").Fit(data).Apply(data);
        Assert.Equal("Review", Assert.Single(same.Schema.Columns).Name);
        Assert.Equal([[2, 3]], Lists(same, "Review"));
    }

    [Fact]
    public void WhatCannotBeLearned_SaysWhy()
    {
        Assert.Contains("at least 3", Assert.Throws<ArgumentOutOfRangeException>(() => ILearner.Words("Review", max: 2)).Message);
        Assert.Contains("not a single word in 'Review'", Assert.Throws<InvalidOperationException>(() => { ILearner.Words("Review", 9).Fit(Texts("", "?")); }).Message);
        var source = new CancellationTokenSource();
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ILearner.Words("Review", 9).FitAsync(new LearnerInput(Texts("a")), source.Token).GetAwaiter().GetResult());
    }

    [Fact]
    public void ASavedModel_KnowsTheSameWords()
    {
        var model = ILearner.Words("Review", max: 100).Fit(Texts("good été don't \uD83D x"));
        var stream = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), stream);
        stream.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), stream);
        Assert.Equal(((WordList)model.Parameters).Words, ((WordList)loaded.Parameters).Words);
        Assert.Equal([[3, 1, 2]], Lists(loaded.Apply(Texts("good bad don't"))));
    }
}
