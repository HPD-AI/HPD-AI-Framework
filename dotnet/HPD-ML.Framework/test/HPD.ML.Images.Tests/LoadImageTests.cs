namespace HPD.ML.Images.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;
using SkiaSharp;

public sealed class LoadImageTests : IDisposable
{
    private readonly PhotoFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static Table Files(params object[] files)
        => Table.From(("File", files.All(f => f is string) ? (Array)files.Cast<string>().ToArray() : files.Cast<byte[]>().ToArray()));

    private static float[] Numbers(object file, int width, int height)
        => Floats(ITransform.LoadImage("File", width, height).Apply(Files(file)), "Photo");

    private static float[] Floats(IDataHandle data, string column)
    {
        using var table = data.Select(column).ToTable();
        return (float[])table.Batches[0][column].GetValue(0)!;
    }

    [Fact]
    public void APhoto_BecomesRedGreenAndBlue_LineByLine()
    {
        // Every pixel is different, so that nothing can be in the wrong place.
        string file = _folder.Save("a.png", PhotoFolder.Draw(3, 2, (x, y) => new((byte)(10 + x), (byte)(100 + y), (byte)(200 + x + 10 * y))));
        float[] expected =
        [
            10, 11, 12, 10, 11, 12,
            100, 100, 100, 101, 101, 101,
            200, 201, 202, 210, 211, 212
        ];
        Assert.Equal(expected.Select(e => e / 255), Numbers(file, width: 3, height: 2));
        Assert.Equal(expected.Select(e => e / 255), Numbers(File.ReadAllBytes(file), width: 3, height: 2));

        var type = ITransform.LoadImage("File", width: 3, height: 2).GetOutputSchema(Files(file).Schema).Find("Photo")!.Type;
        Assert.Equal(DataType.Large(DataType.Vector(DataType.Float32, 3, 2, 3)), type);
    }

    [Theory]
    [InlineData(90, 30, 30, 30)] // wide
    [InlineData(30, 90, 30, 30)] // high
    [InlineData(900, 300, 30, 30)]
    [InlineData(9, 3, 30, 30)] // smaller than asked for
    public void AnotherShape_LosesItsSides_AndIsNotStretched(int width, int height, int toWidth, int toHeight)
    {
        // The middle third is green, and the outer ones are red.
        bool wide = width > height;
        string file = _folder.Save("a.png", PhotoFolder.Draw(width, height, (x, y) =>
            (wide ? x * 3 / width : y * 3 / height) == 1 ? SKColors.Lime : SKColors.Red));
        var numbers = Numbers(file, toWidth, toHeight);
        int count = toWidth * toHeight;
        // Next to the cut, the colours may mix.
        for (int y = 2; y < toHeight - 2; y++)
            for (int x = 2; x < toWidth - 2; x++)
                if (width >= 30 || (wide ? x : y) is > 6 and < 23)
                    Assert.Equal((0f, 1f, 0f), (numbers[y * toWidth + x], numbers[count + y * toWidth + x], numbers[2 * count + y * toWidth + x]));
    }

    [Fact]
    public void ASmallerPhoto_IsTheAverage_AndDoesNotSkipPixels()
    {
        // Lines of one pixel. Skipping pixels would give all black or all white.
        string file = _folder.Save("a.png", PhotoFolder.Draw(64, 64, (x, _) => x % 2 == 0 ? SKColors.Black : SKColors.White));
        Assert.All(Numbers(file, 16, 16), n => Assert.InRange(n, 0.45f, 0.55f));
    }

