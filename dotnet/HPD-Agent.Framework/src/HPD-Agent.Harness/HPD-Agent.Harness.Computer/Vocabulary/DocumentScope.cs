using System.Buffers;
using System.Text;
using System.Text.Json;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// The directories in which the helper may look for a file an app saved: the desktop's folders and its home. The helper can see more than the
/// desktop's apps can, and an agent chooses the names it looks for, so every path is compared as it is once its links are followed.
/// </summary>
internal sealed class DocumentScope
{
    /// <summary>The variable that lists the directories, as a JSON array: a path can hold any separator.</summary>
    public const string Variable = "HPD_COMPUTER_DOCUMENTS";

    private const int MaxLinks = 40;

    private readonly string[] _resolved;

    public DocumentScope(IEnumerable<string> directories)
    {
        Directories = [.. directories.Where(d => d.Length > 0 && DocumentFiles.IsLocal(d)).Select(Path.TrimEndingDirectorySeparator).Distinct(DocumentFiles.PathComparer)];
        _resolved = [.. Directories.Select(Resolve).OfType<string>()];
    }

    /// <summary>As they were given, most likely first.</summary>
    public IReadOnlyList<string> Directories { get; }

    /// <summary>What the variable says; without it, or when any of it cannot be read, no directory: a mistake must not open more than was meant.</summary>
    public static DocumentScope FromEnvironment()
    {
        if (global::System.Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } json)
        {
            try
            {
                using var read = JsonDocument.Parse(json);
                return new([.. read.RootElement.EnumerateArray().Select(d => d.GetString() ?? throw new JsonException("A directory is null."))]);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        }
        return new([]);
    }

    /// <summary>The home of this user alone, for a program that looks at its own desktop.</summary>
    public static DocumentScope Home() => new([global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.UserProfile)]);

    public static string Write(IEnumerable<string> directories)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var directory in directories) json.WriteStringValue(directory);
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Whether a path, with every link in it followed, is in one of the directories.</summary>
    public bool Contains(string path) => DocumentFiles.IsLocal(path) && Resolve(path) is { } real && _resolved.Any(d => Below(real, d));

    private static bool Below(string path, string directory)
    {
        var how = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return path.StartsWith(directory, how) && (path.Length == directory.Length || Path.EndsInDirectorySeparator(directory) || path[directory.Length] == Path.DirectorySeparatorChar);
    }

    /// <summary>The path without a link in it; null when that is on another machine, does not end, or cannot be read.</summary>
    private static string? Resolve(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            for (var links = 0; links <= MaxLinks; links++)
            {
                if (FirstLink(full) is not var (link, target, rest)) return Path.TrimEndingDirectorySeparator(full);
                var to = Path.Combine(Path.GetDirectoryName(link)!, target);
                if (!DocumentFiles.IsLocal(Path.Combine(to, "x"))) return null; // the root of a drive is local too
                full = Path.GetFullPath(rest.Length == 0 ? to : Path.Combine(to, rest));
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static (string Link, string Target, string Below)? FirstLink(string full)
    {
        var root = Path.GetPathRoot(full)!;
        for (var at = root.Length; at < full.Length;)
        {
            var end = full.IndexOf(Path.DirectorySeparatorChar, at);
            if (end < 0) end = full.Length;
            var here = full[..end];
            if (new FileInfo(here).LinkTarget is { } target) return (here, target, full[Math.Min(end + 1, full.Length)..]);
            at = end + 1;
        }
        return null;
    }
}
