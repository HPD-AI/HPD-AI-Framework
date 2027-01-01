namespace HPD.ML.Abstractions;

/// <summary>
/// A column's name, type and annotations. Roles are annotations with the "role:" prefix. A hidden column is carried
/// along, but no name finds it.
/// </summary>
public sealed record DataField(string Name, DataType Type, IAnnotationSet? Annotations = null, bool IsHidden = false)
{
    public IAnnotationSet Annotations { get; init; } = Annotations ?? NoAnnotations.Instance;
}

internal sealed class NoAnnotations : IAnnotationSet
{
    public static NoAnnotations Instance { get; } = new();
    public IEnumerable<string> Keys => [];

    public bool TryGetValue<T>(string key, out T value)
    {
        value = default!;
        return false;
    }
}

/// <summary>The annotations of a column that took another's place, which say what that one held.</summary>
internal sealed class ShadowingAnnotations(IAnnotationSet inner, string shadowedType) : IAnnotationSet
{
    private const string Key = "schema:shadowed-type";

    public IEnumerable<string> Keys => inner.Keys.Append(Key).Distinct();

    public bool TryGetValue<T>(string key, out T value)
    {
        if (key != Key)
            return inner.TryGetValue(key, out value);
        value = shadowedType is T typed ? typed : default!;
        return shadowedType is T;
    }
}

/// <summary>The columns of data, in order. Where two have the same name, the name means the later one.</summary>
public sealed class DataSchema
{
    private readonly DataField[] _fields;
    private readonly Dictionary<string, int> _index;

    public DataSchema(params IEnumerable<DataField> fields)
    {
        _fields = [.. fields];
        _index = new(_fields.Length, StringComparer.Ordinal);
        for (int i = 0; i < _fields.Length; i++)
            if (!_fields[i].IsHidden)
                _index[_fields[i].Name] = i;
    }

    public IReadOnlyList<DataField> Fields => _fields;
    public int Count => _fields.Length;
    public RefinementLevel Level { get; init; } = RefinementLevel.Exact;
    public DataField this[int index] => _fields[index];
    public DataField this[string name] => _fields[IndexOf(name)];
    public bool TryGetIndex(string name, out int index) => _index.TryGetValue(name, out index);

    /// <summary>The column that a name means, or null.</summary>
    public DataField? Find(string name) => _index.TryGetValue(name, out int index) ? _fields[index] : null;

    /// <exception cref="KeyNotFoundException">There is no such column.</exception>
    public int IndexOf(string name) => _index.TryGetValue(name, out int index) ? index
        : throw new KeyNotFoundException($"There is no column '{name}'. The columns are: {string.Join(", ", _index.Keys)}.");

    /// <summary>
    /// These columns and the other's. One whose name is taken already replaces that column where it stands, or is an
    /// error, as the policy says.
    /// </summary>
    public DataSchema Merge(DataSchema other, ConflictPolicy policy)
    {
        var merged = new List<DataField>(_fields);
        foreach (var field in other._fields)
        {
            int at = merged.FindLastIndex(f => f.Name == field.Name);
            if (at < 0)
                merged.Add(field);
            else if (policy == ConflictPolicy.ErrorOnConflict)
                throw new InvalidOperationException($"Column '{field.Name}' is in both schemas. Use LastWriterWins, or rename one.");
            else
                merged[at] = field with { Annotations = new ShadowingAnnotations(field.Annotations, merged[at].Type.ToString()) };
        }
        return new(merged) { Level = (RefinementLevel)Math.Min((int)Level, (int)other.Level) };
    }

    /// <summary>These columns and these. One with a name that is taken replaces that column where it stands.</summary>
    public DataSchema With(params IEnumerable<DataField> fields)
        => Merge(new DataSchema(fields) { Level = Level }, ConflictPolicy.LastWriterWins);

    /// <summary>Checks that rows of the other can follow rows of this: the same names and types in the same order.</summary>
    /// <exception cref="InvalidOperationException">They differ.</exception>
    public void CheckSameColumns(DataSchema other)
    {
        if (Count != other.Count)
            throw new InvalidOperationException($"Rows can follow only rows of the same columns, but there are {Count} and {other.Count} columns.");
        for (int i = 0; i < Count; i++)
            if (_fields[i].Name != other[i].Name || !_fields[i].Type.Equals(other[i].Type))
                throw new InvalidOperationException(
                    $"Column {i} is '{_fields[i].Name}' of {_fields[i].Type} in one and '{other[i].Name}' of {other[i].Type} in the other. " +
                    "Rename or convert it.");
    }

    /// <summary>Whether this is more exact than the other and has all its columns with their types.</summary>
    public bool IsRefinementOf(DataSchema approximate)
        => Level > approximate.Level && approximate._index.Keys.All(name => Find(name)?.Type.Equals(approximate[name].Type) == true);
}
