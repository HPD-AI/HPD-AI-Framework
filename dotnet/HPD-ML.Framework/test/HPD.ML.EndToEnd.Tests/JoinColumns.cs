namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;

/// <summary>Joins numbers and float vectors into a "Features" vector: a user's own transform, with its codec.</summary>
internal sealed class JoinColumns(params string[] inputs) : ITransform, IRequiresColumns
{
    public TransformProperties Properties => new();

    public IEnumerable<ColumnRequirement> RequiredColumns
        => inputs.Select(name => new ColumnRequirement(name, ColumnKind.Features));

    public ISchema GetOutputSchema(ISchema inputSchema)
        => new Schema([.. inputSchema.Columns, new Column("Features", new FieldType(typeof(float[])))]);

    public IDataHandle Apply(IDataHandle input)
    {
        var schema = GetOutputSchema(input.Schema);
        return new CursorDataHandle(schema,
            _ => new MappedCursor(input.GetCursor(input.Schema.Columns.Select(c => c.Name)), row =>
            {
                var values = input.Schema.Columns.ToDictionary(c => c.Name, c => row.GetValue<object>(c.Name));
                values["Features"] = inputs.SelectMany<string, float>(name =>
                    row.TryGetValue<float[]>(name, out var vector) ? vector : [row.GetValue<float>(name)]).ToArray();
                return new DictionaryRow(schema, values);
            }),
            input.RowCount, input.Ordering);
    }

    public sealed class Codec : IModelCodec<JoinColumns>
    {
        public string TypeId => "test.join-columns";
        public int Version => 1;
        public void Write(JoinColumns value, ModelWriter writer) => writer.WriteArray(value.Inputs);
        public JoinColumns Read(ModelReader reader) => new(reader.ReadStringArray());
    }

    private string[] Inputs => inputs;
}
