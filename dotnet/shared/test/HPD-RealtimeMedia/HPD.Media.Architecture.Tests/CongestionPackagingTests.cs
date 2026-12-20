#nullable enable

using System.Text.Json;
using System.Xml.Linq;

namespace HPD.Media.Architecture.Tests;

/// <summary>
/// The congestion package ships; its simulator is test support and never does (design section 9). The general drift tests keep the
/// solution, manifest, props and publish workflow equal to the projects on disk; these pin the two congestion projects by name, so
/// a drift test that passes vacuously (an empty list, a moved folder) still fails here.
/// </summary>
public sealed class CongestionPackagingTests
{
    private const string Library = "dotnet/shared/src/HPD-RealtimeMedia";
    private const string CongestionProject = Library + "/src/HPD-Media.Congestion/HPD-Media.Congestion.csproj";
    private const string SimulationProject = "dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.Congestion.Simulation/HPD.Media.Congestion.Simulation.csproj";

    [Fact]
    public void CongestionPackage_IsPackableAndPublishedBeforeTheTransportThatUsesIt()
    {
        string root = FindRepositoryRoot();
        XDocument project = XDocument.Load(Path.Combine(root, CongestionProject));
        Assert.Equal("true", project.Descendants("IsPackable").Single().Value.Trim(), ignoreCase: true);
        Assert.Equal("HPD-Media.Congestion", project.Descendants("PackageId").Single().Value.Trim());

        string[] packed = ReadPackedProjects(root);
        int congestion = Array.IndexOf(packed, CongestionProject);
        int transport = Array.IndexOf(packed, Library + "/src/HPD-Media.RtpTransport/HPD-Media.RtpTransport.csproj");
        Assert.True(congestion >= 0, "The publish workflow does not pack HPD-Media.Congestion.");
        Assert.True(transport >= 0 && congestion < transport, "HPD-Media.Congestion must be packed before HPD-Media.RtpTransport.");
    }

    [Fact]
    public void CongestionPackage_IsInTheManifestAndTheGeneratedProps()
    {
        string root = FindRepositoryRoot();
        string framework = Path.Combine(root, "dotnet", "HPD-AI");
        string relative = "../shared/src/HPD-RealtimeMedia/src/HPD-Media.Congestion/HPD-Media.Congestion.csproj";

        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(framework, "manifest", "components.json")));
        string[] listed = [.. manifest.RootElement.GetProperty("projects").EnumerateArray().Select(static entry => entry.GetProperty("project").GetString()!)];
        Assert.Single(listed, entry => entry == relative);

        string[] props = [.. XDocument.Load(Path.Combine(framework, "HPD-AI.Components.props")).Descendants("HpdFrameworkComponent").Select(static element => (string)element.Attribute("Include")!)];
        Assert.Single(props, entry => entry == relative);
    }

    [Fact]
    public void CongestionSimulation_IsTestSupportInTheSolutionAndNeverShips()
    {
        string root = FindRepositoryRoot();
        Assert.StartsWith("dotnet/shared/test/", SimulationProject, StringComparison.Ordinal);

        XDocument project = XDocument.Load(Path.Combine(root, SimulationProject));
        Assert.Equal("false", project.Descendants("IsPackable").Single().Value.Trim(), ignoreCase: true);
        Assert.Empty(project.Descendants("PackageId"));

        XDocument solution = XDocument.Load(Path.Combine(root, Library, "HPD-RealtimeMedia.slnx"));
        string[] listed = [.. solution.Descendants("Project").Select(static element => ((string)element.Attribute("Path")!).Replace('\\', '/'))];
        Assert.Single(listed, path => path.EndsWith("HPD.Media.Congestion.Simulation/HPD.Media.Congestion.Simulation.csproj", StringComparison.Ordinal));

        Assert.DoesNotContain("Congestion.Simulation", File.ReadAllText(Path.Combine(root, ".github", "workflows", "publish-realtime-media-nuget.yml")), StringComparison.Ordinal);
        Assert.DoesNotContain("Congestion.Simulation", File.ReadAllText(Path.Combine(root, "dotnet", "HPD-AI", "manifest", "components.json")), StringComparison.Ordinal);
        Assert.DoesNotContain("Congestion.Simulation", File.ReadAllText(Path.Combine(root, "dotnet", "HPD-AI", "HPD-AI.Components.props")), StringComparison.Ordinal);
    }

    private static string[] ReadPackedProjects(string root)
    {
        string workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "publish-realtime-media-nuget.yml"));
        int start = workflow.IndexOf("PROJECTS=(", StringComparison.Ordinal);
        Assert.True(start >= 0, "The publish workflow has no PROJECTS=( array.");
        int end = workflow.IndexOf(')', start);
        return [.. System.Text.RegularExpressions.Regex.Matches(workflow[start..end], @"dotnet/shared/src/HPD-RealtimeMedia/src/[A-Za-z0-9.\-]+/[A-Za-z0-9.\-]+\.csproj").Select(static match => match.Value)];
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, ".github", "workflows", "publish-realtime-media-nuget.yml")) &&
                File.Exists(Path.Combine(current.FullName, "dotnet", "HPD-AI", "manifest", "components.json")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
