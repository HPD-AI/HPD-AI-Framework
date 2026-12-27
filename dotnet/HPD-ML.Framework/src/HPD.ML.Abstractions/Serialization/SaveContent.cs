namespace HPD.ML.Abstractions;

/// <summary>
/// What a saved artifact holds. Runtime state of stateful transforms is never part of it:
/// a loaded transform always starts from its initial state.
/// </summary>
[Flags]
public enum SaveContent
{
    /// <summary><see cref="IModel.Parameters"/>. Read back with <see cref="ISerializer.LoadParameters"/>.</summary>
    LearnedParameters = 1,

    /// <summary>
    /// <see cref="IModel.Transform"/>: every step in order, with its configuration and the learned
    /// parameters it scores with. Read back with <see cref="ISerializer.LoadTransform"/>.
    /// </summary>
    PipelineTopology = 2,

    /// <summary>The complete model. Read back with <see cref="ISerializer.Load"/>.</summary>
    All = LearnedParameters | PipelineTopology
}
