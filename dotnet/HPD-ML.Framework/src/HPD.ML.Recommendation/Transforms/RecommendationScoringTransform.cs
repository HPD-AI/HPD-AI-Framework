namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Adds "Score" for the user and the item of a row, and "Known", which is false if one of them was not in the training
/// data. The score is then the best that can be said without it, as the parameters document.
/// </summary>
public sealed class RecommendationScoringTransform : ITransform, IRequiresColumns
{
    internal static readonly Schema Added = new([
        new Column("Score", FieldType.Scalar<float>()),
        new Column("Known", FieldType.Scalar<bool>())
    ]);

    public RecommendationParameters Parameters { get; }
    public string UserColumn { get; }
    public string ItemColumn { get; }

    public RecommendationScoringTransform(RecommendationParameters parameters, string userColumn, string itemColumn)
        => (Parameters, UserColumn, ItemColumn) = (parameters, userColumn, itemColumn);

    public TransformProperties Properties => new() { PreservesRowCount = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(UserColumn, ColumnKind.Id), new(ItemColumn, ColumnKind.Id)];

    public ISchema GetOutputSchema(ISchema inputSchema) => OutputSchema(inputSchema);

    internal static ISchema OutputSchema(ISchema inputSchema)
        => inputSchema.MergeHorizontal(Added, ConflictPolicy.LastWriterWins);

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, GetOutputSchema(input.Schema),
            new ComputedColumns<(float Score, bool Known)>([UserColumn, ItemColumn], () => Score)
                .Give("Score", result => result.Score)
                .Give("Known", result => result.Known));

    private (float, bool) Score(IRow row)
    {
        int user = Parameters.Users.Find(row, UserColumn), item = Parameters.Items.Find(row, ItemColumn);
        return (Parameters.Score(user, item), user >= 0 && item >= 0);
    }
}
