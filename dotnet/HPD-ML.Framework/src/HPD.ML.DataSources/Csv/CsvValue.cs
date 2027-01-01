namespace HPD.ML.DataSources;

using System.Globalization;

/// <summary>How the text of a field becomes a whole number. Numbers are written in the same way in every country.</summary>
internal static class CsvValue
{
    public static bool TryParse(ReadOnlySpan<char> text, out int value) => int.TryParse(text, CultureInfo.InvariantCulture, out value);
    public static bool TryParse(ReadOnlySpan<char> text, out long value) => long.TryParse(text, CultureInfo.InvariantCulture, out value);
}
