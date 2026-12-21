using System.Globalization;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// Element ids for macOS. AX gives an element no id a client can keep, only a reference that CFEqual compares, and a reference
/// to an element that was removed answers "invalid" instead of naming what took its place (agent-desktop M1-3). So every
/// element read is retained here under a token, and equal references share one. Tokens carry a random generation: one from an
/// earlier helper process names nothing here. Bounded: past <see cref="Capacity"/> the least recently seen are released.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class AxElements
{
    internal const int Capacity = 50_000;

    private sealed class Entry(string token, nuint hash, CFRef element)
    {
        public readonly string Token = token;
        public readonly nuint Hash = hash;
        public readonly CFRef Element = element;
        public long Seen;
    }

    private static readonly string Generation = Guid.NewGuid().ToString("N")[..6];
    private static readonly Dictionary<nuint, List<Entry>> ByHash = [];
    private static readonly Dictionary<string, Entry> ByToken = new(StringComparer.Ordinal);
    private static readonly Lock Gate = new();
    private static long _next, _clock;

    /// <summary>The element's token: the one it already has when an equal reference was seen before.</summary>
    public static string Remember(nint element)
    {
        var hash = CF.CFHash(element);
        lock (Gate)
        {
            if (!ByHash.TryGetValue(hash, out var same)) ByHash[hash] = same = [];
            var entry = same.Find(e => CF.CFEqual(e.Element.Ptr, element) != 0);
            if (entry is null)
            {
                entry = new Entry($"{Generation}-{(++_next).ToString(CultureInfo.InvariantCulture)}", hash, CFRef.Retain(element));
                same.Add(entry);
                ByToken[entry.Token] = entry;
                if (ByToken.Count > Capacity) Trim(entry);
            }
            entry.Seen = ++_clock;
            return entry.Token;
        }
    }

    /// <summary>A reference of the caller's own to the element, alive or not; null for a token this process does not hold.</summary>
    public static CFRef? Find(string token)
    {
        lock (Gate)
        {
            if (!ByToken.TryGetValue(token, out var entry)) return null;
            entry.Seen = ++_clock;
            return CFRef.Retain(entry.Element.Ptr);
        }
    }

    private static void Trim(Entry keep)
    {
        foreach (var old in ByToken.Values.Where(e => e != keep).OrderBy(e => e.Seen).Take(Capacity / 4).ToList())
        {
            ByToken.Remove(old.Token);
            if (ByHash.TryGetValue(old.Hash, out var same) && same.Remove(old) && same.Count == 0) ByHash.Remove(old.Hash);
            old.Element.Dispose();
        }
    }
}
