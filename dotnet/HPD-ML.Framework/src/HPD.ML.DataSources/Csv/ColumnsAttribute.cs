namespace HPD.ML.DataSources;

/// <summary>
/// Gives a class the names of the columns of a CSV file, so that a wrong name does not compile. A CSV file does not say
/// what its columns hold, so declare those whose type you want; the others get a name without a type.
/// <code>
/// [Columns("houses.csv")]
/// public static partial class House
/// {
///     public static partial ColumnName&lt;float&gt; Price { get; }
///     public static partial ColumnName&lt;string&gt; City { get; }
/// }
///
/// data.Where(House.Price &lt; 100_000 &amp; House.City.Is("Boston"))
/// ILearner.LightGbmRegression(House.Price, House.Size)    // a name is text wherever text is wanted
/// </code>
/// The build reads the first line of the file, and nothing else of it.
/// </summary>
/// <param name="file">The file, from the folder of the project. A copy that has only the first line will do.</param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ColumnsAttribute(string file) : Attribute
{
    public string File => file;

    /// <summary>What is between the columns. It must be that of the <see cref="CsvOptions"/>. Default: ','.</summary>
    public char Separator { get; init; } = ',';

    /// <summary>What names with a separator in them are written in. It must be that of the <see cref="CsvOptions"/>. Default: '"'.</summary>
    public char Quote { get; init; } = '"';
}
