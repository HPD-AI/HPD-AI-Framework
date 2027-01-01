using System.Formats.Tar;
using HPD.Environment.Sandboxing.Container;

namespace HPD.Environment.Sandboxing.Tests;

public sealed class FolderArchiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-archive-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task AFolder_ComesOutAsItWentIn()
    {
        string from = Directory.CreateDirectory(Path.Combine(_root, "from")).FullName, to = Path.Combine(_root, "to");
        Directory.CreateDirectory(Path.Combine(from, "empty"));
        Directory.CreateDirectory(Path.Combine(from, "déjà vu", new string('d', 120)));
        string deep = Path.Combine("déjà vu", new string('d', 120), "x.bin");
        byte[] bytes = [0, 1, 255, 10];
        await File.WriteAllBytesAsync(Path.Combine(from, deep), bytes);
        await File.WriteAllTextAsync(Path.Combine(from, "none"), string.Empty);
        Directory.CreateDirectory(to);
        await File.WriteAllTextAsync(Path.Combine(to, "stays"), "here");

        Assert.Empty(await CopyAsync(from, to));

        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(to, deep)));
        Assert.True(Directory.Exists(Path.Combine(to, "empty")));
        Assert.Equal(0, new FileInfo(Path.Combine(to, "none")).Length);
        Assert.Equal("here", await File.ReadAllTextAsync(Path.Combine(to, "stays")));
    }

    [Fact]
    public async Task AScript_CanBeStartedWhereItComesOut()
    {
        string from = Directory.CreateDirectory(Path.Combine(_root, "from")).FullName, script = Path.Combine(from, "gradlew");
        await File.WriteAllTextAsync(script, "#!/bin/sh");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, (UnixFileMode)0b111_101_101);
        using var archive = new MemoryStream();
        Assert.Empty(await FolderArchive.WriteAsync(from, archive));
        archive.Position = 0;

        await using var tar = new TarReader(archive);
        Assert.Equal((UnixFileMode)0b111_101_101, (await tar.GetNextEntryAsync())!.Mode);
    }

    [Fact]
    public async Task AnEmptyFolder_IsAnArchiveToo()
    {
        string from = Directory.CreateDirectory(Path.Combine(_root, "from")).FullName;
        Assert.Empty(await CopyAsync(from, Path.Combine(_root, "to")));
    }

    [Theory]
    [InlineData("../out")]
    [InlineData("a/../../out")]
    [InlineData("/out")]
    public async Task ANameOutsideTheFolder_IsRefused(string name)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream([1]) }));
        Assert.False(File.Exists(Path.Combine(_root, "out")));
    }

    [SkippableFact]
    public async Task NothingIsWrittenThroughALink_AndLinksStayBehind()
    {
        Skip.If(OperatingSystem.IsWindows(), "Links need a right there.");
        string outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        string to = Directory.CreateDirectory(Path.Combine(_root, "to")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(to, "way"), outside);

        await Assert.ThrowsAsync<IOException>(() => ReadAsync(new PaxTarEntry(TarEntryType.RegularFile, "way/x") { DataStream = new MemoryStream([1]) }));
        Assert.Empty(Directory.GetFileSystemEntries(outside));

        Assert.Equal(["way (a link)"], await FolderArchive.WriteAsync(to, Stream.Null));
        Assert.Single(await ReadAsync(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "/etc" }));
        Assert.False(Path.Exists(Path.Combine(to, "link")));
    }

    private static async Task<IReadOnlyList<string>> CopyAsync(string from, string to)
    {
        using var archive = new MemoryStream();
        Assert.Empty(await FolderArchive.WriteAsync(from, archive));
        archive.Position = 0;
        return await FolderArchive.ReadAsync(archive, to);
    }

    private async Task<IReadOnlyList<string>> ReadAsync(TarEntry entry)
    {
        using var archive = new MemoryStream();
        await using (var tar = new TarWriter(archive, leaveOpen: true))
            await tar.WriteEntryAsync(entry);
        archive.Position = 0;
        return await FolderArchive.ReadAsync(archive, Path.Combine(_root, "to"));
    }
}
