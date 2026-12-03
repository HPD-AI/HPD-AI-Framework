#:property TargetFramework=net10.0
#:property PublishAot=false

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Assembles and checks an experimental HPD shared-runtime artifact; not an installer or release tool.
try
{
    if (args.Length == 0) throw new ArgumentException("Use create --assets PATH --output NEW_PATH --version X.Y.Z or verify --artifact PATH.");
    var options = ReadOptions(args[1..]);
    if (args[0] == "create") Create(Required(options, "--assets"), Required(options, "--output"), Required(options, "--version"), options);
    else if (args[0] == "verify") Verify(Required(options, "--artifact"), options);
    else throw new ArgumentException("The command must be create or verify.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Runtime artifact error: {ex.Message}");
    return 1;
}

static Dictionary<string, string> ReadOptions(string[] args)
{
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < args.Length; i += 2)
    {
        if (i + 1 >= args.Length || !args[i].StartsWith("--", StringComparison.Ordinal) || !result.TryAdd(args[i], args[i + 1]))
            throw new ArgumentException("Options must be unique --name value pairs.");
    }
    return result;
}
static string Required(Dictionary<string, string> options, string key) =>
    options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"Missing {key}.");
static void Only(Dictionary<string, string> options, params string[] allowed)
{
    foreach (var key in options.Keys) if (!allowed.Contains(key, StringComparer.Ordinal)) throw new ArgumentException($"Unknown option {key}.");
}
static bool Inside(string path, string root)
{
    var rel = Path.GetRelativePath(root, path);
    return rel == "." || (!Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
}
static string SafePath(string root, string relative)
{
    if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\\')) throw new InvalidDataException($"Invalid asset path: {relative}");
    var parts = relative.Split('/');
    if (parts.Any(p => p is "" or "." or "..")) throw new InvalidDataException($"Invalid asset path: {relative}");
    var full = Path.GetFullPath(Path.Combine(root, relative));
    if (!Inside(full, root)) throw new InvalidDataException($"Asset escapes its root: {relative}");
    return full;
}
static void RejectLinks(string root, string full)
{
    var relative = Path.GetRelativePath(root, full);
    var current = root;
    foreach (var part in relative.Split(Path.DirectorySeparatorChar))
    {
        current = Path.Combine(current, part);
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Symbolic links are not accepted in runtime assets: {current}");
    }
}
static IEnumerable<string> FilesWithoutLinks(string directory)
{
    foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
    {
        var attributes = File.GetAttributes(entry);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException($"Symbolic link in artifact: {entry}");
        if ((attributes & FileAttributes.Directory) != 0)
            foreach (var child in FilesWithoutLinks(entry)) yield return child;
        else yield return entry;
    }
}
static void ValidateGraph(JsonObject target, JsonObject libraries)
{
    foreach (var library in target)
    {
        if (!libraries.ContainsKey(library.Key)) throw new InvalidDataException($"Missing library metadata: {library.Key}");
        var entry = Object(library.Value, library.Key);
        if (entry["dependencies"] is not JsonObject dependencies) continue;
        foreach (var dependency in dependencies)
        {
            var identity = dependency.Key + "/" + Text(dependency.Value, "dependency version");
            if (!target.ContainsKey(identity)) throw new InvalidDataException($"Missing dependency graph entry: {identity} (required by {library.Key})");
        }
    }
}
static string LocalAssetPath(string kind, string path, JsonObject metadata)
{
    var local = metadata["localPath"]?.GetValue<string>();
    if (!string.IsNullOrEmpty(local)) return local;
    return kind switch { "runtime" => Path.GetFileName(path), "resources" => (metadata["locale"]?.GetValue<string>() ?? "") + "/" + Path.GetFileName(path), _ => path };
}
static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}
static void WriteJson(string path, JsonNode node) => File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
static JsonObject Object(JsonNode? n, string context) => n as JsonObject ?? throw new InvalidDataException($"Expected object: {context}");
static string Text(JsonNode? n, string context) => n?.GetValue<string>() ?? throw new InvalidDataException($"Missing string: {context}");

