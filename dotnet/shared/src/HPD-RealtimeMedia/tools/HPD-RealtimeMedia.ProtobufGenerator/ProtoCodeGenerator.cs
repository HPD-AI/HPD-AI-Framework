namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>The generated sources: runtime files for the library and the test-only JSON writer.</summary>
public sealed class GeneratorResult
{
    public required GeneratorModel Model { get; init; }

    /// <summary>File name to content for <c>Protocol/Generated/</c> of the library.</summary>
    public required SortedDictionary<string, string> RuntimeFiles { get; init; }

    /// <summary>File name to content for the test project's <c>Generated/</c> folder.</summary>
    public required SortedDictionary<string, string> TestFiles { get; init; }
}

/// <summary>Runs the generator: parse, resolve the closure of the manifest's roots, emit.</summary>
public static class ProtoCodeGenerator
{
    public const string ManifestFileName = "messages.txt";
    public const string DefaultTestNamespace = "HPD.Media.LiveKit.Tests.Generated";
    public const string TestFileName = "ProtoJson.g.cs";

    /// <summary>Generates from <c>messages.txt</c> and every <c>*.proto</c> file directly in <paramref name="contractsDirectory"/>.</summary>
    public static GeneratorResult GenerateFromDirectory(string contractsDirectory, string testNamespace = DefaultTestNamespace)
    {
        string manifest = File.ReadAllText(Path.Combine(contractsDirectory, ManifestFileName));
        var sources = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(contractsDirectory, "*.proto", SearchOption.TopDirectoryOnly))
        {
            sources[Path.GetFileName(path)] = File.ReadAllText(path);
        }

        return Generate(manifest, sources, testNamespace);
    }

    /// <summary>Generates from a manifest and <c>.proto</c> sources keyed by their import path.</summary>
    public static GeneratorResult Generate(string manifestText, IReadOnlyDictionary<string, string> protoSources, string testNamespace = DefaultTestNamespace)
    {
        GeneratorManifest manifest = GeneratorManifest.Parse(manifestText);
        var files = protoSources
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => ProtoParser.Parse(pair.Value.ReplaceLineEndings("\n"), pair.Key))
            .ToList();
        var schema = new ProtoSchema(files);
        var model = new GeneratorModel(schema, manifest);
        return new GeneratorResult
        {
            Model = model,
            RuntimeFiles = new CSharpEmitter(model).Emit(),
            TestFiles = new SortedDictionary<string, string>(StringComparer.Ordinal) { [TestFileName] = new JsonEmitter(model, testNamespace).Emit() },
        };
    }

    /// <summary>
    /// Writes <paramref name="files"/> into <paramref name="directory"/> and deletes other <c>*.g.cs</c> files there.
    /// Returns the names of files that changed or were deleted.
    /// </summary>
    public static IReadOnlyList<string> Write(IReadOnlyDictionary<string, string> files, string directory, bool checkOnly)
    {
        var changed = new List<string>();
        if (!checkOnly)
        {
            Directory.CreateDirectory(directory);
        }

        foreach ((string name, string content) in files)
        {
            string path = Path.Combine(directory, name);
            if (File.Exists(path) && File.ReadAllText(path).ReplaceLineEndings("\n") == content)
            {
                continue;
            }

            changed.Add(name);
            if (!checkOnly)
            {
                File.WriteAllText(path, content);
            }
        }

        if (Directory.Exists(directory))
        {
            foreach (string path in Directory.EnumerateFiles(directory, "*.g.cs").Order(StringComparer.Ordinal))
            {
                string name = Path.GetFileName(path);
                if (!files.ContainsKey(name))
                {
                    changed.Add(name);
                    if (!checkOnly)
                    {
                        File.Delete(path);
                    }
                }
            }
        }

        return changed;
    }
}
