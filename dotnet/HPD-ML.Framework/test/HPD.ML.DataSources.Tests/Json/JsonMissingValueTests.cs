namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public sealed class JsonMissingValueTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    private JsonSource Load(MissingValuePolicy policy, bool isJsonLines, params string[] records)
    {
        File.WriteAllText(_path, isJsonLines ? string.Join('\n', records) : $"[{string.Join(',', records)}]");
        return JsonSource.Open(_path, new JsonOptions { MissingValuePolicy = policy });
    }

    private static List<T> Read<T>(IDataHandle data, string column) => data.Values<T>(column);

    // The second record has no value: the property is absent, or null.
    public static TheoryData<bool, string> NoValue => new()
    {
        { true, """{"id":2}""" }, { false, """{"id":2}""" },
        { true, """{"id":2,"n":null,"d":null,"t":null,"b":null}""" }, { false, """{"id":2,"n":null,"d":null,"t":null,"b":null}""" }
    };

    private const string Full = """{"id":1,"n":5,"d":1.5,"t":"x","b":true}""";

    [Theory]
    [MemberData(nameof(NoValue))]
    public void AValueThatIsNotThere_IsMissing_AndTheColumnTypesAreKept(bool isJsonLines, string record)
    {
        var lazy = Load(MissingValuePolicy.Missing, isJsonLines, Full, record);
        using var table = lazy.ToTable();
        foreach (var data in new IDataHandle[] { lazy, table })
        {
            Assert.Equal([5, null], Read<int?>(data, "n"));
            Assert.Equal([1.5, null], Read<double?>(data, "d"));
            Assert.Equal(["x", null], Read<string?>(data, "t"));
            Assert.Equal([true, null], Read<bool?>(data, "b"));
            Assert.Equal([5f, float.NaN], data.ReadSingles("n", MissingNumbers.NaN));
        }
    }

    [Theory]
    [MemberData(nameof(NoValue))]
    public void ErrorPolicy_NamesTheColumn(bool isJsonLines, string record)
    {
        var data = Load(MissingValuePolicy.Error, isJsonLines, Full, record);

        Assert.Equal([1, 2], Read<int>(data, "id"));
        Assert.Contains("'n'", Assert.Throws<InvalidOperationException>(() => Read<int>(data, "n")).Message);
        Assert.Contains("'t'", Assert.Throws<InvalidOperationException>(() => Read<string>(data, "t")).Message);
    }

    /// <summary>The reported case: the field first appears after many records without it.</summary>
    [Fact]
    public void AFieldThatAppearsLate_IsAColumn_AndTheEarlierRecordsLackIt()
    {
        var data = Load(MissingValuePolicy.Missing, true,
            [.. Enumerable.Repeat("""{"id":1}""", 150), """{"id":1,"late":7}"""]);

        Assert.Equal([.. Enumerable.Repeat((int?)null, 150), 7], Read<int?>(data, "late"));
    }

    [Theory]
    [InlineData(MissingValuePolicy.Missing)]
    [InlineData(MissingValuePolicy.Error)]
    public void AValueOfTheWrongType_IsAnErrorAndNotMissing(MissingValuePolicy policy)
    {
        File.WriteAllText(_path, """{"n":"abc"}""");
        var data = JsonSource.Open(_path, new JsonOptions
        {
            MissingValuePolicy = policy, TypeHints = new Dictionary<string, Type> { ["n"] = typeof(int) }
        });

        Assert.Throws<InvalidDataException>(() => Read<int>(data, "n"));
    }

    [Fact]
    public void NullsDoNotDecideTheType()
    {
        var data = Load(MissingValuePolicy.Missing, true, """{"n":null,"never":null}""", """{"n":4}""", """{"n":null}""");

        Assert.Equal(DataType.Int32, data.Schema["n"].Type);
        Assert.Equal(DataType.Text, data.Schema["never"].Type);
        Assert.Equal([null, 4, null], Read<int?>(data, "n"));
    }

    [Fact]
    public void ANullObject_LacksItsFlattenedValues()
    {
        var data = Load(MissingValuePolicy.Missing, true, """{"user":null}""", """{"user":{"age":30}}""", """{"user":{}}""");

        Assert.Equal("user.age", Assert.Single(data.Schema.Fields).Name);
        Assert.Equal([null, 30, null], Read<int?>(data, "user.age"));
    }

    /// <summary>Must be found, now that a value that is not found reads as a default.</summary>
    [Fact]
    public void ADotInAPropertyName_IsRead()
    {
        var data = Load(MissingValuePolicy.Error, true, """{"a.b":1,"c":{"d.e":2},"f.g":{"h":3}}""");

        Assert.Equal([1], Read<int>(data, "a.b"));
        Assert.Equal([2], Read<int>(data, "c.d.e"));
        Assert.Equal([3], Read<int>(data, "f.g.h"));
    }

    [Fact]
    public void ARecordThatIsNotAnObject_IsAnError()
    {
        File.WriteAllLines(_path, ["""{"n":1}""", "5"]);

        Assert.Throws<InvalidDataException>(() => Read<int>(JsonSource.Open(_path, new JsonOptions { InferenceScanRows = 1 }), "n"));
    }
}
