namespace HPD.ML.DataSources;

using System.Globalization;

internal static class TextValue
{
    /// <summary>
    /// Parses text as one of the less common column types a type hint can ask for (decimal, uint,
    /// DateTime and so on), or returns null if the text or the type does not allow it.
    /// </summary>
    public static object? ParseOther(string text, Type type)
    {
        try
        {
            return Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is FormatException or OverflowException or InvalidCastException or ArgumentException)
        {
            return null;
        }
    }
}
