using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.DataSources.Tests.Sources;

public sealed class SourceTests : IDisposable
{
    private const int Rows = 10_000;    // three blocks

    private static readonly long[] All = [.. Enumerable.Range(0, Rows).Select(i => (long)i)];

    private readonly string _folder = Directory.CreateTempSubdirectory("sources").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Save(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string? Text(int i) => i % 7 == 0 ? null : i % 500 == 1 ? $"two\nlines, \"quoted\" é {i}" : $"é{i}";
    private static int? Gap(int i) => i % 3 == 0 ? null : i;

    private ScanNode Open(string format)
    {
        var rows = Enumerable.Range(0, Rows);
        static string Json(int i) =>
            $"{{\"id\":{i},\"gap\":{(Gap(i) is { } g ? g.ToString() : "null")},\"half\":{i}.5,\"yes\":{(i % 2 == 0 ? "true" : "false")}"
            + (Text(i) is { } t ? $",\"text\":\"{t.Replace("\"", "\\\"").Replace("\n", "\\n")}\"}}" : "}");
        return format switch
        {
            "csv" => CsvSource.Open(Save("a.csv", "id,gap,half,yes,text\n" + string.Concat(rows.Select(i =>
                $"{i},{Gap(i)},{i}.5,{(i % 2 == 0 ? "true" : "false")},{(Text(i) is { } t ? $"\"{t.Replace("\"", "\"\"")}\"" : "")}\r\n")))),
            "jsonl" => JsonSource.Open(Save("a.jsonl", string.Join("\n", rows.Select(Json)) + "\n\n")),
            _ => JsonSource.Open(Save("a.json", "[\n" + string.Join(",\n", rows.Select(Json)) + "]"))
        };
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("jsonl")]
    [InlineData("json")]
    public void GivesTypedValuesAndReturnsTheMemory(string format)
    {
        var data = Open(format);
        Assert.Equal(Rows, data.RowCount);
        Assert.Equal([DataType.Int32, DataType.Int32, DataType.Float64, DataType.Bool, DataType.Text], data.Schema.Fields.Select(f => f.Type));

        using var pool = new BatchPool(1 << 28, fillReturned: true);
        foreach (int batchRows in (int[])[5, 4096, 9000])
        {
            int i = 0;
            foreach (var batch in data.Batches(new() { BatchRows = batchRows, Pool = pool }))
                using (batch)
                    for (int row = 0; row < batch.Rows; row++, i++)
                    {
                        Assert.Equal(i, batch.Column<int>("id")[row]);
                        Assert.Equal(Gap(i) is null, batch["gap"].IsMissing(row));
                        Assert.Equal(Gap(i) ?? 0, batch.Column<int>("gap")[row]);
                        Assert.Equal(i + 0.5, batch.Column<double>("half")[row]);
                        Assert.Equal(i % 2 == 0, batch.Column<bool>("yes")[row]);
                        Assert.Equal(Text(i), batch["text"].Text().GetString(row));
                        Assert.Equal(i, batch.Sources[row].Row);
                    }
            Assert.Equal(Rows, i);
        }
        Assert.Equal(0, pool.Used);
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("jsonl")]
    [InlineData("json")]
    public async Task ResumesAndPartsAtAnyThreadCount(string format)
    {
        var data = Open(format);
        using var pool = new BatchPool(1 << 28, fillReturned: true);
        foreach (var order in Passes.Orders)
        {
            var options = new ReadOptions { Order = order, BatchRows = 911, Columns = ["id", "text"], Pool = pool };
            var given = Passes.Ids(data, options with { Threads = 1 });
            Assert.Equal(All, given.SelectMany(b => b).Order());
            Passes.Same(given, Passes.Ids(data, options with { Threads = 6 }));
            await Passes.ResumesAsUninterrupted(data, options with { Threads = 3 });
            await Passes.ResumesAsUninterrupted(data.Where(new ColumnName<int>("gap") > 100), options with { Part = Part.Of(1, 3, PartEnd.Pad) });
            Passes.PartsCover(data, options, 3, All);
        }
        Assert.Equal(0, pool.Used);
    }

    [Fact]
    public async Task APositionHoldsForTheSameContentOnly()
    {
        var path = Save("p.csv", "id\n" + string.Join("\n", All));
        ReadPosition position;
        await using (var reader = CsvSource.Open(path).Read(new() { BatchRows = 10, Order = Order.Shuffled(1) }))
        {
            (await reader.NextAsync())!.Dispose();
            position = reader.Position;
        }
        // A copy elsewhere, with another time, is the same data.
        var copy = Save("q.csv", File.ReadAllText(path));
        var options = new ReadOptions { BatchRows = 10, Order = Order.Shuffled(1), From = position };
        Assert.Equal(Passes.Ids(CsvSource.Open(path), options)[0], Passes.Ids(CsvSource.Open(copy), options)[0]);

        var opened = CsvSource.Open(path);
        File.AppendAllText(path, "\n5");
        Assert.Throws<IOException>(() => Passes.Ids(opened, new()));
        Assert.Throws<InvalidOperationException>(() => CsvSource.Open(path).Read(options));
    }

    [Fact]
    public void AFileWithoutRowsGivesNone()
    {
        var csv = CsvSource.Open(Save("e.csv", "a,b\n"), new CsvOptions { MaxRows = 0 });
        Assert.Equal((2, 0L), (csv.Schema.Count, csv.RowCount));
        Assert.Empty(Passes.Ids(csv, new() { Order = Order.Shuffled(1), Columns = [] }));
        Assert.Equal(0, JsonSource.Open(Save("e.jsonl", "")).RowCount);
        Assert.Equal(0, JsonSource.Open(Save("e.json", "[]")).RowCount);
    }

    [Fact]
    public void AnArrayFileThatIsNotOneIsRefused()
    {
        Assert.ThrowsAny<Exception>(() => JsonSource.Open(Save("o.json", "{\"a\":1}"), new() { IsJsonLines = false }));
        Assert.Contains("object", Assert.Throws<InvalidDataException>(() => JsonSource.Open(Save("n.json", "[1,2]"))).Message);
    }

    [Fact]
    public void CsvKeepsNaNApartFromMissingAndHonoursItsOptions()
    {
        var path = Save("o.csv", "﻿# made by hand\nx;name\n# a comment\nskipped;row\nNaN;' a '\n;\n 2 ;b\n3;''\n4;z\n");
        var data = CsvSource.Open(path, new CsvOptions { Separator = ';', Quote = '\'', CommentPrefix = '#', SkipRows = 1, MaxRows = 4 });
        using var table = data.ToTable();
        var batch = table.Batches[0];
        var x = batch.Column<double>("x");
        Assert.Equal(DataType.Float64, table.Schema["x"].Type);
        Assert.True(double.IsNaN(x[0]) && x.Validity[0]);
        Assert.False(x.Validity[1]);
        Assert.Equal((2.0, 3.0), (x[2], x[3]));
        var name = batch["name"].Text();
        Assert.Equal((" a ", null, "b", ""), (name.GetString(0), name.GetString(1), name.GetString(2), name.GetString(3)));

        Assert.Throws<InvalidOperationException>(() => CsvSource.Open(path, new CsvOptions
        {
            Separator = ';', Quote = '\'', CommentPrefix = '#', SkipRows = 1, MissingValuePolicy = MissingValuePolicy.Error
        }).ToTable());
    }

    [Fact]
    public void CsvReadsTheTypesItIsGiven()
    {
        var id = Guid.NewGuid();
        var path = Save("t.csv", $"day,at,stamp,money,id,small\n2024-02-29,13:14:15.5,2024-02-29T13:14:15+02:00,-12.50,{id},7\n,,,,,\n");
        var schema = new DataSchema(
            new DataField("day", DataType.Date), new DataField("at", DataType.Time(TimeUnit.Millisecond)),
            new DataField("stamp", DataType.Timestamp(TimeUnit.Second, "UTC")), new DataField("money", DataType.Decimal(10, 2)),
            new DataField("id", DataType.Uuid), new DataField("small", DataType.UInt8));
        using var table = CsvSource.Open(path, schema).ToTable();
        var batch = table.Batches[0];
        Assert.Equal(new DateOnly(2024, 2, 29), batch["day"].Typed<DateOnly>()[0]);
        Assert.Equal(new TimeOnly(13, 14, 15, 500), batch["at"].Typed<TimeOnly>()[0]);
        Assert.Equal(new DateTime(2024, 2, 29, 11, 14, 15, DateTimeKind.Utc), batch["stamp"].Typed<DateTime>()[0]);
        Assert.Equal(-12.50m, batch["money"].Typed<decimal>()[0]);
        Assert.Equal(id, batch["id"].Typed<Guid>()[0]);
        Assert.Equal(7, batch.Column<byte>("small")[0]);
        Assert.All(Enumerable.Range(0, 6), c => Assert.True(batch[c].IsMissing(1)));

        foreach (string bad in (string[])["day\n31-31-2024", "money\n1.005", "money\n123456789.00", "small\n256", "at\n13:14:15.0001"])
        {
            var name = bad.Split('\n')[0];
            var error = Assert.Throws<InvalidDataException>(() => CsvSource.Open(Save("b.csv", bad), new DataSchema(schema[name])).ToTable());
            Assert.Contains($"'{name}'", error.Message);
        }
    }

    [Fact]
    public void BytesThatAreNotUtf8AreRefusedUnlessReplacingIsAskedFor()
    {
        var path = Path.Combine(_folder, "u.csv");
        File.WriteAllBytes(path, [(byte)'a', (byte)'\n', 0xFF, (byte)'\n']);
        Assert.Throws<InvalidDataException>(() => CsvSource.Open(path));
        using var table = CsvSource.Open(path, new CsvOptions { ReplaceInvalidText = true }).ToTable();
        Assert.Equal("�", table.Batches[0]["a"].Text().GetString(0));

        File.WriteAllText(path, "a\né\n", System.Text.Encoding.Unicode);
        using var wide = CsvSource.Open(path).ToTable();
        Assert.Equal("é", wide.Batches[0]["a"].Text().GetString(0));
    }

    [Fact]
    public void JsonFlattensMapsAndHints()
    {
        var path = Save("f.jsonl", """
            {"a":{"b":1},"n":null,"list":[1,2],"when":"2024-01-02T03:04:05","m":5}
            {"a":null,"m":"x"}
            """);
        using var table = JsonSource.Open(path, new JsonOptions
        {
            MaxFlattenDepth = 2,
            PropertyMapping = new Dictionary<string, string> { ["a.b"] = "B" },
            TypeHints = new Dictionary<string, Type> { ["when"] = typeof(DateTime) }
        }).ToTable();
        var batch = table.Batches[0];
        Assert.Equal(["B", "n", "list", "when", "m"], table.Schema.Fields.Select(f => f.Name));
        Assert.Equal((1, true), (batch.Column<int>("B")[0], batch["B"].IsMissing(1)));
        Assert.Equal("[1,2]", batch["list"].Text().GetString(0));
        Assert.Equal(new DateTime(2024, 1, 2, 3, 4, 5), batch["when"].Typed<DateTime>()[0]);
        var m = batch["m"].Text();
        Assert.Equal(("5", "x"), (m.GetString(0), m.GetString(1)));

        var wrong = JsonSource.Open(Save("w.jsonl", "{\"v\":1}\n{\"v\":\"2\"}"), new JsonOptions { InferenceScanRows = 1 });
        Assert.Contains("'v'", Assert.Throws<InvalidDataException>(() => wrong.ToTable()).Message);
    }
}
