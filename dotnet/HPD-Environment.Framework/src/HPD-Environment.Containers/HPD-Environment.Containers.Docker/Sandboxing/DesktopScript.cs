namespace HPD.Environment.Containers.Docker;

/// <summary>Starts the parts of a desktop, whose programs the image has.</summary>
internal static class DesktopScript
{
    /// <summary>Where it is in a container.</summary>
    public const string InContainer = "/opt/hpd-desktop";

    /// <summary>The script on this machine.</summary>
    public static string HostPath => Path.Combine(AppContext.BaseDirectory, "hpd-sandbox", "hpd-desktop");
}