    [Theory]
    [MemberData(nameof(Origins))]
    public void APhotoOnItsSide_IsTurnedUpright(SKEncodedOrigin origin)
    {
        // Upright: red, green, blue and white in the four corners.
        SKColor[,] upright = { { SKColors.Red, SKColors.Lime }, { SKColors.Blue, SKColors.White } };
        // Where the file has the pixel that belongs at (x, y). This is what the EXIF standard says about each number.
        (int X, int Y) Stored(int x, int y, int w, int h) => (int)origin switch
        {
            1 => (x, y),
            2 => (w - 1 - x, y),
            3 => (w - 1 - x, h - 1 - y),
            4 => (x, h - 1 - y),
            5 => (y, x),
            6 => (y, w - 1 - x),
            7 => (h - 1 - y, w - 1 - x),
            _ => (h - 1 - y, x)
        };
        const int W = 64, H = 32;
        bool lies = (int)origin >= 5;
        var stored = new SKBitmap(new SKImageInfo(lies ? H : W, lies ? W : H, SKColorType.Rgba8888, SKAlphaType.Opaque));
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var (sx, sy) = Stored(x, y, W, H);
                stored.SetPixel(sx, sy, upright[y * 2 / H, x * 2 / W]);
            }
        byte[] jpeg = File.ReadAllBytes(_folder.Save("a.jpg", stored, SKEncodedImageFormat.Jpeg));
        string file = _folder.Save("b.jpg", WithOrigin(jpeg, (byte)origin));

