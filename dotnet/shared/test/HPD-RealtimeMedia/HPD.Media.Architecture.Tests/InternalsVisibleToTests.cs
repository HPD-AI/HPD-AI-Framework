#nullable enable

using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace HPD.Media.Architecture.Tests;

/// <summary>
/// Production assemblies expose internals to test projects only. A production-to-production <c>InternalsVisibleTo</c> hides a public
/// API that should exist (the Q6 review found one from the RTP transport to the peer connection); the one non-test consumer is the
/// AOT smoke app, which runs against the internals it is publishing, and the congestion simulator, a test-support project under
/// <c>test/</c> that drives the transport on fake time.
/// </summary>
public sealed partial class InternalsVisibleToTests
{
    private const string LibraryRoot = "dotnet/shared/src/HPD-RealtimeMedia";
    private const string TestRoot = "dotnet/shared/test/HPD-RealtimeMedia";

    // Targets that are not test projects. Everything else must be a test project: IsTestProject, or an assembly named *.Tests (HPD-Agent.Voice.Tests carries no IsTestProject property).
    private static readonly string[] NonTestTargets = ["HPD.Media.AotSmoke.App", "HPD.Media.Congestion.Simulation", "HPD.Media.WebRTC.BrowserHarness"];

    [Fact]
    public void ProductionAssemblies_ExposeInternalsOnlyToTestProjectsAndTheAotSmokeApp()
    {
        DirectoryInfo repository = FindRepositoryRoot();
        Dictionary<string, TargetProject> candidates = LoadTargetProjects(repository.FullName);
        string[] sourceAssemblies = [.. EnumerateProjects(Path.Combine(repository.FullName, LibraryRoot, "src")).Select(AssemblyNameOf)];

        var violations = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string project, string target) in EnumerateGrants(Path.Combine(repository.FullName, LibraryRoot, "src")))
        {
            seen.Add(target);
            string where = $"{Path.GetFileNameWithoutExtension(project)} -> {target}";
            if (sourceAssemblies.Contains(target, StringComparer.Ordinal))
            {
                violations.Add($"{where}: a production assembly");
            }
            else if (!candidates.TryGetValue(target, out TargetProject? found))
            {
                violations.Add($"{where}: no test project of that name");
            }
            else if (!found.IsTestProject && !NonTestTargets.Contains(target, StringComparer.Ordinal))
            {
                violations.Add($"{where}: not a test project");
            }
        }

        Assert.True(violations.Count == 0, $"InternalsVisibleTo in src/ may name test projects, the AOT smoke app, the congestion simulator and the browser harness only: {string.Join("; ", violations)}.");
        Assert.Contains("HPD.Media.AotSmoke.App", seen);
    }

    [Fact]
    public void RtpTransport_ExposesInternalsOnlyToItsTestsTheVideoTestsAndTheSimulator()
    {
        DirectoryInfo repository = FindRepositoryRoot();
        string project = Path.Combine(repository.FullName, LibraryRoot, "src", "HPD-Media.RtpTransport");
        string[] targets = [.. EnumerateGrants(project).Select(static grant => grant.Target).Order(StringComparer.Ordinal)];
        Assert.Equal(["HPD.Media.Congestion.Simulation", "HPD.Media.RtpTransport.Tests", "HPD.Video.Pipeline.Tests", "HPD.Video.RoundTrip.Tests"], targets);
    }

    [Fact]
    public void OnlyTheLiveKitPackageGrantsInternalsToTheAotSmokeApp()
    {
        DirectoryInfo repository = FindRepositoryRoot();
        string[] grantors = [.. EnumerateGrants(Path.Combine(repository.FullName, LibraryRoot, "src"))
            .Where(static grant => grant.Target == "HPD.Media.AotSmoke.App")
            .Select(static grant => Path.GetFileNameWithoutExtension(grant.Project))];
        Assert.Equal(["HPD-Media.LiveKit"], grantors);
    }

    private static IEnumerable<(string Project, string Target)> EnumerateGrants(string root)
    {
        foreach (string projectPath in EnumerateProjects(root))
        {
            XDocument document = XDocument.Load(projectPath);
            foreach (XElement grant in document.Descendants("InternalsVisibleTo"))
            {
                string? name = (string?)grant.Attribute("Include");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    yield return (projectPath, name.Trim());
                }
            }

            foreach (string source in Directory.EnumerateFiles(Path.GetDirectoryName(projectPath)!, "*.cs", SearchOption.AllDirectories).Where(static path => !IsBuildOutput(path)))
            {
                foreach (Match match in AssemblyAttribute().Matches(File.ReadAllText(source)))
                {
                    yield return (projectPath, match.Groups["name"].Value);
                }
            }
        }
    }

    [GeneratedRegex(@"InternalsVisibleTo\(\s*""(?<name>[^""]+)""")]
    private static partial Regex AssemblyAttribute();

    private static Dictionary<string, TargetProject> LoadTargetProjects(string repository)
    {
        var projects = new Dictionary<string, TargetProject>(StringComparer.Ordinal);
        foreach (string root in new[] { Path.Combine(repository, TestRoot), Path.Combine(repository, "dotnet", "HPD-Agent.Framework", "test") })
        {
            foreach (string path in EnumerateProjects(root))
            {
                XDocument document = XDocument.Load(path);
                bool test = document.Descendants("IsTestProject").Any(static element => string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
                string name = AssemblyNameOf(path);
                projects[name] = new TargetProject(test || name.EndsWith(".Tests", StringComparison.Ordinal) || name.Contains(".Tests.", StringComparison.Ordinal));
            }
        }

        return projects;
    }

    private static string AssemblyNameOf(string projectPath) =>
        XDocument.Load(projectPath).Descendants("AssemblyName").Select(static element => element.Value.Trim()).FirstOrDefault(static value => value.Length > 0)
        ?? Path.GetFileNameWithoutExtension(projectPath);

    private static IEnumerable<string> EnumerateProjects(string root) =>
        Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories).Where(static path => !IsBuildOutput(path));

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static DirectoryInfo FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, LibraryRoot, "src")) && Directory.Exists(Path.Combine(current.FullName, TestRoot)))
            {
                return current;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }

    private sealed record TargetProject(bool IsTestProject);
}
