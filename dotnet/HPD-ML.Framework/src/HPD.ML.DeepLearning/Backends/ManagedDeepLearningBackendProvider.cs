namespace HPD.ML.DeepLearning.Backends;

using HPD.ML.Abstractions;
using HPD.ML.DeepLearning;

public sealed class ManagedDeepLearningBackendProvider : IDeepLearningBackendProvider
{
    public bool CanHandle(BackendSpec backend)
        => string.Equals(backend.Kind, "default", StringComparison.OrdinalIgnoreCase)
           || string.Equals(backend.Kind, "cpu", StringComparison.OrdinalIgnoreCase)
           || string.Equals(backend.Kind, "managed", StringComparison.OrdinalIgnoreCase);

    public DeepLearningBackendCapabilities GetCapabilities(BackendSpec backend)
        => DeepLearningBackendCapabilities.ManagedCpu with { SupportsTraining = false, SupportsAutodiff = false };

    public IDeepLearningTrainer CreateTrainer(DeepLearningBackendContext context)
        => new ManagedDeepLearningTrainer();
}

internal sealed class ManagedDeepLearningTrainer : IDeepLearningTrainer
{
    public NeuralNetworkParameters Train(
        NeuralNetworkDefinition definition,
        float[][] features,
        float[][] labels,
        TrainingOptions options,
        int seed)
    {
        throw new NotImplementedException("Managed deep-learning training is not implemented without Helium.");
    }
}
