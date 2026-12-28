using System.Collections.Frozen;
using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>An object's states: bit n is AtspiStateType n, asked by the vocabulary's names.</summary>
internal readonly record struct AtspiStates(ulong Bits)
{
    private static readonly FrozenDictionary<string, int> Bit = Enumerable.Range(0, 64)
        .Where(b => AtspiNumbers.StateName((uint)b) is not null).ToFrozenDictionary(b => AtspiNumbers.StateName((uint)b)!, b => b, StringComparer.Ordinal);

    /// <summary>The two 32-bit words of GetState.</summary>
    public static AtspiStates Of(uint[] words) => new((words.Length > 0 ? words[0] : 0u) | (words.Length > 1 ? (ulong)words[1] << 32 : 0ul));

    public bool Contains(string state) => Bit.TryGetValue(state, out var b) && (Bits >> b & 1) != 0;

    public IEnumerable<string> Names { get { var bits = Bits; return Bit.Where(b => (bits >> b.Value & 1) != 0).Select(b => b.Key).Order(StringComparer.Ordinal); } }
}

/// <summary>The AT-SPI interfaces an object implements, by their short names.</summary>
internal readonly record struct AtspiInterfaces(uint Bits)
{
    private const string Prefix = "org.a11y.atspi.";

    // Every interface of at-spi2-core that an object can list; one that is not here is not asked for by any rule.
    private static readonly string[] All =
    [
        "Accessible", "Action", "Application", "Collection", "Component", "Document", "EditableText", "Hyperlink", "Hypertext",
        "Image", "Selection", "Socket", "Table", "TableCell", "Text", "Value",
    ];

    private static readonly FrozenDictionary<string, int> Bit = All.Index().ToFrozenDictionary(i => i.Item, i => i.Index, StringComparer.Ordinal);

    public AtspiInterfaces With(ReadOnlySpan<byte> full)
    {
        if (full.StartsWith("org.a11y.atspi."u8)) full = full[Prefix.Length..];
        for (var i = 0; i < All.Length; i++)
            if (Ascii.Equals(full, All[i])) return new(Bits | 1u << i);
        return this;
    }

    public static AtspiInterfaces Of(string[] full)
    {
        var bits = 0u;
        foreach (var name in full)
            if (Bit.TryGetValue(name.StartsWith(Prefix, StringComparison.Ordinal) ? name[Prefix.Length..] : name, out var b)) bits |= 1u << b;
        return new(bits);
    }

    public bool Contains(string name) => Bit.TryGetValue(name, out var b) && (Bits >> b & 1) != 0;

    public IEnumerable<string> Names { get { var bits = Bits; return All.Where((_, i) => (bits >> i & 1) != 0); } }
}
