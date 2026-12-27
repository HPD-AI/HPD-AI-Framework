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
public sealed record ModelOperation(string Name, ISchema Inputs, ISchema Outputs);
