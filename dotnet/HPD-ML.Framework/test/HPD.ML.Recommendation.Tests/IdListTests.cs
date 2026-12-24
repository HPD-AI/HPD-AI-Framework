namespace HPD.ML.Recommendation.Tests;

using HPD.ML.Core;

public class IdListTests
{
    public static TheoryData<Array> Arrays => [
        new[] { "b", "a", "\ud800" }, new[] { 3, -1, 2 }, new[] { 3L, long.MinValue, 2 }, new[] { 3u, 1u, uint.MaxValue },
        new[] { 3ul, 1ul, ulong.MaxValue }, new short[] { 3, -1, 2 }, new ushort[] { 3, 1, 2 }, new byte[] { 3, 1, 2 }, new sbyte[] { 3, -1, 2 }];

    [Theory]
    [MemberData(nameof(Arrays))]
    public void EveryTypeOfId_KeepsItsTypeAndOrder(Array values)
    {
        var ids = IdList.Of(values);
        Assert.Equal(values.GetType().GetElementType(), ids.Type);
        Assert.Equal(values.Cast<object>(), ids);
        Assert.Equal([0, 1, 2], values.Cast<object>().Select(ids.IndexOf));

        var (collected, places) = IdList.Collect(InMemoryDataHandle.FromColumns(("Id", values)), "Id");
        Assert.Equal(ids.Type, collected.Type);
        Assert.Equal([0, 1, 2], places);
    }

    [Fact]
    public void AnyWholeNumber_FindsTheSameNumber()
    {
        var ids = IdList.Of(new long[] { 7, 8 });
        Assert.Equal(1, ids.IndexOf(8));
        Assert.Equal(1, ids.IndexOf((byte)8));
        Assert.Equal(-1, ids.IndexOf(ulong.MaxValue));
        Assert.Equal(-1, IdList.Of(new byte[] { 1 }).IndexOf(1000));
    }

    [Fact]
    public void AnIdOfAnotherKind_IsAnError()
    {
        var error = Assert.Throws<ArgumentException>(() => IdList.Of(new[] { 7 }).IndexOf("Anna"));
        Assert.StartsWith("the text 'Anna' cannot be an id here, because the model was trained on Int32 ids.", error.Message);
        error = Assert.Throws<ArgumentException>(() => IdList.Of(new[] { "Anna" }).IndexOf(7));
        Assert.StartsWith("7 (Int32) cannot be an id here, because the model was trained on String ids.", error.Message);
        Assert.Throws<ArgumentNullException>(() => IdList.Of(new[] { "Anna" }).IndexOf(null!));
    }

    [Fact]
    public void AListOfWhatCannotBeIds_IsRefused()
    {
        Assert.Contains("not Double", Assert.Throws<ArgumentException>(() => IdList.Of(new[] { 1.0 })).Message);
        Assert.Contains("twice", Assert.Throws<ArgumentException>(() => IdList.Of(new[] { 1, 1 })).Message);
        Assert.Contains("missing", Assert.Throws<ArgumentException>(() => IdList.Of(new[] { "a", null })).Message);
    }
}
