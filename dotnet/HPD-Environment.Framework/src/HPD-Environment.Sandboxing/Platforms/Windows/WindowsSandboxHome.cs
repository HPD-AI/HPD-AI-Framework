namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.Versioning;
using System.Security.AccessControl;

/// <summary>
/// The home folder of an AppContainer, deleted with it. It can read nothing of the user's own, so programs that keep settings, caches or temporary
/// files there find an empty one and not a closed one, at which many end.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSandboxHome : IDisposable
{
    private readonly WindowsSandboxWorkspace _folder;

    public WindowsSandboxHome(WindowsAppContainerProfile profile)
    {
        _folder = WindowsSandboxWorkspace.Create(profile.Sid);
        Temporary = System.IO.Path.Combine(Path, "tmp");
        try
        {
            // All of it now, before a program of the sandbox can have put a link in the place of a folder: this is done outside of the sandbox.
            foreach (string folder in new[]
            {
                Temporary, In("AppData", "Roaming"), In(".nuget", "packages"), In(".nuget", "http"),
                // Windows itself gives a process of an AppContainer other values for LOCALAPPDATA, TEMP and TMP: these folders in the LOCALAPPDATA
                // it gets. It makes them only in the user's.
                In("AppData", "Local", "Packages", profile.Name, "AC", "Temp"),
            })
                Directory.CreateDirectory(folder);
        }
        catch
        {
            _folder.Dispose();
            throw;
        }
    }

    public string Path => _folder.Path;

    /// <summary>Where its processes have their temporary files. Short, because many programs still fail at paths of 260 characters.</summary>
    public string Temporary { get; }

    /// <summary>Nothing is made or changed here.</summary>
    public IReadOnlyDictionary<string, string> Variables()
    {
        string drive = System.IO.Path.GetPathRoot(Path)!.TrimEnd('\\');
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = Path,
            ["HOMEDRIVE"] = drive,
            ["HOMEPATH"] = Path[drive.Length..],
            ["APPDATA"] = In("AppData", "Roaming"),
            ["LOCALAPPDATA"] = In("AppData", "Local"),
            ["TEMP"] = Temporary,
            ["TMP"] = Temporary,
            // .NET's tools ask Windows for the user's folder, and not this variable, and the registry for the rest.
            ["DOTNET_CLI_HOME"] = Path,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["NUGET_PACKAGES"] = In(".nuget", "packages"),
            ["NUGET_HTTP_CACHE_PATH"] = In(".nuget", "http"),
        };

        // What is installed in the user's own home, if the sandbox was let in.
        string user = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        string roaming = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
        foreach (var (name, folder) in new[] { ("RUSTUP_HOME", System.IO.Path.Combine(user, ".rustup")), ("PYTHONUSERBASE", System.IO.Path.Combine(roaming, "Python")) })
        {
            if (IsOpen(folder))
                variables[name] = folder;
        }

        return variables;
    }

    private string In(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    private static bool IsOpen(string folder)
    {
        try { return Directory.Exists(folder) && WindowsObjectAccess.Has(folder, (int)FileSystemRights.ReadAndExecute, WindowsSandboxCapability.Sid); }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    public void Dispose() => _folder.Dispose();
}
