namespace HPD.Environment.HostProcess;

using System.Runtime.Versioning;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Platforms.Windows;

/// <summary>
/// The folders of one execution unit on Windows: an AppContainer profile of its own, and its access to each folder. Both end with the unit.
/// </summary>
internal sealed class WindowsUnitWorkspaces : IDisposable
{
    private static readonly SchemaId Schema = new("hpd.environment.host-process.workspace.v1");

    private readonly List<WindowsWorkspaceGrant> _grants = [];

    [SupportedOSPlatform("windows")]
    public WindowsUnitWorkspaces(IReadOnlyList<(string Path, bool Writable)> roots)
    {
        if (roots.Count == 0 || roots.Any(root => !Path.IsPathFullyQualified(root.Path)))
            throw new ArgumentException("Live Windows workspaces require absolute paths.", nameof(roots));
        Paths = roots.Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path))).ToArray();
        for (int i = 0; i < Paths.Count; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (WindowsSandboxWorkspace.ContainsDirectory(Paths[i], Paths[j]) ||
                    WindowsSandboxWorkspace.ContainsDirectory(Paths[j], Paths[i]))
                    throw new ArgumentException("Windows workspace roots must be disjoint.", nameof(roots));
            }
        }

        Profile = new WindowsAppContainerProfile();
        try
        {
            for (int i = 0; i < Paths.Count; i++)
                _grants.Add(new WindowsWorkspaceGrant(Paths[i], Profile.Sid, roots[i].Writable));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public WindowsAppContainerProfile Profile { get; }

    public IReadOnlyList<string> Paths { get; }

    /// <summary>What a unit's specification carries for one folder.</summary>
    public static ProviderExtensionData Extension(string path, bool writable) => new(
        HostProcessProviderDescriptor.ProviderId, Schema, new ContentType("text/plain"),
        Encoding.UTF8.GetBytes((writable ? "w" : "r") + path));

    /// <summary>The folders a unit's specification carries.</summary>
    public static IReadOnlyList<(string Path, bool Writable)> Read(ExecutionUnitSpec spec) => spec.ProviderExtensions
        .Where(extension => extension.SchemaId.Equals(Schema))
        .Select(extension => Encoding.UTF8.GetString(extension.Payload.Span))
        .Select(text => (text[1..], text[0] == 'w'))
        .ToArray();

    [SupportedOSPlatform("windows")]
    public void Dispose()
    {
        List<Exception> failures = [];
        foreach (var grant in _grants)
        {
            try { grant.Dispose(); }
            catch (Exception error) { failures.Add(error); }
        }

        _grants.Clear();
        Profile.Dispose();
        if (failures.Count > 0)
            throw new AggregateException("Windows workspace grant cleanup failed.", failures);
    }
}
