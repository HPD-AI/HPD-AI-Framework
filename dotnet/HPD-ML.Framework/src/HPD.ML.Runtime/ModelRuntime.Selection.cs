namespace HPD.ML.Runtime;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

public sealed partial class ModelRuntime
{
    /// <summary>
    /// The columns that an operation takes or gives. The schema that they made last is used again while the columns are
    /// the same, so that the model's steps meet a schema that they know and build nothing for it.
    /// </summary>
    private sealed class Selection
    {
        private static readonly ConditionalWeakTable<DataSchema, Selection> Known = new();

        private volatile DataSchema? _last;

        private Selection(DataSchema columns) => Names = [.. columns.Fields.Select(c => c.Name).Distinct()];

        public string[] Names { get; }

        public static Selection Of(DataSchema columns) => Known.GetValue(columns, static c => new(c));

        public DataSchema SchemaFrom(DataSchema source)
        {
            if (_last is { } last && Still(last, source))
                return last;
            return _last = new(Names.Select(name => source[name]).ToArray());
        }

        private bool Still(DataSchema last, DataSchema source)
        {
            for (int i = 0; i < Names.Length; i++)
            {
                DataField then = last[i], now = source[Names[i]];
                if (!ReferenceEquals(then, now)
                    && !(then.IsHidden == now.IsHidden && ReferenceEquals(then.Annotations, now.Annotations)
                        && then.Type.Equals(now.Type)))
                    return false;
            }

            return true;
        }
    }
}
