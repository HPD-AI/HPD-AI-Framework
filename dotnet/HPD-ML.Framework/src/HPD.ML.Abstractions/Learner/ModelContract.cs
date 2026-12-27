namespace HPD.ML.Abstractions;

/// <summary>What a model can be asked, and what it takes and gives for each. It is saved with the model.</summary>
/// <param name="Operations">The questions the model answers. A model that predicts has one named <see cref="Predict"/>.</param>
public sealed record ModelContract(IReadOnlyList<ModelOperation> Operations)
{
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
    string Name, ISchema Inputs, ISchema Outputs, IReadOnlyList<OperationSetting> Settings, bool Stateful = false);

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
