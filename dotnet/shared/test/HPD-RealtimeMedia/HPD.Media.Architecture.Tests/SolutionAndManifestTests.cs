#nullable enable

using System.Text.Json;
using System.Xml.Linq;

namespace HPD.Media.Architecture.Tests;

/// <summary>
/// The solution file and the framework component manifest list the projects of the library. These tests keep both equal to
/// the projects on disk, so a new, renamed or removed project cannot drift out of either (design section 9).
/// </summary>
public sealed class SolutionAndManifestTests
{
    private const string LibraryRoot = "dotnet/shared/src/HPD-RealtimeMedia";
    private const string TestRoot = "dotnet/shared/test/HPD-RealtimeMedia";

    [Fact]
    public void Solution_ListsEveryProjectOfTheLibraryAndItsTests()
    {
        DirectoryInfo repository = FindRepositoryRoot();
        string solutionDirectory = Path.Combine(repository.FullName, LibraryRoot);
        XDocument solution = XDocument.Load(Path.Combine(solutionDirectory, "HPD-RealtimeMedia.slnx"));

        string[] listed = [.. solution.Descendants("Project")
            .Select(static element => (string)element.Attribute("Path")!)
            .Select(path => ToRelative(repository.FullName, Path.GetFullPath(Path.Combine(solutionDirectory, path.Replace('\\', '/')))))
            .Order(StringComparer.Ordinal)];
        string[] onDisk = [.. EnumerateProjects(repository.FullName, LibraryRoot + "/src")
            .Concat(EnumerateProjects(repository.FullName, LibraryRoot + "/tools"))
            .Concat(EnumerateProjects(repository.FullName, TestRoot))
            .Order(StringComparer.Ordinal)];

        string[] missing = [.. onDisk.Except(listed, StringComparer.Ordinal)];
        string[] stale = [.. listed.Except(onDisk, StringComparer.Ordinal)];
        Assert.True(
            missing.Length == 0 && stale.Length == 0,
            $"HPD-RealtimeMedia.slnx must list exactly the projects under src, tools and the test folder. Missing: [{string.Join(", ", missing)}]. Not on disk: [{string.Join(", ", stale)}].");
        Assert.Equal(listed.Length, listed.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void ComponentManifest_ListsEveryPackableLibraryProject()
    {
        DirectoryInfo repository = FindRepositoryRoot();
        string manifestPath = Path.Combine(repository.FullName, "dotnet", "HPD-AI", "manifest", "components.json");
        // The manifest's paths are relative to dotnet/HPD-AI, the folder holding the generated props file.
        string manifestDirectory = Path.GetDirectoryName(Path.GetDirectoryName(manifestPath)!)!;
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        string[] listed = [.. manifest.RootElement.GetProperty("projects").EnumerateArray()
            .Select(static entry => entry.GetProperty("project").GetString()!)
            .Select(path => ToRelative(repository.FullName, Path.GetFullPath(Path.Combine(manifestDirectory, path))))
            .Order(StringComparer.Ordinal)];

        // The projects the publish workflow packs are the packable ones: each of them is a framework component.
        string[] packable = [.. EnumerateProjects(repository.FullName, LibraryRoot + "/src")
            .Where(path => IsPackable(Path.Combine(repository.FullName, path)))
            .Order(StringComparer.Ordinal)];
        Assert.NotEmpty(packable);

        string[] missing = [.. packable.Except(listed, StringComparer.Ordinal)];
        Assert.True(
            missing.Length == 0,
            $"dotnet/HPD-AI/manifest/components.json must list every packable HPD-RealtimeMedia project; run manifest/sync_manifest.py --write after adding them. Missing: [{string.Join(", ", missing)}].");

        string[] stale = [.. listed
            .Where(static path => path.StartsWith(LibraryRoot + "/", StringComparison.Ordinal))
            .Where(path => !File.Exists(Path.Combine(repository.FullName, path)))];
        Assert.True(stale.Length == 0, $"The component manifest lists HPD-RealtimeMedia projects that do not exist: [{string.Join(", ", stale)}].");
    }

    [Fact]
    public void GeneratedComponentProps_ListTheSameProjectsAsTheManifest()
    {
        // sync_manifest.py --write generates the props file from the manifest; a manifest edit without it leaves the props stale.
        DirectoryInfo repository = FindRepositoryRoot();
        string frameworkRoot = Path.Combine(repository.FullName, "dotnet", "HPD-AI");
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(frameworkRoot, "manifest", "components.json")));
        string[] fromManifest = [.. manifest.RootElement.GetProperty("projects").EnumerateArray()
            .Select(static entry => entry.GetProperty("project").GetString()!)
            .Order(StringComparer.Ordinal)];
        string[] fromProps = [.. XDocument.Load(Path.Combine(frameworkRoot, "HPD-AI.Components.props"))
            .Descendants("HpdFrameworkComponent")
            .Select(static element => (string)element.Attribute("Include")!)
            .Order(StringComparer.Ordinal)];

        Assert.Equal(fromManifest, fromProps);
    }

    private static bool IsPackable(string projectPath) =>
        XDocument.Load(projectPath).Descendants("IsPackable")
            .Select(static element => element.Value.Trim())
            .Any(static value => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> EnumerateProjects(string repositoryRoot, string folder) =>
        Directory.EnumerateFiles(Path.Combine(repositoryRoot, folder), "*.csproj", SearchOption.AllDirectories)
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                  !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => ToRelative(repositoryRoot, path));

    private static string ToRelative(string repositoryRoot, string path) =>
        Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/');

    private static DirectoryInfo FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "dotnet", "HPD-AI", "manifest", "components.json")) &&
                Directory.Exists(Path.Combine(current.FullName, LibraryRoot)))
            {
                return current;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root holding dotnet/HPD-AI/manifest/components.json.");
    }
}
