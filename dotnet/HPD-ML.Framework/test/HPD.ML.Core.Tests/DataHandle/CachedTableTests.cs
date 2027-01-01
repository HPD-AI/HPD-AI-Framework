using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests;

public class CachedTableTests
{
    [Fact]
    public void TheFirstAccess_ReadsTheSource_AndLaterOnesDoNot()
    {
        int reads = 0;
        using var cached = new CachedTable(new Watched(TestHelpers.CreateSimpleHandle(3), _ => reads++));

        _ = cached.Schema;
        Assert.Equal(0, reads);
        cached.Values<int>("Id");
        Assert.Equal(1, reads);
        cached.Values<int>("Id");
        Assert.Equal(1, reads);
    }

    [Fact]
    public void AReadThatFailed_IsTriedAgain()
    {
        int tries = 0;
        using var cached = new CachedTable(new Watched(TestHelpers.CreateSimpleHandle(3), _ =>
        {
            if (tries++ == 0)
                throw new IOException("Once.");
        }));

        Assert.Throws<IOException>(() => cached.ToTable(new() { Order = Order.Shuffled(1) }));
        Assert.Equal(3, cached.ToTable(new() { Order = Order.Shuffled(1) }).RowCount);
        Assert.Equal(2, tries);
    }

    [Fact]
    public void AfterDisposal_ItCannotBeRead()
    {
        var cached = new CachedTable(TestHelpers.CreateSimpleHandle(3));
        cached.Values<int>("Id");
        cached.Dispose();

        Assert.Throws<ObjectDisposedException>(() => cached.Values<int>("Id"));
    }
}

/// <summary>Somebody's own handle over other data, which says what is asked of it.</summary>
internal sealed class Watched(IDataHandle rows, Action<ReadOptions> onRead) : IDataHandle
{
    public DataSchema Schema => rows.Schema;
    public long? RowCount => rows.RowCount;

    public IBatchReader Read(ReadOptions options)
    {
        onRead(options);
        return rows.Read(options);
    }
}
