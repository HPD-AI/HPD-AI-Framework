namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;

/// <summary>Continues from an earlier model.</summary>
internal static class InitialNetwork
{
    /// <summary>
    /// Copies the numbers of a model to a new network and keeps its scaling, or throws an error with the first difference between them.
    /// </summary>
    public static void CopyTo(Module network, Signature signature, IModel model)
    {
        if (model.Transform is not NetworkTransform old)
            throw Different($"it is a {model.Transform.GetType().Name}, not a neural network. If it is a whole pipeline, continue with that pipeline");

        string type = network.GetType().FullName!;
        if (old.Network.GetType().FullName is var oldType && oldType != type)
            throw Different($"its network is {oldType}, and this one is {type}");

        for (int i = 0; i < Math.Max(old.Signature.Features.Length, signature.Features.Length); i++)
        {
            string was = Describe(old.Signature.Features.ElementAtOrDefault(i));
            string now = Describe(signature.Features.ElementAtOrDefault(i));
            if (was != now)
                throw Different($"feature {i + 1} was {was}, and now it is {now}");
        }

        if ((old.Signature.Answer, old.Signature.Outputs) != (signature.Answer, signature.Outputs))
            throw Different(
                $"its label was {Describe(old.Signature)}, and now it is {Describe(signature)}");

        var numbers = network.Numbers();
        for (int i = 0; i < Math.Max(old.Numbers.Length, numbers.Count); i++)
        {
            string was = i < old.Numbers.Length ? Describe(old.Numbers[i].Name, old.Numbers[i].Leaf) : "missing";
            string now = i < numbers.Count ? Describe(numbers[i].Name, numbers[i].Stored.Leaf ?? old.Numbers.ElementAtOrDefault(i).Leaf) : "missing";
            if (was != now)
                throw Different($"number {i + 1} of its weights was {was}, and now it is {now}");
        }

        if (!old.Network.Options().SequenceEqual(network.Options()))
            throw Different($"the settings after the class name {network.GetType().Name} have other values");

        signature.Scaling = old.Signature.Scaling;
        foreach (var ((_, stored), (name, leaf, values)) in numbers.Zip(old.Numbers))
            if (leaf is not null && values is not null)
                stored.Load(name, leaf.Sizes, values is TernaryNumbers packed ? Ternary.Trainable(packed) : [.. values]);
    }

    private static string Describe(Feature? feature)
        => feature is null ? "missing" : $"'{feature.Name}' with {(feature.IsWords ? "words" : Tensor.Describe(feature.Shape))}";

    private static string Describe(Signature signature) => signature.Answer switch
    {
        Answer.YesNo => "yes/no",
        Answer.Class => $"one of {signature.Outputs} classes",
        _ => $"{signature.Outputs} amount(s)"
    };

    private static string Describe(string name, Tensor? leaf) => $"'{name}' of {leaf?.ToString() ?? "unknown shape"}";

    private static InvalidOperationException Different(string difference)
        => new($"Training cannot continue from the model given as 'from:', because {difference}. Use the same network, settings and columns, or fit without 'from:'.");
}