static void Create(string assetsArgument, string outputArgument, string version, Dictionary<string, string> options)
{
    Only(options, "--assets", "--output", "--version");
    if (!Regex.IsMatch(version, @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$", RegexOptions.CultureInvariant)) throw new ArgumentException("Version must be a stable numeric X.Y.Z value.");
    var assets = Path.GetFullPath(assetsArgument);
    var output = Path.GetFullPath(outputArgument);
    if (!Directory.Exists(assets)) throw new DirectoryNotFoundException($"Assets directory not found: {assets}");
    if (Directory.Exists(output) || File.Exists(output)) throw new IOException($"Output already exists: {output}");
    if (Inside(output, assets) || Inside(assets, output)) throw new IOException("Artifact and source assets must not contain one another.");
    var sourceDeps = Path.Combine(assets, "HPD-AI.deps.json");
    var deps = Object(JsonNode.Parse(File.ReadAllText(sourceDeps)), "source deps");
    var runtimeTarget = Text(Object(deps["runtimeTarget"], "runtimeTarget")["name"], "runtimeTarget.name");
    if (runtimeTarget != ".NETCoreApp,Version=v10.0") throw new InvalidDataException($"Expected a portable net10.0 deps target, found {runtimeTarget}.");
    var targets = Object(deps["targets"], "targets");
    var target = Object(targets[runtimeTarget], runtimeTarget);
    var libraries = Object(deps["libraries"], "libraries");
    ValidateGraph(target, libraries);
    var roots = target.Select(x => x.Key).Where(x => x.StartsWith("HPD-AI/", StringComparison.Ordinal)).ToArray();
    if (roots.Length != 1 || !libraries.ContainsKey(roots[0])) throw new InvalidDataException("Expected one HPD-AI project entry in the dependency graph.");
    var originalRoot = roots[0];
    var newRoot = "HPD.AI.Framework/" + version;
    if (target.ContainsKey(newRoot) || libraries.ContainsKey(newRoot)) throw new InvalidDataException("Framework identity already exists in dependency graph.");
    if (target.Any(pair => pair.Value is JsonObject item && item["dependencies"] is JsonObject dependencies && dependencies.ContainsKey("HPD-AI")))
        throw new InvalidDataException("Other entries refer to the umbrella identity; automatic renaming is unsafe.");

    var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var assetCount = 0;
    foreach (var library in target)
    {
        var entry = Object(library.Value, library.Key);
        foreach (var kind in new[] { "runtime", "native", "resources", "runtimeTargets" })
        {
            if (entry[kind] is null) continue;
            foreach (var asset in Object(entry[kind], library.Key + "/" + kind))
            {
                if (asset.Key.EndsWith("/_._", StringComparison.Ordinal)) continue;
                var metadata = Object(asset.Value, asset.Key);
                var local = LocalAssetPath(kind, asset.Key, metadata);
                var source = SafePath(assets, local);
                if (!File.Exists(source)) throw new FileNotFoundException($"Missing {kind} asset for {library.Key}: {local}", source);
                // The artifact must contain real files, not pointers back into an input directory.
                var current = new FileInfo(source);
                if (current.LinkTarget is not null) throw new InvalidDataException($"Linked asset is not accepted: {source}");
                var parent = current.Directory;
                while (parent is not null && Inside(parent.FullName, assets) && parent.FullName != assets)
                {
                    if (parent.LinkTarget is not null) throw new InvalidDataException($"Linked asset directory is not accepted: {parent.FullName}");
                    parent = parent.Parent;
                }
                if (paths.TryGetValue(local, out var previous) && previous != source) throw new InvalidDataException($"Conflicting asset path: {local}");
                paths[local] = source;
                assetCount++;
            }
        }
    }
    foreach (var required in new[] { "HPD-AI.dll", "HPD-Agent.dll", "HPD-OpenApi.Core.dll" })
        if (!paths.ContainsKey(required)) throw new InvalidDataException($"Required smoke-test assembly not in dependency graph: {required}");

    var rootTarget = target[originalRoot]!.DeepClone(); target.Remove(originalRoot); target.Add(newRoot, rootTarget);
    var rootLibrary = libraries[originalRoot]!.DeepClone(); libraries.Remove(originalRoot); libraries.Add(newRoot, rootLibrary);
    Directory.CreateDirectory(output);
    var frameworkRelative = $"shared/HPD.AI.Framework/{version}";
    var framework = SafePath(output, frameworkRelative);
    Directory.CreateDirectory(framework);
    var files = new JsonArray();
    foreach (var pair in paths.OrderBy(x => x.Key, StringComparer.Ordinal))
    {
        var destination = SafePath(framework, pair.Key);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(pair.Value, destination);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, File.GetUnixFileMode(pair.Value));
        files.Add((JsonNode)new JsonObject { ["path"] = frameworkRelative + "/" + pair.Key, ["sha256"] = Hash(destination), ["size"] = new FileInfo(destination).Length });
    }
    var depsFile = Path.Combine(framework, "HPD.AI.Framework.deps.json");
    WriteJson(depsFile, deps);
    var runtimeFile = Path.Combine(framework, "HPD.AI.Framework.runtimeconfig.json");
    File.WriteAllText(runtimeFile, "{\"runtimeOptions\":{\"tfm\":\"net10.0\",\"frameworks\":[{\"name\":\"Microsoft.NETCore.App\",\"version\":\"10.0.0\"},{\"name\":\"Microsoft.AspNetCore.App\",\"version\":\"10.0.0\"}]}}\n");
    foreach (var file in new[] { depsFile, runtimeFile })
        files.Add((JsonNode)new JsonObject { ["path"] = frameworkRelative + "/" + Path.GetFileName(file), ["sha256"] = Hash(file), ["size"] = new FileInfo(file).Length });
    var manifest = new JsonObject
    {
        ["schemaVersion"] = 1, ["artifactKind"] = "experimental-hpd-shared-runtime", ["releaseReady"] = false,
        ["frameworkName"] = "HPD.AI.Framework", ["frameworkVersion"] = version, ["targetFramework"] = "net10.0",
        ["sourceUmbrellaIdentity"] = originalRoot, ["sourceDepsSha256"] = Hash(sourceDeps),
        ["runtimeAssetEntries"] = assetCount, ["files"] = files
    };
    WriteJson(Path.Combine(output, "hpd-runtime-artifact.json"), manifest);
    Console.WriteLine($"Assembled {paths.Count} unique runtime assets ({assetCount} dependency entries) for HPD.AI.Framework {version}.");
    Console.WriteLine($"Experimental artifact: {output}");
    Console.WriteLine("Contains copied assets; requires .NET and ASP.NET Core 10. Not a supported release or SDK.");
}

static void Verify(string artifactArgument, Dictionary<string, string> options)
{
    Only(options, "--artifact");
    var artifact = Path.GetFullPath(artifactArgument);
    var manifest = Object(JsonNode.Parse(File.ReadAllText(Path.Combine(artifact, "hpd-runtime-artifact.json"))), "artifact manifest");
    if (manifest["schemaVersion"]?.GetValue<int>() != 1 || Text(manifest["artifactKind"], "artifactKind") != "experimental-hpd-shared-runtime" || Text(manifest["frameworkName"], "frameworkName") != "HPD.AI.Framework" || Text(manifest["targetFramework"], "targetFramework") != "net10.0" || manifest["releaseReady"]?.GetValue<bool>() != false)
        throw new InvalidDataException("Unsupported artifact manifest.");
    var version = Text(manifest["frameworkVersion"], "frameworkVersion");
    if (!Regex.IsMatch(version, @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$", RegexOptions.CultureInvariant)) throw new InvalidDataException("Invalid framework version.");
    var files = manifest["files"] as JsonArray ?? throw new InvalidDataException("Missing file list.");
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var prefix = $"shared/HPD.AI.Framework/{version}/";
    foreach (var node in files)
    {
        var entry = Object(node, "file entry");
        var path = Text(entry["path"], "file path");
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || !seen.Add(path)) throw new InvalidDataException($"Unexpected or duplicate file: {path}");
        var full = SafePath(artifact, path);
        if (!File.Exists(full)) throw new InvalidDataException($"Missing file: {path}");
        RejectLinks(artifact, full);
        var expectedSize = entry["size"]?.GetValue<long>() ?? throw new InvalidDataException($"Missing size: {path}");
        if (new FileInfo(full).Length != expectedSize || !string.Equals(Hash(full), Text(entry["sha256"], "sha256"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Checksum or size mismatch: {path}");
    }
    foreach (var required in new[] { "HPD-AI.dll", "HPD-Agent.dll", "HPD-OpenApi.Core.dll", "HPD.AI.Framework.deps.json", "HPD.AI.Framework.runtimeconfig.json" })
        if (!seen.Contains(prefix + required)) throw new InvalidDataException($"Manifest lacks required file: {required}");
    var framework = SafePath(artifact, prefix.TrimEnd('/'));
    foreach (var file in FilesWithoutLinks(framework))
    {
        var relative = Path.GetRelativePath(artifact, file).Replace(Path.DirectorySeparatorChar, '/');
        if (!seen.Contains(relative)) throw new InvalidDataException($"Unlisted artifact file: {relative}");
    }
    var deps = Object(JsonNode.Parse(File.ReadAllText(Path.Combine(framework, "HPD.AI.Framework.deps.json"))), "framework deps");
    var target = Object(Object(deps["targets"], "targets")[".NETCoreApp,Version=v10.0"], "net10.0 target");
    if (!target.ContainsKey("HPD.AI.Framework/" + version)) throw new InvalidDataException("Framework dependency identity does not match artifact version.");
    ValidateGraph(target, Object(deps["libraries"], "libraries"));
    var dependencyAssetCount = 0;
    foreach (var library in target)
    {
        var entry = Object(library.Value, library.Key);
        foreach (var kind in new[] { "runtime", "native", "resources", "runtimeTargets" })
        {
            if (entry[kind] is null) continue;
            foreach (var asset in Object(entry[kind], library.Key + "/" + kind))
            {
                if (asset.Key.EndsWith("/_._", StringComparison.Ordinal)) continue;
                var local = LocalAssetPath(kind, asset.Key, Object(asset.Value, asset.Key));
                SafePath(framework, local);
                if (!seen.Contains(prefix + local)) throw new InvalidDataException($"Dependency asset is not in artifact manifest: {local}");
                dependencyAssetCount++;
            }
        }
    }
    if (manifest["runtimeAssetEntries"]?.GetValue<int>() != dependencyAssetCount)
        throw new InvalidDataException("Dependency asset count does not match the manifest.");
    var runtime = Object(Object(JsonNode.Parse(File.ReadAllText(Path.Combine(framework, "HPD.AI.Framework.runtimeconfig.json"))), "runtime config")["runtimeOptions"], "runtimeOptions");
    if (Text(runtime["tfm"], "runtime tfm") != "net10.0" || runtime["frameworks"] is not JsonArray frameworks ||
        !frameworks.Any(x => x is JsonObject f && f["name"]?.GetValue<string>() == "Microsoft.NETCore.App" && f["version"]?.GetValue<string>() == "10.0.0") ||
        !frameworks.Any(x => x is JsonObject f && f["name"]?.GetValue<string>() == "Microsoft.AspNetCore.App" && f["version"]?.GetValue<string>() == "10.0.0"))
        throw new InvalidDataException("Framework runtime configuration is inconsistent.");
    Console.WriteLine($"Verified {seen.Count} files and checksums for experimental HPD.AI.Framework {version}.");
    Console.WriteLine("Checksums detect accidental changes but do not authenticate the artifact or validate feature behavior.");
}
