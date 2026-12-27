namespace HPD.ML.NeuralNetworks;

/// <summary>Where a row is, for the errors.</summary>
/// <param name="Number">Counted from 1.</param>
/// <param name="Data">Which data it is in, or nothing if there is only one.</param>
internal readonly record struct RowPlace(long Number, string? Data = null)
{
    public override string ToString() => Data is null ? $"row {Number}" : $"row {Number} of the {Data} data";
}
