namespace HPD.ML.DataSources.Tests;

using System.Buffers.Binary;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A file is untrusted input: damage ends in an error with the place, not in a crash or in unbounded memory.</summary>
public class ParquetHostileTests
{
    /// <summary>Opens and reads everything; any other exception than those a caller is told of fails the test.</summary>
    private static bool Reads(byte[] file, BatchPool pool, ParquetOptions options)
    {
        try
        {
            var data = ParquetDataHandle.Create([new MemoryRandomAccessSource(file, "damaged")], options);
            foreach (var batch in data.Batches(new() { Pool = pool, Threads = 1 }))
                batch.Dispose();
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or MemoryBudgetException)
        {
            Assert.NotEmpty(error.Message);
            return false;
        }
    }

    public static TheoryData<string> Files =>
    [
        "flat_v1_snappy.parquet", "flat_v2_zstd.parquet", "flat_plain_gzip.parquet", "flat_v2_lz4.parquet", "encodings_v1.parquet",
        "encodings_v2.parquet", "fixed_delta.parquet", "fallback.parquet", "decimal_integers.parquet", "int96.parquet",
        "nested_v1_snappy.parquet", "nested_v2_zstd.parquet", "nested_plain_gzip.parquet", "sorted.parquet",
        "apache/old_list_structure.parquet", "apache/repeated_primitive_no_list.parquet", "apache/finite_vector_v1.parquet",
        "apache/hadoop_lz4_compressed.parquet", "apache/nested_maps.snappy.parquet"
    ];

    // Bytes changed at random places, from fixed seeds so that a failure can be run again.
    [Theory]
    [MemberData(nameof(Files))]
    public void ChangedBytesEndInAnError(string name)
    {
        var original = File.ReadAllBytes(Fixtures.Path(name));
        var options = new ParquetOptions { MaxRowGroupBytes = 1 << 24, MaxPageBytes = 1 << 20, MaxDictionaryBytes = 1 << 20 };
        var pool = new BatchPool(1 << 26);
        var random = new Random(name.Length * 7919);
        int footer = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(original.Length - 8)) + 8;
        for (int round = 0; round < 1500; round++)
        {
            var file = (byte[])original.Clone();
            // Every third round in the footer, which steers everything else.
            var (from, to) = round % 3 == 0 ? (file.Length - footer, file.Length - 8) : (4, file.Length - footer);
            for (int change = random.Next(1, 5); change > 0; change--)
            {
                int at = random.Next(from, Math.Max(to, from + 1));
                file[at] = random.Next(4) switch
                {
                    0 => 0xFF,
                    1 => 0,
                    2 => (byte)(file[at] ^ (1 << random.Next(8))),
                    _ => (byte)random.Next(256)
                };
            }
            try
            {
                Reads(file, pool, options);
            }
            catch (Exception error)
            {
                Assert.Fail($"{name}, round {round}: {error}");
            }
        }
    }

    [Theory]
    [InlineData("flat_v1_snappy.parquet")]
    [InlineData("nested_v2_zstd.parquet")]
    public void ACutFileIsRefused(string name)
    {
        var original = File.ReadAllBytes(Fixtures.Path(name));
        var pool = new BatchPool(1 << 26);
        for (int length = 0; length < original.Length; length += length < 100 ? 1 : 211)
            Assert.False(Reads(original[..length], pool, new()));
    }

    [Fact]
    public void AFooterLengthBeyondTheFileTakesNoMemory()
    {
        byte[] file = [.. "PAR1"u8, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0x7F, .. "PAR1"u8];
        long before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<InvalidDataException>(() => ParquetDataHandle.Create([new MemoryRandomAccessSource(file)]));
        Assert.Contains("more than the file holds", error.Message);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1 << 20);
    }

    [Theory]
    [InlineData(new byte[] { 0x29, 0xFC, 0xFF, 0xFF, 0xFF, 0x07 })]             // a schema of two thousand million elements
    [InlineData(new byte[] { 0x18, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F })]             // a text of four thousand million bytes
    [InlineData(new byte[] { 0x1C, 0x1C, 0x1C, 0x1C, 0x1C, 0x1C, 0x1C, 0x1C })] // structs in structs, cut off
    public void SizesInTheFooterAreCheckedAgainstIt(byte[] footer)
    {
        byte[] deep = [.. footer, .. footer.Length == 8 ? Enumerable.Repeat((byte)0x1C, 100_000) : []];
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, deep.Length);
        byte[] file = [.. "PAR1"u8, .. deep, .. length, .. "PAR1"u8];
        Assert.Throws<InvalidDataException>(() => ParquetDataHandle.Create([new MemoryRandomAccessSource(file)]));
    }

    [Fact]
    public void TheLimitsCanBeSet()
    {
        Assert.Contains("MaxFooterBytes", Error(new() { MaxFooterBytes = 100 }));
        Assert.Contains("over the limit", Error(new() { MaxPageBytes = 16 }));
        Assert.Contains("over the limit", Error(new() { MaxDictionaryBytes = 16 }));
        Assert.Contains("MaxRowGroupBytes", Error(new() { MaxRowGroupBytes = 1000 }));
        Assert.Contains("deep", Error(new() { MaxDepth = 2 }));

        static string Error(ParquetOptions options)
            => Assert.Throws<InvalidDataException>(() => Fixtures.Open("nested_v1_snappy.parquet", options).ToTable()).Message;
    }

    [Fact]
    public void ASmallBudgetIsAnErrorAndLeavesNothingTaken()
    {
        var pool = new BatchPool(1 << 12);
        Assert.Throws<MemoryBudgetException>(() => Fixtures.Open("flat_v1_snappy.parquet").Batches(new() { Pool = pool }).Count());
        Assert.Equal(0, pool.Used);
    }

    [Fact]
    public void AFileThatChangesWhileOpenIsRefused()
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, $"changing-{Guid.NewGuid():N}.parquet");
        File.Copy(Fixtures.Path("part-0.parquet"), path);
        try
        {
            var data = ParquetDataHandle.Create(path);
            File.Copy(Fixtures.Path("part-1.parquet"), path, overwrite: true);
            Assert.Throws<IOException>(() => data.ToTable());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
