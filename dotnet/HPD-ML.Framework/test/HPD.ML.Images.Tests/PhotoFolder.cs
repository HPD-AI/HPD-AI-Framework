namespace HPD.ML.Images.Tests;

using SkiaSharp;

/// <summary>A folder for the photos of one test, which goes away with it.</summary>
public sealed class PhotoFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("hpd-photos").FullName;

    public string Save(string name, SKBitmap photo, SKEncodedImageFormat format = SKEncodedImageFormat.Png, int quality = 100)
    {
        using (photo)
        using (var data = photo.Encode(format, quality))
            return Save(name, data.ToArray());
    }

    public string Save(string name, byte[] bytes)
    {
        string path = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>A photo with a colour for each pixel.</summary>
    public static SKBitmap Draw(int width, int height, Func<int, int, SKColor> color)
    {
        var photo = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                photo.SetPixel(x, y, color(x, y));
        return photo;
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
