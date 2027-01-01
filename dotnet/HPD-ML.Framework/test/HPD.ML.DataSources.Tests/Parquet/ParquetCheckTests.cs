namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

/// <summary>What is noticed of damaged pages and of files that changed since a position was saved.</summary>
public sealed class ParquetCheckTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("parquet-check-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed record Page(int Group, string Column, int Number, int Body, int Length, uint? Crc, bool Dictionary);

    /// <summary>Every page of a file, by its headers.</summary>
    private static List<Page> Pages(byte[] file)
    {
        int footer = BitConverter.ToInt32(file, file.Length - 8);
        var metadata = FileMetadata.Parse(file.AsSpan(file.Length - 8 - footer, footer));
        var tree = new SchemaTree(metadata.Schema, 64);
        var pages = new List<Page>();
        for (int g = 0; g < metadata.RowGroups.Count; g++)
            for (int c = 0; c < metadata.RowGroups[g].Columns.Count; c++)
            {
                var chunk = metadata.RowGroups[g].Columns[c];
                var range = ParquetPlanner.Chunk(chunk, file.Length - 8 - footer);
                var column = tree.Columns.Single(n => n.Leaves.Any(l => l.Leaf!.Column == c)).Name;
                int at = (int)range.Start;
                for (int number = 0; at < range.Start + range.Length; number++)
                {
                    var header = PageHeader.Parse(file.AsSpan(at), out int length);
                    pages.Add(new(g, column, number, at + length, header.Compressed, header.Crc, header.Type == PageHeader.DictionaryPage));
                    at += length + header.Compressed;
                }
            }
        return pages;
    }

    private static byte[] Bytes(string name) => File.ReadAllBytes(Fixtures.Path(name));

    private static byte[] Flipped(byte[] file, int at)
    {
        var damaged = (byte[])file.Clone();
        damaged[at] ^= 1;
        return damaged;
    }

    private static Table Load(byte[] file, ParquetOptions? options = null, string name = "damaged.parquet")
        => ParquetDataHandle.Create([new MemoryRandomAccessSource(file, name)], options).ToTable();

    [Theory]
    [InlineData("crc_v1.parquet", "flat.json")]
    [InlineData("crc_v2.parquet", "flat.json")]
    [InlineData("crc_nested.parquet", "nested.json")]
    public void ReadsFilesWithChecksums(string file, string expected)
    {
        Assert.All(Pages(Bytes(file)), page => Assert.NotNull(page.Crc));
        var values = Fixtures.Expected(expected);
        var data = Fixtures.Open(file);
        Fixtures.Matches(data, values.Where(v => data.Schema.Fields.Any(f => f.Name == v.Key)).ToDictionary());
    }

    [Theory]
    [InlineData("crc_v1.parquet")]
    [InlineData("crc_v2.parquet")]
    [InlineData("crc_nested.parquet")]
    public void ADamagedPageIsNamed(string name)
    {
        var file = Bytes(name);
        var pages = Pages(file);
        Assert.Contains(pages, p => p.Dictionary);
        foreach (var page in pages)
            foreach (int at in new[] { page.Body, page.Body + page.Length - 1 })
            {
                var error = Assert.Throws<InvalidDataException>(() => Load(Flipped(file, at)));
                Assert.Contains($"'damaged.parquet', row group {page.Group}: Column '{page.Column}'", error.Message);
                Assert.Contains($"page {page.Number} (counting from 0; a {(page.Dictionary ? "dictionary" : "data")} page", error.Message);
                Assert.Contains("does not match its checksum", error.Message);
            }
    }

    [Theory]
    [InlineData("datapage_v1-uncompressed-checksum.parquet")]
    [InlineData("datapage_v1-snappy-compressed-checksum.parquet")]
    [InlineData("plain-dict-uncompressed-checksum.parquet")]
    [InlineData("rle-dict-snappy-checksum.parquet")]
    public void AcceptsTheChecksumsOfAnotherWriter(string name)
        => Assert.True(Fixtures.Open("apache/" + name).ToTable().RowCount > 0);

    [Theory]
    [InlineData("datapage_v1-corrupt-checksum.parquet", "Column 'a': ", "page 0")]
    [InlineData("rle-dict-uncompressed-corrupt-checksum.parquet", "Column '", "page 0")]
    public void RefusesTheWrongChecksumsOfAnotherWriter(string name, string column, string page)
    {
        var error = Assert.Throws<InvalidDataException>(() => Fixtures.Open("apache/" + name).ToTable());
        Assert.Contains(column, error.Message);
        Assert.Contains(page, error.Message);
        Assert.Contains("does not match its checksum", error.Message);
        Assert.True(Fixtures.Open("apache/" + name, new() { VerifyPageChecksums = false }).ToTable().RowCount > 0);
    }

    [Fact]
    public void APageThatIsNotReadIsNotChecked()
    {
        var file = Bytes("crc_v1.parquet");
        var page = Pages(file).First(p => p.Column == "double");
        Assert.Equal(240, Load(Flipped(file, page.Body), new() { Columns = ["id"] }).RowCount);
    }

    /// <summary>A value of a plain page of fallback.parquet, which has no checksums, changed: the footer stays.</summary>
    private static byte[] OtherValue()
    {
        var file = Bytes("fallback.parquet");
        var page = Pages(file).First(p => p.Column == "int64" && !p.Dictionary);
        Assert.Null(page.Crc);
        return Flipped(file, page.Body + page.Length - 1);
    }

    [Fact]
    public void WithoutChecksumsDamagedValuesAreRead()
    {
        var sound = Load(Bytes("fallback.parquet")).Batches[0]["int64"];
        var damaged = Load(OtherValue()).Batches[0]["int64"];
        Assert.False(sound.Column<long>().Values.SequenceEqual(damaged.Column<long>().Values));
    }

    private static async Task<ReadPosition> Saved(IDataHandle data)
    {
        await using var reader = data.Read(Options);
        (await reader.NextAsync())!.Dispose();
        return ReadPosition.Parse(reader.Position.ToString());
    }

    private static ReadOptions Options => new() { BatchRows = 10, Order = Order.Shuffled(1) };

    private static string Refused(IDataHandle data, ReadPosition from)
        => Assert.Throws<InvalidOperationException>(() => data.Read(Options with { From = from })).Message;

    private static void Taken(IDataHandle data, ReadPosition from)
        => Assert.NotEmpty(Passes.Ids(data, Options with { From = from }));

    private string Write(string name, byte[] bytes, DateTime written)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, written);
        return path;
    }

    private static readonly DateTime Then = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task APositionIsRefusedAfterValuesChangedUnderTheSameFooterAndLength()
    {
        var path = Write("a.parquet", Bytes("fallback.parquet"), Then);
        var position = await Saved(ParquetDataHandle.Create(path));
        Taken(ParquetDataHandle.Create(path), position);

        Write("a.parquet", OtherValue(), Then.AddSeconds(1));
        var changed = ParquetDataHandle.Create(path);
        Assert.Contains("written since", Refused(changed, position));
        // What decides the order is the same; only the version tells them apart.
        var now = await Saved(changed);
        Assert.Equal(position.Data, now.Data);
        Assert.NotEqual(position.Version, now.Version);
    }

    [Fact]
    public async Task ACopyHoldsWithItsTimesOrWithANamedVersion()
    {
        var bytes = Bytes("fallback.parquet");
        var original = ParquetDataHandle.Create(Write("a.parquet", bytes, Then));
        var position = await Saved(original);
        Taken(ParquetDataHandle.Create(Write("kept.parquet", bytes, Then)), position);

        var later = Write("later.parquet", bytes, Then.AddDays(1));
        Refused(ParquetDataHandle.Create(later), position);

        var named = new ParquetOptions { Version = "revision 3" };
        position = await Saved(ParquetDataHandle.Create(Path.Combine(_folder, "a.parquet"), named));
        Taken(ParquetDataHandle.Create(later, named), position);
        Refused(ParquetDataHandle.Create(later, named with { Version = "revision 4" }), position);
    }

    private sealed class NoVersion(byte[] bytes) : IRandomAccessSource
    {
        private readonly MemoryRandomAccessSource _inner = new(bytes);
        public string Name => _inner.Name;
        public long Length => _inner.Length;
        public string? Version => null;

        public ValueTask ReadAsync(IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into, CancellationToken ct)
            => _inner.ReadAsync(ranges, into, ct);
    }

    [Fact]
    public async Task APositionIsNotTakenUpWhereASourceCannotTell()
    {
        var data = ParquetDataHandle.Create([new NoVersion(Bytes("fallback.parquet"))]);
        var position = await Saved(data);
        Assert.Null(position.Version);
        Assert.Contains("ParquetOptions.Version", Refused(data, position));

        var named = ParquetDataHandle.Create([new NoVersion(Bytes("fallback.parquet"))], new() { Version = "etag" });
        Taken(named, await Saved(named));
    }

    [Fact]
    public async Task BytesInMemoryAreToldApartByTheirHash()
    {
        var position = await Saved(ParquetDataHandle.Create([new MemoryRandomAccessSource(Bytes("fallback.parquet"))]));
        Taken(ParquetDataHandle.Create([new MemoryRandomAccessSource(Bytes("fallback.parquet"))]), position);
        Refused(ParquetDataHandle.Create([new MemoryRandomAccessSource(OtherValue())]), position);
    }

    [Fact]
    public void AFileWrittenWhileOpenIsRefused()
    {
        var data = ParquetDataHandle.Create(Write("a.parquet", Bytes("fallback.parquet"), Then));
        Write("a.parquet", OtherValue(), Then.AddSeconds(1));
        Assert.Throws<IOException>(() => data.ToTable());
    }
}
