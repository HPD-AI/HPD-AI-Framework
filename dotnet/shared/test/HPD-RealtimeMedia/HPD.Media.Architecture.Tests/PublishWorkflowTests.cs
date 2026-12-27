#nullable enable

using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace HPD.Media.Architecture.Tests;

/// <summary>
/// The NuGet pack workflow, which the publish workflow calls, packs an explicit project list. These tests keep that list equal to the
/// packable projects under <c>src/</c>, so a new or removed project cannot drift out of the published set.
/// </summary>
public sealed partial class PublishWorkflowTests
{
    private const string SourcePrefix = "dotnet/shared/src/HPD-RealtimeMedia/src/";

    [Fact]
    public void PublishWorkflow_PacksEveryPackableSourceProject()
    {
        string[] packed = ReadPackedProjects();
        string[] packable = LoadSourceProjects()
            .Where(static project => project.IsPackable)
            .Select(static project => project.RelativePath)
            .Order(StringComparer.Ordinal)
            .ToArray();

        string[] missing = packable.Except(packed, StringComparer.Ordinal).ToArray();
        string[] extra = packed.Except(packable, StringComparer.Ordinal).ToArray();

        Assert.True(
            missing.Length == 0 && extra.Length == 0,
            $"The publish workflow's PROJECTS list must equal the packable projects in src/. Missing: [{string.Join(", ", missing)}]. Not packable or not found: [{string.Join(", ", extra)}].");
    }

