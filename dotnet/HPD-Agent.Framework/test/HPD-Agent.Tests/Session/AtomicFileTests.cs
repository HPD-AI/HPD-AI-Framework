using HPD.Agent;

namespace HPD.Agent.Tests.Session;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-atomic-file-").FullName;

    private string Target => Path.Combine(_directory, "session.json");
    private string Temporary => Path.Combine(_directory, "session.json.tmp");

    public AtomicFileTests()
    {
        File.WriteAllText(Target, "old");
        File.WriteAllText(Temporary, "new");
    }

    public static TheoryData<Exception> HeldOpen => new()
    {
        new UnauthorizedAccessException("held"),
        new IOException("held", unchecked((int)0x80070020))
    };

    [Theory]
    [MemberData(nameof(HeldOpen), DisableDiscoveryEnumeration = true)]
    public async Task Replace_WhileTheTargetIsHeldForAMoment_TriesAgain(Exception held)
    {
        var attempts = 0;

        await AtomicFile.ReplaceAsync(Temporary, Target, (from, to) =>
        {
            if (++attempts < 3)
                throw held;
            File.Move(from, to, overwrite: true);
        }, retry: true, CancellationToken.None);

        Assert.Equal(3, attempts);
        Assert.Equal("new", await File.ReadAllTextAsync(Target));
    }

    [Theory]
    [MemberData(nameof(HeldOpen), DisableDiscoveryEnumeration = true)]
    public async Task Replace_WhenTheTargetStaysHeld_FailsWithTheReason_AndLeavesNoTemporaryFile(Exception held)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            AtomicFile.ReplaceAsync(Temporary, Target, (_, _) => throw held, retry: true, CancellationToken.None));

        Assert.Same(held, error);
        Assert.Equal("old", await File.ReadAllTextAsync(Target));
        Assert.False(File.Exists(Temporary));
    }

    [Theory]
    [InlineData(true)] // another failure
    [InlineData(false)] // another system
    public async Task Replace_TriesOnceWhenWaitingCannotHelp(bool retry)
    {
        var attempts = 0;
        Exception failure = retry ? new IOException("disk full", unchecked((int)0x80070070)) : new UnauthorizedAccessException();

        await Assert.ThrowsAnyAsync<Exception>(() => AtomicFile.ReplaceAsync(Temporary, Target, (_, _) =>
        {
            attempts++;
            throw failure;
        }, retry, CancellationToken.None));

        Assert.Equal(1, attempts);
        Assert.False(File.Exists(Temporary));
    }

    [Fact]
    public async Task Replace_StopsWaitingWhenCancelled()
    {
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicFile.ReplaceAsync(Temporary, Target, (_, _) =>
        {
            cancel.Cancel();
            throw new UnauthorizedAccessException();
        }, retry: true, cancel.Token));

        Assert.False(File.Exists(Temporary));
    }

    // Only Windows refuses to replace an open file.
    [Fact]
    public async Task Replace_OnWindows_WaitsForAnotherHandleToClose()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var other = new FileStream(Target, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.ThrowsAny<Exception>(() => File.Move(Temporary, Target, overwrite: true));

        var replacing = AtomicFile.ReplaceAsync(Temporary, Target, CancellationToken.None);
        await other.DisposeAsync();
        await replacing;

        Assert.Equal("new", await File.ReadAllTextAsync(Target));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
