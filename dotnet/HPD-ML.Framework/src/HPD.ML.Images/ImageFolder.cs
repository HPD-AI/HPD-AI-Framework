namespace HPD.ML.Images;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Finds the photos in a folder.</summary>
internal static class ImageFolder
{
    private static readonly string[] Readable = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"];
    private static readonly string[] Unreadable = [".heic", ".heif", ".avif", ".tif", ".tiff"];

    /// <summary>All photos in it and in the folders inside it.</summary>
    public static IDataHandle Load(string folder)
    {
        string[] files = Photos(folder);
        return files.Length > 0
            ? InMemoryDataHandle.FromColumns(("File", files))
            : throw new InvalidOperationException($"There are no photos in '{folder}'.");
    }

    /// <summary>One folder for each class, or an error.</summary>
    public static string[] ClassesOf(string folder)
    {
        string[] classes = Folders(folder);
        if (classes.Length == 0)
            throw new InvalidOperationException(
                $"There are no folders in '{folder}'. Put the photos of each class in a folder with its name, such as " +
                $"'{Path.Combine(folder, "cats")}'. If they have no classes, leave out 'classes'.");
        if (classes.FirstOrDefault(c => Photos(Path.Combine(folder, c)).Length == 0) is { } empty)
            throw new InvalidOperationException($"There are no photos in '{Path.Combine(folder, empty)}', so a network cannot learn that class.");
        return classes;
    }

    private static string[] Folders(string folder)
        => [.. Directory.GetDirectories(Existing(folder)).Select(d => Path.GetFileName(d)!).Where(d => !d.StartsWith('.')).Order(StringComparer.Ordinal)];

    public static IDataHandle Load(string folder, IReadOnlyList<string> classes)
    {
        if (classes.GroupBy(c => c).FirstOrDefault(c => c.Count() > 1) is { } twice)
            throw new ArgumentException($"The class '{twice.Key}' is given twice.", nameof(classes));
        var numbers = classes.Index().ToDictionary(c => c.Item, c => c.Index, StringComparer.Ordinal);
        var files = new List<string>();
        var labels = new List<int>();
        foreach (string name in Folders(folder))
        {
            if (!numbers.TryGetValue(name, out int number))
                throw new InvalidOperationException(
                    $"The folder '{Path.Combine(folder, name)}' is none of the classes, which are: {string.Join(", ", classes)}.");
            string[] photos = Photos(Path.Combine(folder, name));
            files.AddRange(photos);
            labels.AddRange(Enumerable.Repeat(number, photos.Length));
        }
        if (files.Count == 0)
            throw new InvalidOperationException($"There are no photos in folders in '{folder}'. The classes are: {string.Join(", ", classes)}.");
        return InMemoryDataHandle.FromColumns(("File", files.ToArray()), ("Class", labels.ToArray()));
    }

    // In a fixed order, because the order in which a disk gives them differs from one computer to the next.
    private static string[] Photos(string folder)
    {
        string[] files = [.. Directory.EnumerateFiles(Existing(folder), "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar).Any(part => part.StartsWith('.')))];
        if (files.Where(f => Has(f, Unreadable)).Order(StringComparer.Ordinal).FirstOrDefault() is { } unreadable)
            throw new InvalidOperationException(
                $"'{unreadable}' is a kind of photo that cannot be read. Save it as JPEG or PNG, or take it out of the folder.");
        return [.. files.Where(f => Has(f, Readable)).Order(StringComparer.Ordinal)];
    }

    private static bool Has(string file, string[] extensions) => extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    private static string Existing(string folder)
        => Directory.Exists(folder) ? folder : throw new DirectoryNotFoundException($"There is no folder '{Path.GetFullPath(folder)}'.");
}
