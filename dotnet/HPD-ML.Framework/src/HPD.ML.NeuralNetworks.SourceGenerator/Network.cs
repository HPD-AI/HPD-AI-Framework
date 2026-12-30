using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

// What the generator remembers about the code. Everything here compares by value, so that nothing is written again
// until a network really changes. Symbols and compilations must never end up in these types.

/// <summary>A class that inherits from Module.</summary>
/// <param name="SavedName">What Type.FullName gives when the program runs. A saved model names its network this way.</param>
/// <param name="PartPrefix">Keeps the parts of a derived network apart from equally named ones of its base.</param>
/// <param name="SettingsText">The types and names of the settings, such as "int size, bool deep". Saved with their values.</param>
internal sealed record Network(
    string? Namespace, string Name, string SavedName, bool CanBeCreated, bool HasBase, string PartPrefix, string SettingsText,
    Many<Setting> Settings, Many<Part> Parts, Many<LayerCall> Calls, Many<string> Columns, Many<Door> Doors);

/// <summary>A parameter after the class name. Name is as written in code, SavedAs is the field that keeps its first value.
/// Reader is null when it cannot be saved, which is reported.</summary>
internal sealed record Setting(string Name, string SavedAs, string Type, string? Reader);

/// <summary>A field or property that holds layers or weights.</summary>
internal sealed record Part(string Name, string Access, Holder Holds);

internal enum HolderKind { One, Perhaps, List, Dictionary, Tuple }

/// <summary>How to reach the layers and weights inside a value.</summary>
internal sealed record Holder(HolderKind Kind, Many<Part> Inside)
{
    public static readonly Holder One = new(HolderKind.One, []), Perhaps = new(HolderKind.Perhaps, []);
    /// <summary>It can hold layers or weights, but the build does not know how to find them.</summary>
    public static readonly Holder Unclear = new((HolderKind)(-1), []);
}

/// <summary>The method Hidden(x) for the layer field 'hidden'.</summary>
internal sealed record LayerCall(string Method, string Returns, string Parameters, string Target, string Arguments);

/// <summary>The Forward that is written around a Compute with inputs of its own.</summary>
/// <param name="Returns">With 'ref' in front, if Compute gives a reference.</param>
/// <param name="Generic">The type parameters, such as "&lt;T&gt;", or nothing.</param>
internal sealed record Door(string Access, string Returns, string Generic, string Parameters, string Constraints, string Arguments);

/// <summary>A mistake in the code. A Location would keep the whole compilation alive, so only its numbers are kept.</summary>
internal sealed record Problem(DiagnosticDescriptor Rule, string Path, TextSpan Span, LinePositionSpan Lines, Many<string> Arguments)
{
    public static Problem At(Location place, DiagnosticDescriptor rule, params string[] arguments)
        => new(rule, place.SourceTree!.FilePath, place.SourceSpan, place.GetLineSpan().Span, new(arguments));
    public Diagnostic ToDiagnostic() => Diagnostic.Create(Rule, Location.Create(Path, Span, Lines), [.. Arguments]);
}

internal sealed record Found(Network? Network, Many<Problem> Problems);

/// <summary>The generated Register methods of other projects, as written in code, and the aliases needed to name them.</summary>
internal sealed record References(string AssemblyId, Many<string> Registrations, Many<string> Aliases);

/// <summary>A list that is equal to another one with the same items.</summary>
[System.Runtime.CompilerServices.CollectionBuilder(typeof(Many), nameof(Many.Create))]
internal readonly struct Many<T>(T[] items) : IEquatable<Many<T>>, IEnumerable<T>
{
    private readonly T[]? _items = items;
    private T[] Items => _items ?? [];
    public int Count => Items.Length;
    public T this[int index] => Items[index];
    public bool Equals(Many<T> other) => Items.SequenceEqual(other.Items);
    public override bool Equals(object? other) => other is Many<T> many && Equals(many);
    public override int GetHashCode() => Items.Aggregate(17, (hash, item) => unchecked(hash * 31 + (item?.GetHashCode() ?? 0)));
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal static class Many
{
    public static Many<T> Create<T>(ReadOnlySpan<T> items) => new(items.ToArray());
}
