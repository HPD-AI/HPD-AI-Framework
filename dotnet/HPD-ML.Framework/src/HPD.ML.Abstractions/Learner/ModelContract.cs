namespace HPD.ML.Abstractions;

/// <summary>What a model can be asked, and what it takes and gives for each. It is saved with the model.</summary>
/// <param name="Operations">The questions the model answers. A model that predicts has one named <see cref="Predict"/>.</param>
/// <param name="Reference">What the training data looked like, to compare later data with. Null if it was not kept.</param>
public sealed record ModelContract(IReadOnlyList<ModelOperation> Operations, IReadOnlyList<ColumnSummary>? Reference = null)
{
    /// <summary>Where the model came from, if it continued from another.</summary>
    public ModelOrigin? Origin { get; init; }

    /// <summary>The name of the operation that predicts.</summary>
    public const string Predict = "predict";

    /// <summary>The operation of this name, or null if the model has none.</summary>
    public ModelOperation? Find(string name) => Operations.FirstOrDefault(o => o.Name == name);
}

/// <summary>One question that a model answers.</summary>
/// <param name="Name">The name it is asked by.</param>
/// <param name="Inputs">The columns that the caller gives. The label that was trained on is not one of them.</param>
/// <param name="Outputs">The columns that the model adds or changes, without those that only its own steps use.</param>
/// <param name="Settings">Values of one call that are not columns, such as how many items to give.</param>
/// <param name="Stateful">True if the answer to a row depends on the rows before it.</param>
public sealed record ModelOperation(
    string Name, DataSchema Inputs, DataSchema Outputs, IReadOnlyList<OperationSetting> Settings, bool Stateful = false)
{
    /// <summary>What each input holds, in the order of <see cref="Inputs"/>.</summary>
    public IReadOnlyList<InputDetail> Details { get; init; } = [];
}

/// <summary>What a value is, which its C# type alone does not say.</summary>
public enum ValueKind
{
    Number,
    WholeNumber,
    YesNo,
    Text,
    Time,
    /// <summary>One of a set of values that the model knows.</summary>
    Category,
    /// <summary>Several numbers, such as a vector or the pixels of a picture.</summary>
    Numbers,
    /// <summary>A file, such as a picture: its bytes, or its name where the model runs.</summary>
    File
}

/// <summary>What one input holds.</summary>
/// <param name="Column">The name of the input.</param>
/// <param name="Kind">What its values are.</param>
/// <param name="Values">
/// For a <see cref="ValueKind.Category"/>, the values that the model knows. Another value is not refused: what the model
/// does with it is up to its step.
/// </param>
public sealed record InputDetail(string Column, ValueKind Kind, IReadOnlyList<string>? Values = null);

/// <summary>What a model continued from.</summary>
/// <param name="FromVersion">The version of the model that it continued from.</param>
/// <param name="Rows">The rows that it learned from since.</param>
/// <param name="Through">When the newest of them was told, in UTC ticks,</param>
/// <param name="ThroughRow">and its place among those told at that time.</param>
public sealed record ModelOrigin(string FromVersion, long Rows, long Through = 0, int ThroughRow = -1);

/// <summary>What a summary of a column counts.</summary>
public enum SummaryOf
{
    /// <summary>The numbers themselves, in ranges.</summary>
    Value,
    /// <summary>The values, each by itself.</summary>
    Category,
    /// <summary>The length of each text or file, in ranges.</summary>
    Length,
    /// <summary>The length of each vector, the square root of the sum of its squares, in ranges.</summary>
    Norm
}

/// <summary>How the values of a column were spread in the training data. It holds no row.</summary>
/// <param name="Column">The name of the column.</param>
/// <param name="Output">True for what the model answered on the training data, false for what it was given.</param>
/// <param name="Rows">How many rows were counted.</param>
/// <param name="Missing">The share of them that had no value.</param>
/// <param name="Of">What the shares count.</param>
/// <param name="Edges">The bounds between ranges: a value up to the first edge is in the first range.</param>
/// <param name="Values">For <see cref="SummaryOf.Category"/>, the commonest values.</param>
/// <param name="Shares">
/// The share of the rows with a value in each range, one more than there are edges; or in each of
/// <paramref name="Values"/>, and then one for all others.
/// </param>
public sealed record ColumnSummary(
    string Column, bool Output, long Rows, double Missing, SummaryOf Of,
    IReadOnlyList<double> Edges, IReadOnlyList<string> Values, IReadOnlyList<double> Shares);

/// <summary>What a setting of an operation holds.</summary>
public enum SettingType
{
    WholeNumber,
    YesNo
}

/// <summary>A value that a call of an operation may give.</summary>
/// <param name="Name">The name it is given by.</param>
/// <param name="Type">An <c>int</c> or a <c>bool</c>.</param>
/// <param name="Default">The value of a call that does not give it.</param>
/// <param name="Min">The least a number may be.</param>
/// <param name="Max">The most a number may be.</param>
public sealed record OperationSetting(string Name, SettingType Type, object Default, int? Min = null, int? Max = null);
