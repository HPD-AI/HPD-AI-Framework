namespace HPD.ML.Images.Tests;

using HPD.ML.Abstractions;

public sealed class ImageFolderTests : IDisposable
{
    private readonly PhotoFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private (string File, int Class)[] Rows(IDataHandle data)
    {
        var rows = new List<(string, int)>();
        using var cursor = data.GetCursor(data.Schema.Columns.Select(c => c.Name));
        while (cursor.MoveNext())
            rows.Add((Path.GetRelativePath(_folder.Path, cursor.Current.GetValue<string>("File")).Replace('\\', '/'),
                cursor.Current.TryGetValue<int>("Class", out int number) ? number : -1));
        return [.. rows];
    }

    private void Touch(params string[] names)
    {
        foreach (string name in names)
            _folder.Save(name, []);
    }

    [Fact]
    public void EveryFolder_IsAClass()
    {
        Touch("dogs/2.jpg", "dogs/1.PNG", "cats/x.jpeg", "cats/old/y.webp", "cats/notes.txt", "cats/.hidden.jpg", ".git/z.jpg", "loose.jpg");
        var data = IDataHandle.LoadImageFolder(_folder.Path, out var classes);
        Assert.Equal(["cats", "dogs"], classes);
        Assert.Equal([("cats/old/y.webp", 0), ("cats/x.jpeg", 0), ("dogs/1.PNG", 1), ("dogs/2.jpg", 1)], Rows(data));
    }

    [Fact]
    public void MorePhotos_GetTheSameNumbers_AlsoWhenAClassIsNotThere()
    {
        Touch("dogs/1.jpg");
        Assert.Equal([("dogs/1.jpg", 1)], Rows(IDataHandle.LoadImageFolder(_folder.Path, ["cats", "dogs"])));
        Directory.CreateDirectory(Path.Combine(_folder.Path, "cats"));
        Assert.Single(Rows(IDataHandle.LoadImageFolder(_folder.Path, ["cats", "dogs"])));
        Assert.Contains("'cats' is given twice", Assert.Throws<ArgumentException>(() => IDataHandle.LoadImageFolder(_folder.Path, ["cats", "cats"])).Message);
        Assert.Contains("none of the classes, which are: cats, birds",
            Assert.Throws<InvalidOperationException>(() => IDataHandle.LoadImageFolder(_folder.Path, ["cats", "birds"])).Message);
    }

    [Fact]
    public void WithoutClasses_ThereAreOnlyFiles()
    {
        Touch("b.jpg", "a/c.gif", "a/readme.md");
        Assert.Equal([("a/c.gif", -1), ("b.jpg", -1)], Rows(IDataHandle.LoadImageFolder(_folder.Path)));
    }

    [Fact]
    public void AFolderThatCannotBeUsed_SaysWhy()
    {
        Assert.Contains("nowhere", Assert.Throws<DirectoryNotFoundException>(() => IDataHandle.LoadImageFolder("nowhere")).Message);
        Assert.Contains("There are no photos", Assert.Throws<InvalidOperationException>(() => IDataHandle.LoadImageFolder(_folder.Path)).Message);
        Touch("a.jpg");
        Assert.Contains("There are no folders", Assert.Throws<InvalidOperationException>(() => IDataHandle.LoadImageFolder(_folder.Path, out _)).Message);
        Touch("cats/a.jpg", "dogs/a.txt");
        Assert.Contains("dogs", Assert.Throws<InvalidOperationException>(() => IDataHandle.LoadImageFolder(_folder.Path, out _)).Message);
        Touch("dogs/iphone.HEIC");
        Assert.Contains("iphone.HEIC' is a kind of photo that cannot be read",
            Assert.Throws<InvalidOperationException>(() => IDataHandle.LoadImageFolder(_folder.Path, out _)).Message);
    }
}
