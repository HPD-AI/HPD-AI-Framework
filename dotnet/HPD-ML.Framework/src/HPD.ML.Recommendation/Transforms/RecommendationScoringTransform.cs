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

    internal static readonly Schema Added = new([
        new Column("Score", FieldType.Scalar<float>()),
        new Column("Known", FieldType.Scalar<bool>())
    ]);

    public RecommendationParameters Parameters { get; }
    public string UserColumn { get; }
    public string ItemColumn { get; }

    public RecommendationScoringTransform(RecommendationParameters parameters, string userColumn, string itemColumn)
        => (Parameters, UserColumn, ItemColumn) = (parameters, userColumn, itemColumn);

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(UserColumn, ColumnKind.Id), new(ItemColumn, ColumnKind.Id)];

    public ISchema GetOutputSchema(ISchema inputSchema) => OutputSchema(inputSchema);

    internal static ISchema OutputSchema(ISchema inputSchema)
        => inputSchema.MergeHorizontal(Added, ConflictPolicy.LastWriterWins);

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema),
            new ComputedColumns<(float Score, bool Known)>([UserColumn, ItemColumn], () => Score)
                .Give("Score", result => result.Score)
                .Give("Known", result => result.Known));

    public IReadOnlyList<string> OperationNames => ["recommend", "similar"];

    public IReadOnlyList<ModelOperation> Operations(ISchema trainedOn)
    {
        var count = new OperationSetting("count", SettingType.WholeNumber, 10, Min: 1, Max: MostItems);
        var answer = new Schema([
            new Column("Items", new FieldType(Parameters.Items.ItemsOf([]).GetType())),
            new Column("Scores", FieldType.Scalar<float[]>()),
            new Column("Known", FieldType.Scalar<bool>())
        ]);
        return
        [
            new("recommend", Taking(UserColumn, trainedOn), answer,
                [count, new OperationSetting("includeSeen", SettingType.YesNo, false)]),
            new("similar", Taking(ItemColumn, trainedOn), answer, [count])
        ];

        static Schema Taking(string column, ISchema schema) => new([schema.FindByName(column)!]);
    }

    /// <summary>A row of answers for each row: the items, the best first, with their scores.</summary>
    public IDataHandle Invoke(string operation, IDataHandle rows, IReadOnlyDictionary<string, object> settings)
    {
        bool similar = operation == "similar";
        var (ids, column) = similar ? (Parameters.Items, ItemColumn) : (Parameters.Users, UserColumn);
        int count = (int)settings["count"];
        var items = new List<Array>();
        var scores = new List<float[]>();
        var known = new List<bool>();

        using (var cursor = rows.GetCursor([column]))
            while (cursor.MoveNext())
            {
                int place = ids.Find(cursor.Current, column);
                // A new user is no mistake and gets what most people like. Of an unknown item, nothing is like it.
                RecommendedItem[] best = !similar
                    ? Parameters.RecommendAt(place, count, (bool)settings["includeSeen"])
                    : place < 0 ? [] : Parameters.SimilarAt(place, count);
                items.Add(Parameters.Items.ItemsOf(best));
                scores.Add([.. best.Select(b => b.Score)]);
                known.Add(place >= 0);
            }

        return InMemoryDataHandle.FromColumns(
            ("Items", Parameters.Items.ColumnOf(items)), ("Scores", scores.ToArray()), ("Known", known.ToArray()));
    }

    private (float, bool) Score(IRow row)
    {
        int user = Parameters.Users.Find(row, UserColumn), item = Parameters.Items.Find(row, ItemColumn);
        return (Parameters.Score(user, item), user >= 0 && item >= 0);
    }
}
