namespace HPD.ML.Core;

/// <summary>Annotations by which a step tells later ones what a column means.</summary>
internal static class ColumnRoles
{
    /// <summary>In a column of clusters: the number (int) of the rows that belong to none.</summary>
    public const string NoiseLabel = "role:NoiseLabel";
}
