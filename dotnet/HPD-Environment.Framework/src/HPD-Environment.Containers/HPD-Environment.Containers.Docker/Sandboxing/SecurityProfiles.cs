namespace HPD.Environment.Containers.Docker;

/// <summary>The kernel's rules for whole containers that come with this package.</summary>
internal static class SecurityProfiles
{
    public const string AppArmorName = "hpd-sandbox";

    /// <summary>The AppArmor profile, for the machine's owner to load.</summary>
    public static string AppArmorPath => Path.Combine(AppContext.BaseDirectory, "hpd-sandbox", "apparmor", AppArmorName);

    /// <summary>Writes a seccomp profile where the engine's command line can read it, and returns its path.</summary>
    public static string WriteSeccomp(string stateRoot, string name)
    {
        string directory = Path.Combine(stateRoot, "seccomp");
        string path = Path.Combine(directory, name);
        using Stream resource = typeof(SecurityProfiles).Assembly.GetManifestResourceStream($"HPD.Environment.Containers.Docker.{name}")
            ?? throw new InvalidOperationException($"DockerContainers.SeccompProfileMissing: '{name}' is not part of the provider.");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        byte[] bytes = buffer.ToArray();
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            Directory.CreateDirectory(directory);
            string temporary = $"{path}.{Guid.NewGuid():N}";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }

        return path;
    }
}
