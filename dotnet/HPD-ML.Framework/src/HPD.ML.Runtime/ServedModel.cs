namespace HPD.ML.Runtime;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// A model of a runtime, by its name. It is whatever is loaded under that name when a call is made, so it may be kept
/// while the model is replaced.
/// </summary>
public sealed class ServedModel
{
    private readonly ModelRuntime _runtime;

    internal ServedModel(ModelRuntime runtime, string name) => (_runtime, Name) = (runtime, name);

    public string Name { get; }
    public ModelInfo Info => _runtime.InfoOf(Name);

    /// <summary>Where the model stands with learning, or null if it does not learn.</summary>
    public LearningStatus? Learning => _runtime.StatusOf(Name);

    /// <summary>Tells the true answers to the rows of an earlier call.</summary>
    /// <param name="id">The <see cref="ModelAnswer.Id"/> of the call.</param>
    /// <param name="labels">The label column, a row for each row told.</param>
    /// <param name="rows">The places, from 0, of those rows in the call. Null for all of its rows in order.</param>
    /// <param name="ct">Stops.</param>
    /// <exception cref="FeedbackNotFoundException">The rows of the call are not kept.</exception>
    /// <exception cref="ArgumentException">The labels do not fit the rows.</exception>
    public Task FeedbackAsync(string id, IDataHandle labels, IReadOnlyList<int>? rows = null, CancellationToken ct = default)
        => _runtime.FeedbackAsync(Name, id, labels, rows, ct);

    /// <summary>Keeps rows to learn from that come with their answers: the model's inputs and the label.</summary>
    /// <returns>The id that <see cref="ForgetAsync"/> removes them by.</returns>
    public Task<string> AddExamplesAsync(IDataHandle rows, CancellationToken ct = default)
        => _runtime.AddExamplesAsync(Name, rows, ct);

    /// <summary>Removes the rows kept of a call or of examples. A model that has learned from them keeps that.</summary>
    public Task<bool> ForgetAsync(string id, CancellationToken ct = default) => _runtime.ForgetAsync(Name, id, ct);

    /// <inheritdoc cref="ModelRuntime.UpdateAsync"/>
    public Task<ModelUpdate> UpdateAsync(CancellationToken ct = default) => _runtime.UpdateAsync(Name, ct);

    /// <inheritdoc cref="ModelRuntime.Drift"/>
    public DriftReport Drift() => _runtime.Drift(Name);

    /// <summary>The model's answer to each row.</summary>
    /// <inheritdoc cref="InvokeAsync"/>
    public Task<ModelAnswer> PredictAsync(IDataHandle rows, string? key = null, CancellationToken ct = default)
        => _runtime.InvokeAsync(Name, ModelContract.Predict, rows, null, key, ct);

    /// <summary>
    /// Asks the model one of the questions that its contract names. A stateful model starts from the same state on every
    /// call, so that one call does not change what the next one answers.
    /// </summary>
    /// <param name="operation">The name of the operation.</param>
    /// <param name="rows">Rows with the columns that the operation takes. Other columns are not read.</param>
    /// <param name="settings">The settings that differ from their defaults.</param>
    /// <param name="key">
    /// Who or what asks, such as a customer. Calls with the same key are answered by the same version while versions
    /// share the calls and their shares stay. Null to pick by chance.
    /// </param>
    /// <param name="ct">Stops waiting for the model, and stops the work between rows.</param>
    /// <exception cref="ArgumentException">The model has no such operation, or the rows or settings do not fit it.</exception>
    /// <exception cref="ModelBusyException">Too many calls are waiting for the model.</exception>
    public Task<ModelAnswer> InvokeAsync(
        string operation, IDataHandle rows, Dictionary<string, object>? settings = null, string? key = null,
        CancellationToken ct = default)
        => _runtime.InvokeAsync(Name, operation, rows, settings, key, ct);

    /// <summary>
    /// Begins a session with a stateful operation, or takes up the one of this key: in memory, or in the store.
    /// </summary>
    /// <param name="operation">The name of the operation.</param>
    /// <param name="key">What the session is of, such as a store or a sensor. Null for a new one with a random key.</param>
    /// <param name="ct">Stops opening.</param>
    /// <exception cref="ArgumentException">There is no such operation, or it keeps nothing.</exception>
    public Task<RuntimeSession> OpenAsync(string operation = ModelContract.Predict, string? key = null, CancellationToken ct = default)
        => _runtime.OpenAsync(Name, operation, key, ct);

    /// <summary>A session that was opened before.</summary>
    /// <exception cref="SessionNotFoundException">There is none of this key.</exception>
    public Task<RuntimeSession> SessionAsync(string operation, string key, CancellationToken ct = default)
        => _runtime.SessionAsync(Name, operation, key, ct);
}
