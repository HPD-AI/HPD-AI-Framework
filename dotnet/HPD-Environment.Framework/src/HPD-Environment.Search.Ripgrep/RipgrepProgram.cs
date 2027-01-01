namespace HPD.Environment.Search.Ripgrep;

using System.Formats.Tar;
using System.Security.Cryptography;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using IoPath = System.IO.Path;

/// <summary>
/// The ripgrep in this package, as a program of an environment. Environments have it from the start, as <c>rg</c>. It is unpacked once per
/// version, into a folder of the user's own that sandboxes can only read.
/// </summary>
public sealed record RipgrepProgram : ProgramDefinition
{
    /// <summary>Its command, and its name in an environment.</summary>
    public const string Name = "rg";

    public RipgrepProgram()
    {
        Commands = [Name];
        Optional = true;
    }

    internal static void AddTo(EnvironmentParts<ProgramDefinition> programs) => programs.AddUnchecked(Name, new RipgrepProgram());

    public override string? Find(string system)
    {
        if (RipgrepBundledBinaries.Manifest.FirstOrDefault(bundle => bundle.Target == system || bundle.Target == system + "-musl") is not { } bundle)
            return null;
        try { return ProgramFiles.Keep($"ripgrep\n{bundle.Target}\n{bundle.Sha256}", folder => Unpack(bundle, folder)); }
        // Without it searches are slower, which is no reason to have no environment.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    private static void Unpack(BundledRipgrepBinaryManifest bundle, string folder)
    {
        using var archive = typeof(RipgrepProgram).Assembly.GetManifestResourceStream(bundle.ResourceName) ??
            throw new InvalidDataException($"'{bundle.ResourceName}' is not in the package.");
        if (!Convert.ToHexStringLower(SHA256.HashData(archive)).Equals(bundle.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException($"'{bundle.ResourceName}' is not what was packed.");
        archive.Position = 0;
        TarFile.ExtractToDirectory(archive, folder, overwriteFiles: false);
        if (!OperatingSystem.IsWindows())
        {
            // The user of a container may be anyone.
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        if (bundle.LoaderPath is null)
            return;
        // This build brings the C library it needs, and only that library's own loader starts it with it.
        File.Move(IoPath.Combine(folder, bundle.ExecutablePath), IoPath.Combine(folder, "ripgrep"));
        string start = IoPath.Combine(folder, Name);
        File.WriteAllText(start, $"#!/bin/sh\nhere=$(dirname \"$(readlink -f \"$0\")\")\nexec \"$here/{bundle.LoaderPath}\" --library-path \"$here/lib\" \"$here/ripgrep\" \"$@\"\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(start, File.GetUnixFileMode(IoPath.Combine(folder, "ripgrep")));
    }
}
