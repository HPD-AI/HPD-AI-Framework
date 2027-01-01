namespace HPD.ML.NeuralNetworks;

/// <summary>The ordinary losses. Each is one number, the average over the rows.</summary>
public static class Losses
{
    /// <summary>For yes/no: the target is 1 or 0, and above 0 the prediction means yes.</summary>
    public static Tensor YesNo(Tensor predicted, Tensor target)
    {
        Check(predicted, target, "Reshape the target, for example with Reshape(target, -1, 1)");
        return Tensor.Mean(Tensor.Softplus(predicted) - predicted * target);
    }

    /// <summary>
    /// For classes: <paramref name="predicted"/> has a score for every class along its last axis, and
    /// <paramref name="classes"/> the number of the right one, from 0, at every place. So scores of [rows, classes] take
    /// numbers of [rows], and those of [rows, length, words] numbers of [rows, length]. It is the cross entropy, averaged
    /// over the places that have an answer.
    /// </summary>
    /// <remarks>
    /// A class number of -1 marks a place without an answer, such as the padding after a short text: it adds nothing to
    /// the loss, gets no gradient and is not counted. Where no place has an answer, the loss is 0. Any other number that
    /// is not a class fails the run. Numbers travel as floats, which are whole and exact up to 16,777,216, so that is the
    /// most classes there can be.
    /// </remarks>
    public static Tensor Classes(Tensor predicted, Tensor classes)
    {
        if (predicted.Sizes.Length < 2 || !classes.Sizes.AsSpan().SequenceEqual(predicted.Sizes.AsSpan(0, predicted.Sizes.Length - 1)))
            throw new ArgumentException(
                $"The prediction is {predicted}, and the classes {classes}. Give scores of at least rows and classes, and the " +
                "number of the right class for every line of scores, so that the classes have the shape of the prediction " +
                (predicted.Sizes.SequenceEqual(classes.Sizes)
                    ? "without its last axis. For a share of every class instead of one number, use Losses.Probabilities."
                    : "without its last axis, for example with Reshape(classes, -1)."));
        if (predicted.Sizes[^1] > MostClasses)
            throw new ArgumentException($"{predicted} has more than {MostClasses} classes, whose numbers a float cannot tell apart.");

        var lost = new Tensor(Op.ClassLoss, classes.Sizes, [predicted, classes]);
        // Class numbers are whole, so those above -0.5 are the places with an answer. With none, 0 / 1.
        var count = Tensor.Sum(classes > -0.5f);
        return Tensor.Reshape(Tensor.Sum(lost) / (count + (1f - (count > 0f))), [.. predicted.Sizes.Select(_ => 1)]);
    }

    /// <summary>The most classes of which every number is a float of its own.</summary>
    private const int MostClasses = 1 << 24;

    /// <summary>
    /// For classes where the right answer is not one class: <paramref name="target"/> has, along its last axis, the share
    /// of every class, such as what another network gives (distillation) or classes that are mixed. It has the shape of
    /// <paramref name="predicted"/>, and takes as much memory. For one right class, use <see cref="Classes"/>.
    /// </summary>
    public static Tensor Probabilities(Tensor predicted, Tensor target)
    {
        Check(predicted, target, "Give the share of every class; for the number of the right class, use Losses.Classes");
        if (predicted.Sizes.Length < 2)
            throw new ArgumentException($"The prediction is {predicted}, but needs at least rows and classes.");
        return -Tensor.Sum(target * Tensor.LogSoftmax(predicted)) * ((float)predicted.Sizes[^1] / predicted.Length);
    }

    /// <summary>For amounts: the squared error.</summary>
    public static Tensor Amount(Tensor predicted, Tensor target)
    {
        Check(predicted, target, "Reshape the target, for example with Reshape(target, -1, 1)");
        return Tensor.Mean((predicted - target) * (predicted - target));
    }

    // Otherwise [4, 1] and [4] would be compared as 4 times 4 numbers.
    private static void Check(Tensor predicted, Tensor target, string advice)
    {
        if (!predicted.Sizes.SequenceEqual(target.Sizes))
            throw new ArgumentException($"The prediction is {predicted}, but the target {target}. They must have the same shape. {advice}.");
    }
}
