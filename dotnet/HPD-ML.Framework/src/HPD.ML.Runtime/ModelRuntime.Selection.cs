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
        private static readonly ConditionalWeakTable<ISchema, Selection> Known = new();

        private volatile Schema? _last;

        private Selection(ISchema columns) => Names = [.. columns.Columns.Select(c => c.Name).Distinct()];

        public string[] Names { get; }

        public static Selection Of(ISchema columns) => Known.GetValue(columns, static c => new(c));

        public Schema SchemaFrom(ISchema source)
        {
            if (_last is { } last && Still(last, source))
                return last;
            var columns = new IColumn[Names.Length];
            for (int i = 0; i < Names.Length; i++)
                columns[i] = source.FindByName(Names[i])!;
            return _last = new(columns);
        }

        private bool Still(Schema last, ISchema source)
        {
            for (int i = 0; i < Names.Length; i++)
            {
                IColumn then = last.Columns[i], now = source.FindByName(Names[i])!;
                if (!ReferenceEquals(then, now)
                    && !(then.IsHidden == now.IsHidden && ReferenceEquals(then.Annotations, now.Annotations)
                        && Same(then.Type, now.Type)))
                    return false;
            }

            return true;
        }

        private static bool Same(IFieldType a, IFieldType b)
        {
            if (a.ClrType != b.ClrType || a.IsVector != b.IsVector || a.Dimensions?.Count != b.Dimensions?.Count)
                return false;
            for (int i = 0; i < (a.Dimensions?.Count ?? 0); i++)
                if (a.Dimensions![i] != b.Dimensions![i])
                    return false;
            return true;
        }
    }
}
