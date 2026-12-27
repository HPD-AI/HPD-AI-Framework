namespace HPD.ML.Images;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public static class ImageExtensions
{
    extension(ITransform)
    {
        /// <summary>
        /// Reads photos as numbers: red, green and blue × height × width, from 0 to 1. A photo is turned upright and
        /// scaled until it fills the size, and what sticks out at the sides is cut off. It is read when it is needed.
        /// </summary>
        /// <param name="column">Holds the name of a file, or a <c>byte[]</c> with what is in it.</param>
        /// <param name="width">In pixels. Every photo gets this size.</param>
        /// <param name="height">In pixels.</param>
        /// <param name="output">The new column.</param>
        public static ITransform LoadImage(string column, int width, int height, string output = "Photo")
            => new LoadImageTransform(column, width, height, output);
    }

    extension(IDataHandle)
    {
        /// <summary>The names of all photos in a folder, and in folders inside it, in the column <c>File</c>.</summary>
        public static IDataHandle LoadImageFolder(string folder) => ImageFolder.Load(folder);

        /// <summary>
        /// The names of photos in the column <c>File</c>, and in <c>Class</c> the number of the folder they are in.
        /// </summary>
        /// <param name="folder">Has a folder for each class, such as <c>cats</c> and <c>dogs</c>.</param>
        /// <param name="classes">The names of those folders, in alphabetical order. The first is class 0.</param>
        public static IDataHandle LoadImageFolder(string folder, out string[] classes)
        {
            classes = ImageFolder.ClassesOf(folder);
            return ImageFolder.Load(folder, classes);
        }

        /// <summary>The same for more photos of classes that you know, such as those to measure a model with.</summary>
        /// <param name="folder">Has a folder for each class, or for some of them.</param>
        /// <param name="classes">The first is class 0.</param>
        public static IDataHandle LoadImageFolder(string folder, IReadOnlyList<string> classes) => ImageFolder.Load(folder, classes);
    }
}

/// <summary>How models with photos are saved.</summary>
internal sealed class ImageCodecs : IPackageCodecs
{
    public void AddTo(ICodecRegistry registry)
        => registry.AddTransform<LoadImageTransform>("hpd.ml.load-image", 1,
            (t, w) => { w.Write(t.Column); w.Write(t.Width); w.Write(t.Height); w.Write(t.Output); },
            r => new(r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadString()));
}
