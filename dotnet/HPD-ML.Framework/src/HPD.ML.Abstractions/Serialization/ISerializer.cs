namespace HPD.ML.Abstractions;

/// <summary>Save and load models. Native AOT compatible — no reflection.</summary>
public interface ISerializer
{
    /// <summary>
    /// Saves the requested content. Throws before writing to the destination if any part of it cannot be saved.
    /// </summary>
    void Save(SaveRequest request);

    /// <summary>Loads a complete model. Throws if the artifact was saved without the transform or the parameters.</summary>
    IModel Load(LoadRequest request);

    /// <summary>Loads only the transform. Throws if the artifact was saved without it.</summary>
    ITransform LoadTransform(LoadRequest request);

    /// <summary>Loads only the learned parameters. Throws if the artifact was saved without them.</summary>
    ILearnedParameters LoadParameters(LoadRequest request);
}
