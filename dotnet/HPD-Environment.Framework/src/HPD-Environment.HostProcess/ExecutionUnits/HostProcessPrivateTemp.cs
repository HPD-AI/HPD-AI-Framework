namespace HPD.Environment.HostProcess;

using System.Text;
using HPD.Environment.Contracts;

/// <summary>
/// The private temporary directory of one Host Process execution unit. Every sandboxed process of the unit sees it as
/// /tmp and /var/tmp, so the unit's processes (services, their readiness checks, the commands an agent runs) share
/// temporary files and sockets with each other and with nothing else: the host's own /tmp is never mounted in. It is
/// created with the unit and deleted with it.
/// </summary>
internal static class HostProcessPrivateTemp
{
    public static SchemaId Schema { get; } = new("hpd.environment.host-process.private-temp.v1");

    /// <summary>Creates the unit's directory (owner-only) with its tmp and var-tmp halves.</summary>
    public static string Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "hpd-unit-" + Guid.NewGuid().ToString("N"));
        foreach (var path in new[] { root, Tmp(root), VarTmp(root) })
        {
            Directory.CreateDirectory(path);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return root;
    }

    public static string Tmp(string root) => Path.Combine(root, "tmp");

    public static string VarTmp(string root) => Path.Combine(root, "var-tmp");

    public static void Delete(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static ProviderExtensionData Extension(string root) =>
        new(HostProcessProviderDescriptor.ProviderId, Schema, new ContentType("text/plain"), Encoding.UTF8.GetBytes(root));

    /// <summary>The unit's directory a plan carries, or null for a process outside any unit.</summary>
    public static string? Read(SandboxIsolationPlan plan) =>
        plan.ProviderExtensions
            .Where(extension => extension.SchemaId.Equals(Schema))
            .Select(extension => Encoding.UTF8.GetString(extension.Payload.Span))
            .FirstOrDefault(Directory.Exists);
}
