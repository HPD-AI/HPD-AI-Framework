namespace HPD.ML.NeuralNetworks;

using System.Globalization;

/// <summary>
/// Which of the engine's devices, such as GPUs, a <see cref="Mesh"/> is made of. They are numbered from 0 as the engine
/// lists them.
/// </summary>
public sealed class Devices : IEquatable<Devices>
{
    private readonly int _count;      // the first so many, or 0
    private readonly int[]? _numbers; // these, in this order, or null

    private Devices(int count, int[]? numbers) => (_count, _numbers) = (count, numbers);

    /// <summary>Every device the engine has.</summary>
    public static Devices All { get; } = new(0, null);

    /// <summary>The first so many. An engine with fewer refuses.</summary>
    public static Devices First(int count)
        => count >= 1 ? new(count, null) : throw new ArgumentOutOfRangeException(nameof(count), count, "Choose at least one device.");

    /// <summary>These devices, in this order, which is the order in which they take their places in a <see cref="Mesh"/>.</summary>
    public static Devices Numbered(params int[] numbers)
        => numbers is { Length: > 0 } && numbers.All(n => n >= 0) && numbers.Distinct().Count() == numbers.Length
            ? new(0, [.. numbers])
            : throw new ArgumentException("Name at least one device, each once, by its number from 0.", nameof(numbers));

    /// <summary>How many it names, or null for all that there are.</summary>
    internal int? Count => _numbers?.Length ?? (_count > 0 ? _count : null);

    /// <summary>The engine's numbers of these devices, where it has so many.</summary>
    internal int[] Of(int there)
    {
        if (_numbers is not null)
            return _numbers.All(n => n < there)
                ? [.. _numbers]
                : throw new ArgumentException($"Device {_numbers.Max()} was asked for, and the engine has {Plural(there)}, numbered from 0.");
        return _count <= there
            ? [.. Enumerable.Range(0, _count == 0 ? there : _count)]
            : throw new ArgumentException($"{_count} devices were asked for, and the engine has {there}.");
    }

    internal static string Plural(int count) => count == 1 ? "1 device" : $"{count} devices";

    /// <summary>As <see cref="ToString"/> writes it.</summary>
    internal static Devices Parse(string text) => text switch
    {
        "all" => All,
        _ when text.StartsWith("first ", StringComparison.Ordinal) => First(int.Parse(text[6..], CultureInfo.InvariantCulture)),
        _ when text.StartsWith("numbers ", StringComparison.Ordinal)
            => Numbered([.. text[8..].Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture))]),
        _ => throw new FormatException($"'{text}' does not say which devices.")
    };

    public bool Equals(Devices? other)
        => other is not null && _count == other._count && (_numbers ?? []).AsSpan().SequenceEqual(other._numbers ?? []);

    public override bool Equals(object? other) => Equals(other as Devices);

    public override int GetHashCode() => (_numbers ?? []).Aggregate(_count, HashCode.Combine);

    public override string ToString()
        => _numbers is not null ? "numbers " + string.Join(',', _numbers)
            : _count == 0 ? "all"
            : string.Create(CultureInfo.InvariantCulture, $"first {_count}");
}