    [Fact]
    public void PublishWorkflow_ListsEachProjectOnce()
    {
        string[] duplicates = ReadPackedProjects()
            .GroupBy(static path => path, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToArray();

        Assert.True(duplicates.Length == 0, $"The publish workflow lists projects more than once: {string.Join(", ", duplicates)}.");
    }

    [Fact]
    public void PublishWorkflow_ListsDependenciesBeforeDependents()
    {
        string[] packed = ReadPackedProjects();
        Dictionary<string, SourceProject> projects = LoadSourceProjects().ToDictionary(static project => project.RelativePath, StringComparer.Ordinal);
        var position = packed.Select(static (path, index) => (path, index)).ToDictionary(static pair => pair.path, static pair => pair.index, StringComparer.Ordinal);

        var violations = new List<string>();
        foreach (string path in packed)
        {
            if (!projects.TryGetValue(path, out SourceProject? project))
            {
                continue;
            }

            foreach (string reference in project.SourceReferences)
            {
                if (position.TryGetValue(reference, out int referenceIndex) && referenceIndex > position[path])
                {
                    violations.Add($"{Path.GetFileNameWithoutExtension(path)} before {Path.GetFileNameWithoutExtension(reference)}");
                }
            }
        }

        Assert.True(violations.Count == 0, $"The publish workflow packs a project before its dependency: {string.Join("; ", violations)}.");
    }

    [Fact]
    public void SourceProjects_AreAllPackableWithTheirFileNameAsPackageId()
    {
        string[] problems = LoadSourceProjects()
            .Where(static project => !project.IsPackable ||
                                     project.PackageId != Path.GetFileNameWithoutExtension(project.RelativePath) || !project.HasDescription)
            .Select(static project => $"{project.RelativePath} (IsPackable={project.IsPackable}, PackageId={project.PackageId ?? "<none>"}, Description={(project.HasDescription ? "set" : "missing")})")
            .ToArray();

        Assert.True(problems.Length == 0, $"Every src/ project ships as a package named after its project file, with a description: {string.Join("; ", problems)}.");
    }

    [Fact]
    public void VideoProjects_ArePublishedAndAreFrameworkComponents()
    {
        string[] video = LoadSourceProjects()
            .Select(static project => project.RelativePath)
            .Where(static path => path.Contains("/HPD-Video.", StringComparison.Ordinal) || path.Contains("/HPD-Media.Rtp.Video", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(8, video.Length);

        string[] packed = ReadPackedProjects();
        string framework = Path.Combine(FindRepositoryRoot().FullName, "dotnet", "HPD-AI");
        string manifest = File.ReadAllText(Path.Combine(framework, "manifest", "components.json"));
        string props = File.ReadAllText(Path.Combine(framework, "HPD-AI.Components.props"));
        foreach (string path in video)
        {
            Assert.Contains(path, packed);
            Assert.Contains(Path.GetFileName(path), manifest, StringComparison.Ordinal);
            Assert.Contains(Path.GetFileName(path), props, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpenH264Package_ShipsNoLibrary()
    {
        // The application supplies OpenH264 (its patent licence is the application's decision): the project packs no file of its own.
        DirectoryInfo directory = new(Path.Combine(FindRepositoryRoot().FullName, SourcePrefix, "HPD-Video.Codecs.OpenH264"));
        XDocument project = XDocument.Load(Path.Combine(directory.FullName, "HPD-Video.Codecs.OpenH264.csproj"));
        Assert.Empty(project.Descendants("None"));
        Assert.Empty(project.Descendants("Content"));
        Assert.False(Directory.Exists(Path.Combine(directory.FullName, "runtimes")));
    }

    [Theory]
    [InlineData("HPD-Audio.Codecs.Opus.Native", "OpusRequiredRuntimes", "stage-libopus", "prepare-libopus.cs")]
    [InlineData("HPD-Video.Codecs.Vpx.Native", "VpxRequiredRuntimes", "stage-libvpx", "prepare-libvpx.cs")]
    public void PublishWorkflow_StagesEveryRuntimeANativePackageRequires(string package, string property, string job, string script)
    {
        DirectoryInfo repositoryRoot = FindRepositoryRoot();
        XDocument project = XDocument.Load(Path.Combine(repositoryRoot.FullName, SourcePrefix, package, package + ".csproj"));
        string[] required = project.Descendants(property).Single().Value.Split(';');

        string workflow = File.ReadAllText(Path.Combine(repositoryRoot.FullName, ".github", "workflows", "pack-realtime-media-nuget.yml"));
        int start = workflow.IndexOf($"\n  {job}:", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The publish workflow has no {job} job.");
        Match next = Regex.Match(workflow[(start + 1)..], @"\n  [a-z][a-z-]*:\r?\n");
        string section = next.Success ? workflow.Substring(start, next.Index + 1) : workflow[start..];

        Assert.Contains(script, section, StringComparison.Ordinal);
        string[] staged = [.. Regex.Matches(section, "--rid ([a-z0-9-]+)").Select(static match => match.Groups[1].Value)];
        Assert.Equal(required.Order(StringComparer.Ordinal), staged.Order(StringComparer.Ordinal));
        Assert.Matches($@"needs: \[[^\]]*\b{job}\b[^\]]*\]", workflow);
    }

    [Fact]
    public void PublishWorkflow_PacksSctpBeforeTheWebRtcPackageThatUsesIt()
    {
        string[] packed = ReadPackedProjects();
        int sctp = Array.IndexOf(packed, SourcePrefix + "HPD-Media.Sctp/HPD-Media.Sctp.csproj");
        int webRtc = Array.IndexOf(packed, SourcePrefix + "HPD-Media.WebRTC/HPD-Media.WebRTC.csproj");
        Assert.True(sctp >= 0, "The publish workflow does not pack HPD-Media.Sctp.");
        Assert.True(sctp < webRtc, "HPD-Media.Sctp must be packed before HPD-Media.WebRTC.");
    }

    [Fact]
    public void PublishWorkflow_PacksLiveKitButNotItsProtobufGenerator()
    {
        DirectoryInfo repositoryRoot = FindRepositoryRoot();
        Assert.Contains(SourcePrefix + "HPD-Media.LiveKit/HPD-Media.LiveKit.csproj", ReadPackedProjects());
        Assert.Contains(SourcePrefix + "HPD-Calls.LiveKit/HPD-Calls.LiveKit.csproj", ReadPackedProjects());

        // The generator is a build tool: it emits checked-in code and never ships.
        string workflow = File.ReadAllText(Path.Combine(repositoryRoot.FullName, ".github", "workflows", "pack-realtime-media-nuget.yml"));
        Assert.DoesNotContain("ProtobufGenerator", workflow, StringComparison.Ordinal);
        XDocument generator = XDocument.Load(Path.Combine(
            repositoryRoot.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "tools", "HPD-RealtimeMedia.ProtobufGenerator", "HPD-RealtimeMedia.ProtobufGenerator.csproj"));
        Assert.Equal("false", generator.Descendants("IsPackable").Single().Value.Trim(), ignoreCase: true);
    }

    [Fact]
    public void PackWorkflow_CannotPublish_AndThePublishWorkflowPushesWhatItPacked()
    {
        string workflows = Path.Combine(FindRepositoryRoot().FullName, ".github", "workflows");
        string pack = File.ReadAllText(Path.Combine(workflows, "pack-realtime-media-nuget.yml"));
        Assert.DoesNotContain("nuget push", pack, StringComparison.Ordinal);
        Assert.DoesNotContain("secrets", pack, StringComparison.Ordinal);

        string publish = File.ReadAllText(Path.Combine(workflows, "publish-realtime-media-nuget.yml"));
        Assert.Contains("uses: ./.github/workflows/pack-realtime-media-nuget.yml", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet pack", publish, StringComparison.Ordinal);
        Assert.Matches(@"\n  publish:\r?\n(?s:.*?)needs: \[[^\]]*\bpack\b[^\]]*\]", publish);
    }

    [Fact]
    public void ProjectPathPattern_MatchesOnlyRealtimeMediaSourceProjects()
    {
        Assert.Matches(ProjectPath(), "\"dotnet/shared/src/HPD-RealtimeMedia/src/HPD-Buffers/HPD-Buffers.csproj\"");
        Assert.Matches(ProjectPath(), "dotnet/shared/src/HPD-RealtimeMedia/src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj");
        Assert.DoesNotMatch(ProjectPath(), "dotnet/shared/src/HPD-Events/HPD-Events.csproj");
        Assert.DoesNotMatch(ProjectPath(), "dotnet/shared/src/HPD-RealtimeMedia/examples/Foo/Foo.csproj");
    }

    // A quoted path to a src/<dir>/<name>.csproj project, as the workflow's PROJECTS array writes it.
    [GeneratedRegex(@"dotnet/shared/src/HPD-RealtimeMedia/src/(?<dir>[A-Za-z0-9.\-]+)/(?<name>[A-Za-z0-9.\-]+)\.csproj")]
    private static partial Regex ProjectPath();

    private static string[] ReadPackedProjects()
    {
        string workflow = File.ReadAllText(Path.Combine(FindRepositoryRoot().FullName, ".github", "workflows", "pack-realtime-media-nuget.yml"));

        int start = workflow.IndexOf("PROJECTS=(", StringComparison.Ordinal);
        Assert.True(start >= 0, "The publish workflow has no PROJECTS=( array.");
        int end = workflow.IndexOf(')', start + "PROJECTS=(".Length);
        Assert.True(end > start, "The publish workflow's PROJECTS=( array is not closed.");

        string[] packed = ProjectPath()
            .Matches(workflow[start..end])
            .Select(static match => match.Value)
            .ToArray();
        Assert.NotEmpty(packed);
        return packed;
    }

    private static SourceProject[] LoadSourceProjects()
    {
        DirectoryInfo repositoryRoot = FindRepositoryRoot();
        string sourceRoot = Path.Combine(repositoryRoot.FullName, SourcePrefix);
        return Directory.EnumerateDirectories(sourceRoot)
            .SelectMany(static directory => Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly))
            .Select(path => ReadProject(repositoryRoot.FullName, path))
            .ToArray();
    }

    private static SourceProject ReadProject(string repositoryRoot, string projectPath)
    {
        XDocument document = XDocument.Load(projectPath);
        string? property(string name) => document
            .Descendants(name)
            .Select(static element => element.Value.Trim())
            .FirstOrDefault(static value => value.Length > 0);

        string projectDirectory = Path.GetDirectoryName(projectPath)!;
        string[] sourceReferences = document
            .Descendants("ProjectReference")
            .Select(static element => element.Attribute("Include")?.Value)
            .Where(static include => !string.IsNullOrWhiteSpace(include))
            .Select(include => ToRelative(repositoryRoot, Path.GetFullPath(Path.Combine(projectDirectory, include!.Replace('\\', '/')))))
            .Where(static path => path.StartsWith(SourcePrefix, StringComparison.Ordinal))
            .ToArray();

        // The repository's Directory.Build.props defaults IsPackable to false, so a project packs only when it opts in.
        return new SourceProject(
            ToRelative(repositoryRoot, projectPath),
            string.Equals(property("IsPackable"), "true", StringComparison.OrdinalIgnoreCase),
            property("PackageId"),
            property("Description") is not null,
            sourceReferences);
    }

    private static string ToRelative(string repositoryRoot, string path) =>
        Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/');

    private static DirectoryInfo FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, ".github", "workflows", "pack-realtime-media-nuget.yml")) &&
                Directory.Exists(Path.Combine(current.FullName, SourcePrefix)))
            {
                return current;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root holding .github/workflows/pack-realtime-media-nuget.yml.");
    }

    private sealed record SourceProject(
        string RelativePath,
        bool IsPackable,
        string? PackageId,
        bool HasDescription,
        IReadOnlyList<string> SourceReferences);
}
