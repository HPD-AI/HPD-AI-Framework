using System.Text;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>The agent's folders, for what it gives a page and what a page gives it. The browser sees none of them: files are copied.</summary>
/// <param name="downloads">The folder, as an agent writes it, for what is downloaded.</param>
internal sealed class AgentFolders(EnvironmentFileAccess files, string downloads)
{
    /// <summary>A larger one is no file for a form, and goes through memory.</summary>
    public const int MostBytes = 100_000_000;

    private const int LongestName = 120, MostOfOneName = 1000;

    /// <exception cref="BrowserException">There is none, it may not be read, or it is too large.</exception>
    public async Task<(string Name, ReadOnlyMemory<byte> Content)> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var at = files.ResolvePath(path);
            var read = await files.Store.ReadBytesAsync(at, new() { MaxBytes = MostBytes }, cancellationToken).ConfigureAwait(false)
                ?? throw new BrowserException(Refusal.FileNotAllowed, $"There is no file '{path}'.") { Hint = "Give its path in your folders." };
            if (read.Truncated) throw new BrowserException(Refusal.FileNotAllowed, $"'{path}' is larger than {MostBytes / 1_000_000} MB.");
            return (Name(at.RelativePath), read.Content);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { throw new BrowserException(Refusal.FileNotAllowed, $"'{path}' cannot be read: {e.Message}"); }
    }

    /// <summary>Saves what a page gave, under the name it gave or the next one that is free: nothing is written over.</summary>
    /// <returns>Its path, as an agent writes it.</returns>
    public async Task<string> SaveAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        name = Name(name);
        var dot = name.LastIndexOf('.');
        var (stem, end) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        var folder = downloads.TrimEnd('/');
        try
        {
            for (var n = 1; n <= MostOfOneName; n++)
            {
                var path = $"{folder}/{(n == 1 ? name : $"{stem} ({n}){end}")}";
                var written = await files.Store.WriteBytesAsync(files.ResolvePath(path), content, EnvironmentWriteCondition.RequireCreate, cancellationToken).ConfigureAwait(false);
                if (written.Outcome == EnvironmentMutationOutcome.Succeeded) return path;
                if (written.Outcome != EnvironmentMutationOutcome.AlreadyExists) throw new BrowserException(Refusal.FileNotAllowed, $"It could not be saved as '{path}': {written.Message ?? written.Outcome.ToString()}");
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { throw new BrowserException(Refusal.FileNotAllowed, $"It could not be saved in '{folder}': {e.Message}"); }
        throw new BrowserException(Refusal.FileNotAllowed, $"There are too many files '{name}' in '{folder}'.");
    }

    /// <summary>A name that a site gives is only a name: no path, nothing a system reads as something else, and not hidden.</summary>
    internal static string Name(string given)
    {
        var last = given.Split('/', '\\')[^1];
        var name = new StringBuilder(last.Length);
        foreach (var c in last) name.Append(char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format || "<>:\"|?*".Contains(c) ? '_' : c);
        var clean = name.ToString().Trim().TrimStart('.').TrimEnd('.', ' ');
        if (clean.Length > LongestName)
        {
            var end = clean.LastIndexOf('.') is var dot && dot > 0 && clean.Length - dot <= 12 ? clean[dot..] : "";
            clean = clean[..(LongestName - end.Length)] + end;
            if (char.IsHighSurrogate(clean[LongestName - end.Length - 1])) clean = clean.Remove(LongestName - end.Length - 1, 1);
        }
        if (clean.Length == 0) return "download";
        // Names of devices on Windows, whatever comes after them.
        var stem = clean.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && stem[..3] is "COM" or "LPT" && char.IsAsciiDigit(stem[^1]) && stem.Length == 4 ? "_" + clean : clean;
    }
}
