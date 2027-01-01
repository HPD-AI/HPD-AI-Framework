namespace HPD.ML.DataSources;

/// <summary>What to do where a file has no value: a blank CSV field, or a JSON property that is null or absent.</summary>
public enum MissingValuePolicy
{
    /// <summary>The value is missing. NaN is a number and not a missing value.</summary>
    Missing,
    /// <summary>Throw on missing values.</summary>
    Error
}
