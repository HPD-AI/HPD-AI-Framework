namespace HPD.ML.DataSources;

using System.Globalization;

/// <summary>How the text of a field becomes a value. Numbers are written in the same way in every country.</summary>
internal static class CsvValue
{
    private const NumberStyles Real = NumberStyles.Float | NumberStyles.AllowThousands;

    public interface IParser<T>
    {
        static abstract bool TryParse(ReadOnlySpan<char> text, out T value);
    }

    public readonly struct Numbers : IParser<int>, IParser<long>, IParser<float>, IParser<double>, IParser<bool>
    {
        public static bool TryParse(ReadOnlySpan<char> text, out int value) => int.TryParse(text, CultureInfo.InvariantCulture, out value);
        public static bool TryParse(ReadOnlySpan<char> text, out long value) => long.TryParse(text, CultureInfo.InvariantCulture, out value);
        public static bool TryParse(ReadOnlySpan<char> text, out float value) => float.TryParse(text, Real, CultureInfo.InvariantCulture, out value);
        public static bool TryParse(ReadOnlySpan<char> text, out double value) => double.TryParse(text, Real, CultureInfo.InvariantCulture, out value);
        public static bool TryParse(ReadOnlySpan<char> text, out bool value) => bool.TryParse(text, out value);
    }

    /// <summary>Parses a trimmed field that is not empty. Null if it does not fit the type.</summary>
    public static object? Parse(ReadOnlySpan<char> text, Type type)
    {
        if (type == typeof(string)) return text.ToString();
        if (type == typeof(int)) return Numbers.TryParse(text, out int i) ? i : null;
        if (type == typeof(long)) return Numbers.TryParse(text, out long l) ? l : null;
        if (type == typeof(float)) return Numbers.TryParse(text, out float f) ? f : null;
        if (type == typeof(double)) return Numbers.TryParse(text, out double d) ? d : null;
        if (type == typeof(bool)) return Numbers.TryParse(text, out bool b) ? b : null;
        return TextValue.ParseOther(text.ToString(), type);
    }
}

/// <summary>The values of one column in one piece of a file.</summary>
internal abstract class CsvColumn
{
    /// <summary>Adds a field as it is in the file. False if it does not fit the type.</summary>
    public abstract bool Add(ReadOnlySpan<char> field, bool isQuoted);

    /// <summary>Adds the value of a field that the line is too short for.</summary>
    public bool AddMissing() => Add(default, isQuoted: false);

    /// <summary>One array with the values of all pieces, which must be of the same column.</summary>
    public abstract Array Join(CsvColumn[] pieces);

    public static CsvColumn For(Type type, MissingValuePolicy policy)
        => type == typeof(double) ? new Of<double, CsvValue.Numbers>(policy)
            : type == typeof(float) ? new Of<float, CsvValue.Numbers>(policy)
            : type == typeof(int) ? new Of<int, CsvValue.Numbers>(policy)
            : type == typeof(long) ? new Of<long, CsvValue.Numbers>(policy)
            : type == typeof(bool) ? new Of<bool, CsvValue.Numbers>(policy)
            : type == typeof(string) ? new Texts(policy)
            : new Others(type, policy);

    private static T[] Joined<T>(IEnumerable<List<T>> pieces)
    {
        var all = new T[pieces.Sum(p => p.Count)];
        int at = 0;
        foreach (var piece in pieces)
        {
            piece.CopyTo(all, at);
            at += piece.Count;
        }
        return all;
    }

    private sealed class Of<T, TParser>(MissingValuePolicy policy) : CsvColumn where T : struct where TParser : CsvValue.IParser<T>
    {
        private readonly bool _allowsMissing = MissingValue.TryRead<T>(policy, typeof(T), out _);
        private readonly T _missing = MissingValue.TryRead<T>(policy, typeof(T), out var missing) ? missing : default;
        private readonly List<T> _values = [];

        public override bool Add(ReadOnlySpan<char> field, bool isQuoted)
        {
            field = field.Trim();
            var value = _missing;
            if (field.IsEmpty ? !_allowsMissing : !TParser.TryParse(field, out value))
                return false;
            _values.Add(value);
            return true;
        }

        public override Array Join(CsvColumn[] pieces) => Joined(pieces.Select(p => ((Of<T, TParser>)p)._values));
    }

    private sealed class Texts(MissingValuePolicy policy) : CsvColumn
    {
        private readonly List<string?> _values = [];
        // Categories come again and again, so the last text of each kind is used again if it is the same.
        private readonly string?[] _seen = new string?[256];

        public override bool Add(ReadOnlySpan<char> field, bool isQuoted)
        {
            if (!isQuoted)
                field = field.Trim();
            if (field.IsEmpty && !isQuoted)
            {
                _values.Add(null);
                return policy != MissingValuePolicy.Error;
            }
            ref var seen = ref _seen[string.GetHashCode(field) & 255];
            if (seen is null || !field.SequenceEqual(seen))
                seen = field.ToString();
            _values.Add(seen);
            return true;
        }

        public override Array Join(CsvColumn[] pieces) => Joined(pieces.Select(p => ((Texts)p)._values));
    }

    private sealed class Others(Type type, MissingValuePolicy policy) : CsvColumn
    {
        private readonly List<object?> _values = [];

        public override bool Add(ReadOnlySpan<char> field, bool isQuoted)
        {
            field = field.Trim();
            object? value;
            if (field.IsEmpty ? !MissingValue.TryRead(policy, type, out value) : (value = CsvValue.Parse(field, type)) is null)
                return false;
            _values.Add(value);
            return true;
        }

        public override Array Join(CsvColumn[] pieces)
        {
            var values = Joined(pieces.Select(p => ((Others)p)._values));
            var column = Array.CreateInstance(type, values.Length);
            for (int i = 0; i < values.Length; i++)
                column.SetValue(values[i], i);
            return column;
        }
    }
}
