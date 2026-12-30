using System.Security.Cryptography;

namespace HPD.ML.Native.CodeGen;

/// <summary>
/// SOURCES.lock: a line "SHA-256 file source commit" for every file under Headers, and a line
/// "version set number" for the library each set of headers is from.
/// </summary>
internal sealed record Pins(IReadOnlyDictionary<string, (string Source, string Commit)> Files,
                            IReadOnlyDictionary<string, string> Versions)
{
    /// <summary>Reads the lock and refuses any header that is not exactly as it says.</summary>
    public static Pins Read(string headers)
    {
        var lockFile = Path.Combine(headers, "SOURCES.lock");
        if (!File.Exists(lockFile)) throw new CodeGenException($"{lockFile} is missing. Run repin.sh.");

        var files = new Dictionary<string, (string Source, string Commit)>(StringComparer.Ordinal);
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(lockFile))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0].StartsWith('#')) continue;
            if (parts is ["version", var set, var number]) { versions[set] = number; continue; }
            if (parts is not [var hash, var file, var source, var commit])
                throw new CodeGenException($"SOURCES.lock has a line it cannot read: '{line}'. Run repin.sh.");

            var path = Path.Combine(headers, file);
            if (!File.Exists(path)) throw new CodeGenException($"{file} is in SOURCES.lock but not in Headers. Run repin.sh.");
            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            if (actual != hash)
                throw new CodeGenException($"{file} is not the pinned file: its SHA-256 is {actual}, SOURCES.lock says {hash}. " +
                                           "Restore it, or change headers with repin.sh.");
            files[file] = (source, commit);
        }

        foreach (var path in Directory.EnumerateFiles(headers, "*", SearchOption.AllDirectories))
        {
            var file = Path.GetRelativePath(headers, path).Replace('\\', '/');
            if (file is not ("SOURCES.lock" or ".gitattributes") && !files.ContainsKey(file))
                throw new CodeGenException($"{file} is in Headers but not in SOURCES.lock. Remove it, or add it with repin.sh.");
        }

        return new Pins(files, versions);
    }
}

internal sealed class CodeGenException(string message) : Exception(message);
