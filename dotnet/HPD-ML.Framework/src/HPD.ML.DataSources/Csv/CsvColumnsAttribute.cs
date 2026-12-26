namespace HPD.ML.DataSources;

/// <summary>
/// Gives a class the names of the columns of a CSV file, so that a wrong name does not compile.
/// <code>
/// [CsvColumns("houses.csv")]
/// public static partial class House;
///
/// ILearner.LightGbmRegression(House.Price)
/// </code>
/// House.Price is the text "Price". The build reads the first line of the file, and nothing else of it.
/// </summary>
/// <param name="file">The file, from the folder of the project. A copy that has only the first line will do.</param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class CsvColumnsAttribute(string file) : Attribute
{
    public string File => file;

    /// <summary>What is between the columns. It must be that of the <see cref="CsvOptions"/>. Default: ','.</summary>
    public char Separator { get; init; } = ',';

    /// <summary>What names with a separator in them are written in. It must be that of the <see cref="CsvOptions"/>. Default: '"'.</summary>
    public char Quote { get; init; } = '"';
}