        var numbers = Numbers(file, 16, 8);
        SKColor At(int x, int y) => new(
            (byte)MathF.Round(numbers[y * 16 + x]) == 1 ? (byte)255 : (byte)0,
            (byte)MathF.Round(numbers[128 + y * 16 + x]) == 1 ? (byte)255 : (byte)0,
            (byte)MathF.Round(numbers[256 + y * 16 + x]) == 1 ? (byte)255 : (byte)0);
        Assert.Equal([SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.White], new[] { At(3, 1), At(12, 1), At(3, 6), At(12, 6) });
    }

    public static TheoryData<SKEncodedOrigin> Origins => [.. Enum.GetValues<SKEncodedOrigin>().Distinct()];

    /// <summary>Puts the smallest EXIF block with an orientation into a JPEG.</summary>
    private static byte[] WithOrigin(byte[] jpeg, byte origin)
    {
        byte[] exif =
        [
            0xFF, 0xE1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, // little endian, and the list starts at 8
            1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, origin, 0, 0, 0, // one entry: orientation
            0, 0, 0, 0
        ];
        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }

    [Fact]
    public void WhereAPhotoIsTransparent_ItIsWhite()
    {
        string file = _folder.Save("a.png", PhotoFolder.Draw(2, 1, (x, _) => x == 0 ? SKColors.Transparent : new(0, 0, 0, 51)));
        Assert.Equal([1, 0.8f, 1, 0.8f, 1, 0.8f], Numbers(file, 2, 1), (a, b) => MathF.Abs(a - b) < 0.005f);
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void LargePhotos_LookTheSame_AsWhenTheyAreReadWhole(SKEncodedImageFormat format)
    {
        SKColor Smooth(int x, int y) => new((byte)(x * 255 / 799), (byte)(y * 255 / 599), 128);
        var fromLarge = Numbers(_folder.Save("a", PhotoFolder.Draw(800, 600, Smooth), format), 40, 30);
        var fromPng = Numbers(_folder.Save("b", PhotoFolder.Draw(800, 600, Smooth)), 40, 30);
        Assert.Equal(fromPng, fromLarge, (a, b) => MathF.Abs(a - b) < 0.03f);
    }

    // ── What goes wrong ──────────────────────────────────────────

    [Fact]
    public void APhotoThatCannotBeRead_SaysWhichAndWhy()
    {
        string Error(object file) => Assert.Throws<InvalidOperationException>(() => Numbers(file, 4, 4)).Message;

        string missing = Path.Combine(_folder.Path, "gone.jpg");
        Assert.Equal($"The photo '{missing}' does not exist. ", Error(missing));
        Assert.Contains(Directory.GetCurrentDirectory(), Error("gone.jpg"));
        Assert.Contains("of a kind that cannot be read. JPEG", Error(_folder.Save("text.jpg", "This is not a photo at all"u8.ToArray())));
        Assert.Contains("is empty, damaged", Error(_folder.Save("empty.jpg", [])));
        Assert.Contains("name of the file is missing", Error(""));
        var gap = ITransform.LoadImage("File", 4, 4).Apply(Table.From(("File", new string?[] { null })));
        Assert.Contains("name of the file is missing", Assert.Throws<InvalidOperationException>(() => Floats(gap, "Photo")).Message);
        Assert.StartsWith("The photo is", Error(new byte[] { 1, 2, 3 }));

        var random = new Random(1);
        byte[] whole = File.ReadAllBytes(_folder.Save("a.jpg", PhotoFolder.Draw(64, 64, (_, _) => new((uint)random.Next() | 0xFF000000)), SKEncodedImageFormat.Jpeg));
        Assert.Contains("the end of the photo is missing", Error(_folder.Save("half.jpg", whole[..(whole.Length / 2)])));
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(4, -1)]
    public void ASizeBelowOne_IsAnError(int width, int height)
        => Assert.Throws<ArgumentOutOfRangeException>(() => ITransform.LoadImage("File", width, height));

    [Fact]
    public void AWrongColumn_IsAnErrorBeforeTraining()
    {
        var data = Table.From(("File", new[] { 1f }));
        var pipeline = ITransform.LoadImage("File", 4, 4) | ILearner.MinMaxNormalize("File");
        Assert.Contains("column 'File' holds Float32, but the name of a file or its bytes is needed",
            Assert.ThrowsAny<Exception>(() => pipeline.Fit(data)).Message);
    }

    // ── When it is read ──────────────────────────────────────────

    [Fact]
    public void NothingIsRead_UntilSomeoneAsksForTheNumbers()
    {
        // The photo does not exist, so reading it anywhere would be an error.
        var photos = ITransform.LoadImage("File", 4, 4).Apply(
            Table.From(("File", new[] { "no.jpg", "no.jpg" }), ("Key", new[] { 0, 1 }), ("Gap", new[] { 1f, float.NaN })));
        var kept = (ITransform.KeyToValue("Key", ["a", "b"], "Name")
            | ITransform.Hash("Name", outputColumn: "Hash")
            | ITransform.ReplaceMissing("Gap", new ReplacementValue(0f))
            | ITransform.ConvertType("Key", typeof(float))
            | new ColumnRenameTransform("Photo", "Picture")
            | new ColumnCopyTransform("Picture", "Copy")).Apply(photos).ToTable();
        var (first, second) = kept.Split(0.5, seed: 1);

        foreach (var part in new[] { kept, first.ToTable(), second.ToTable(new() { Order = Order.Shuffled(1) }) })
        {
            Assert.False(float.IsNaN(part.ReadSingles("Gap")[0]));
            foreach (string column in (string[])["Picture", "Copy"])
                Assert.Contains("'no.jpg' does not exist", Assert.Throws<InvalidOperationException>(() => Floats(part, column)).Message);
        }
    }

    [Fact]
    public void ASavedStep_ReadsTheSame()
    {
        string file = _folder.Save("a.png", PhotoFolder.Draw(9, 7, (x, y) => new((byte)(x * 20), (byte)(y * 30), 7)));
        var stream = new MemoryStream();
        var step = ITransform.LoadImage("File", width: 5, height: 3, output: "Picture");
        new ZipSerializer().Save(new Model(step, new PipelineParameters([]), Contract: null), SaveContent.PipelineTopology, new ZipFormat(), stream);
        stream.Position = 0;
        var loaded = Assert.IsType<LoadImageTransform>(new ZipSerializer().LoadTransform(new ZipFormat(), stream));
        Assert.Equal(("File", 5, 3, "Picture"), (loaded.Column, loaded.Width, loaded.Height, loaded.Output));
        Assert.Equal(Floats(step.Apply(Files(file)), "Picture"), Floats(loaded.Apply(Files(file)), "Picture"));
    }
}
