namespace HPD.ML.Images;

using HPD.ML.Abstractions;
using SkiaSharp;

/// <summary>A photo that is read from its file, or from the bytes of one, when someone needs its numbers.</summary>
/// <param name="source">The name of a file, a <c>byte[]</c> with what is in it, or a <see cref="LargeValue"/> that gives those bytes.</param>
internal sealed class Photo(object? source, int width, int height) : LargeValue
{
    /// <summary>Reads only the start of the file.</summary>
    public override void Check() => Open().Dispose();

    /// <summary>Channels (red, green, blue) × height × width, each from 0 to 1.</summary>
    public override object Read()
    {
        using var codec = Open();
        bool lies = codec.EncodedOrigin is >= SKEncodedOrigin.LeftTop; // stored on its side
        float scale = lies
            ? Math.Max((float)width / codec.Info.Height, (float)height / codec.Info.Width)
            : Math.Max((float)width / codec.Info.Width, (float)height / codec.Info.Height);

        // A JPEG can be read at a part of its size, which is much faster. Twice the size needed loses nothing.
        var size = codec.GetScaledDimensions(Math.Min(1, scale * 2));
        using var pixels = new SKBitmap();
        if (!pixels.TryAllocPixels(new(size.Width, size.Height, SKColorType.Rgba8888,
                codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul, SKColorSpace.CreateSrgb())))
            throw new InvalidOperationException($"{Name} is too large to read: {codec.Info.Width} × {codec.Info.Height}.");
        var result = codec.GetPixels(pixels.Info, pixels.GetPixels());
        if (result != SKCodecResult.Success)
            throw new InvalidOperationException(result == SKCodecResult.IncompleteInput
                ? $"{Name} is incomplete: the end of the photo is missing."
                : $"{Name} is damaged ({result}).");

        using var photo = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque, SKColorSpace.CreateSrgb()));
        using (var canvas = new SKCanvas(photo))
        {
            canvas.Clear(SKColors.White); // what shows through a transparent one
            var upright = Upright(codec.EncodedOrigin, size.Width, size.Height);
            float w = lies ? size.Height : size.Width, h = lies ? size.Width : size.Height;
            float fit = Math.Max(width / w, height / h);
            canvas.Translate((width - w * fit) / 2, (height - h * fit) / 2); // what sticks out is cut off evenly
            canvas.Scale(fit);
            canvas.Concat(in upright);
            pixels.SetImmutable();
            using var image = SKImage.FromBitmap(pixels);
            canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        var bytes = photo.GetPixelSpan();
        int count = width * height, line = photo.RowBytes;
        var numbers = new float[3 * count];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                for (int channel = 0; channel < 3; channel++)
                    numbers[channel * count + y * width + x] = bytes[y * line + x * 4 + channel] / 255f;
        return numbers;
    }

    private string Name => source is string file ? $"The photo '{file}'" : "The photo";

    private SKCodec Open()
    {
        object? held = source is LargeValue later ? later.Read() : source;
        byte[] bytes = held switch
        {
            byte[] given => given,
            string { Length: > 0 } => [],
            null or "" => throw new InvalidOperationException("There is no photo: the name of the file is missing."),
            _ => throw new InvalidOperationException($"A photo is the name of a file or a byte[], not a {held.GetType().Name}.")
        };
        // The stream gives a clear error for a file that is missing or may not be read.
        Stream stream = held is string file ? OpenFile(file) : new MemoryStream(bytes, writable: false);
        var codec = SKCodec.Create(stream); // it closes the stream
        if (codec is not null)
            return codec;
        stream.Dispose();
        throw new InvalidOperationException($"{Name} is empty, damaged, or of a kind that cannot be read. JPEG, PNG, WebP, GIF and BMP can.");
    }

    private Stream OpenFile(string file)
    {
        try
        {
            return File.OpenRead(file);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException(
                $"{Name} does not exist. " + (Path.IsPathRooted(file) ? "" : $"It was looked for in '{Directory.GetCurrentDirectory()}'."), error);
        }
    }

    /// <summary>Turns a photo the way the camera was held. The file says which way, and its pixels are not turned.</summary>
    private static SKMatrix Upright(SKEncodedOrigin origin, float w, float h) => origin switch
    {
        // Each gives the new x (across, down, start) and the new y (across, down, start).
        SKEncodedOrigin.TopRight => new(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new(0, -1, h, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new(0, -1, h, -1, 0, w, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new(0, 1, 0, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity
    };
}
