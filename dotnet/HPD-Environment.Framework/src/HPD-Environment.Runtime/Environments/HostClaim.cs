using System.Security.Cryptography;
using System.Text;

namespace HPD.Environment.Runtime;

/// <summary>Something on this machine that one environment holds at a time, in whichever process it runs.</summary>
internal static class HostClaim
{
    /// <summary>
    /// Takes <paramref name="name"/> until the result is disposed. The system lets go of the file when the process ends, so nothing stale is left.
    /// </summary>
    /// <param name="kind">What it is, as a folder name: <c>desktops</c>.</param>
    /// <param name="refusal">The error when something else holds it.</param>
    /// <param name="directory">Where claims are kept; tests use their own.</param>
    internal static IDisposable Take(string kind, string name, Func<Exception, Exception> refusal, string? directory = null)
    {
        directory ??= Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData, System.Environment.SpecialFolderOption.Create),
            "HPD-Environment", kind);
        Directory.CreateDirectory(directory);
        // A path can be longer than a file name may be.
        string file = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name))) + ".lock";
        try { return new FileStream(Path.Combine(directory, file), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw refusal(error); }
    }
}
