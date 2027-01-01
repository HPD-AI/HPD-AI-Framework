namespace HPD.ML.Core;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

public static class SchemaCacheExtensions
{
    private static readonly ConditionalWeakTable<ITransform, ConditionalWeakTable<DataSchema, DataSchema>> Known = new();

    extension(ITransform transform)
    {
        /// <summary>
        /// What <see cref="ITransform.GetOutputSchema"/> gives, worked out once for each input schema and kept as long as
        /// both are. So a model that is asked again with the same schema builds no lists of columns. For a step whose
        /// output schema follows from its input schema alone, and does not change.
        /// </summary>
        public DataSchema OutputSchemaFor(DataSchema input)
        {
            var outputs = Known.GetValue(transform, static _ => new());
            if (outputs.TryGetValue(input, out var known))
                return known;
            var output = transform.GetOutputSchema(input);
            outputs.AddOrUpdate(input, output);
            return output;
        }
    }
}
