namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Adds "Score" for the user and the item of a row, and "Known", which is false if one of them was not in the training
/// data. The score is then the best that can be said without it, as the parameters document.
/// </summary>
public sealed class RecommendationScoringTransform : ITransform, IRequiresColumns, IProvidesOperations
{
    private const int MostItems = 1000;

    internal static readonly DataField[] Added = [new("Score", DataType.Float32), new("Known", DataType.Bool)];

    public RecommendationParameters Parameters { get; }
    public string UserColumn { get; }
    public string ItemColumn { get; }

    public RecommendationScoringTransform(RecommendationParameters parameters, string userColumn, string itemColumn)
        => (Parameters, UserColumn, ItemColumn) = (parameters, userColumn, itemColumn);

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(UserColumn, ColumnKind.Id), new(ItemColumn, ColumnKind.Id)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => OutputSchema(inputSchema);

    internal static DataSchema OutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

    public IDataHandle Apply(IDataHandle input)
        => input.Compute(Added, [UserColumn, ItemColumn], batch =>
        {
            int[] users = Parameters.Users.Find(batch, UserColumn), items = Parameters.Items.Find(batch, ItemColumn);
            var scores = new float[batch.Rows];
            var known = new bool[batch.Rows];
            for (int row = 0; row < scores.Length; row++)
                (scores[row], known[row]) = (Parameters.Score(users[row], items[row]), users[row] >= 0 && items[row] >= 0);
            return [ColumnData.From<float>(scores), ColumnData.From<bool>(known)];
        });

    public IReadOnlyList<string> OperationNames => ["recommend", "similar"];

    public IReadOnlyList<ModelOperation> Operations(DataSchema trainedOn)
    {
        var count = new OperationSetting("count", SettingType.WholeNumber, 10, Min: 1, Max: MostItems);
        var answer = new DataSchema(Answer());
        return
        [
            new("recommend", Taking(UserColumn, trainedOn), answer,
                [count, new OperationSetting("includeSeen", SettingType.YesNo, false)]),
            new("similar", Taking(ItemColumn, trainedOn), answer, [count])
        ];

        static DataSchema Taking(string column, DataSchema schema) => new(schema[column]);
    }

    private DataField[] Answer() =>
    [
        new("Items", DataType.List(Parameters.Items.DataType)),
        new("Scores", DataType.List(DataType.Float32)),
        new("Known", DataType.Bool)
    ];

    /// <summary>A row of answers for each row: the items, the best first, with their scores.</summary>
    public IDataHandle Invoke(string operation, IDataHandle rows, IReadOnlyDictionary<string, object> settings)
    {
        bool similar = operation == "similar";
        var (ids, column) = similar ? (Parameters.Items, ItemColumn) : (Parameters.Users, UserColumn);
        int count = (int)settings["count"];
        var items = new List<Array>();
        var scores = new List<float[]>();
        var known = new List<bool>();

        foreach (var batch in rows.Batches(new() { Columns = [column] }))
            using (batch)
                foreach (int place in ids.Find(batch, column))
                {
                    // A new user is no mistake and gets what most people like. Of an unknown item, nothing is like it.
                    RecommendedItem[] best = !similar
                        ? Parameters.RecommendAt(place, count, (bool)settings["includeSeen"])
                        : place < 0 ? [] : Parameters.SimilarAt(place, count);
                    items.Add(Parameters.Items.ItemsOf(best));
                    scores.Add([.. best.Select(b => b.Score)]);
                    known.Add(place >= 0);
                }

        var answer = Answer();
        return Table.From(
            ("Items", Parameters.Items.ColumnOf([.. items])),
            ("Scores", ColumnData.FromArray(scores.ToArray(), answer[1].Type)),
            ("Known", ColumnData.From<bool>(known.ToArray())));
    }
}
