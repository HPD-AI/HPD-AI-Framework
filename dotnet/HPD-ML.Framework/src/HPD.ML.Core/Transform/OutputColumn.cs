namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>What steps that add or replace one column share.</summary>
internal static class OutputColumn
{
    /// <summary>The schema with this column, in the place of the one with its name if there is one.</summary>
    public static ISchema AddTo(ISchema schema, Column added)
        => new Schema(
            schema.FindByName(added.Name) is null
                ? [.. schema.Columns, added]
                : [.. schema.Columns.Select(c => c.Name == added.Name ? added : c)],
            schema.Level);

    /// <summary>The columns to ask of the step before, when these are asked for and this one is read.</summary>
    public static IEnumerable<string> Needed(ISchema input, IEnumerable<string> asked, string read)
        => asked.Where(c => input.FindByName(c) is not null).Append(read).Distinct().ToArray();
}
