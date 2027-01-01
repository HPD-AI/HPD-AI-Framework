namespace HPD.ML.NeuralNetworks;

/// <summary>
/// What a layer keeps of what it has read, such as the text so far, so that it does not have to read it again. Unlike a
/// <see cref="State"/>, it changes while predicting too. It belongs to whoever runs the network, not to the network: each
/// <see cref="Step"/> has its own, it is not saved, and a model predicts every row with an empty one.
/// </summary>
/// <remarks>
/// It holds 0 at first. Its shape must stay the same from one run of a step to the next.
/// <para>
/// Inside a fit, your own training loop included, every run of every step starts with empty caches, of whatever shape that
/// run needs: nothing is carried from one batch to the next. So training sees what the model will see when it predicts,
/// and a batch may have any size.
/// </para>
/// <para>
/// When several devices run a step, a cache is spread as what is written into it: the heads of an attention that is split
/// stay on their devices, and so do the rows of a batch that is shared. Say nothing about it in the layer.
/// </para>
/// </remarks>
public sealed class Cache
{
    /// <summary>
    /// Whether its first axis is the rows of the batch, so that <see cref="Step.ReorderCaches"/> moves it with them. It is,
    /// unless you say otherwise, such as for a count of what has been read: <c>new Cache { PerRow = false }</c>.
    /// </summary>
    public bool PerRow { get; init; } = true;

    /// <summary>What it holds, in this shape.</summary>
    public Tensor Of(params int[] shape)
    {
        var recording = Recording.Need("A cache");
        if (!recording.Caches.TryGetValue(this, out var cache))
        {
            var leaf = new Tensor(Op.Weight, Tensor.Checked(shape));
            recording.Caches[this] = cache = (leaf, leaf);
            recording.CacheScopes[this] = Scope.Current;
        }
        return cache.Now.Sizes.SequenceEqual(shape)
            ? cache.Now
            : throw new InvalidOperationException(
                $"This cache holds {cache.Now}, but is now asked for {Tensor.Describe(shape)}. Give it the same shape everywhere.");
    }

    /// <summary>What it holds from here on.</summary>
    public void Set(Tensor value)
    {
        var recording = Recording.NeedOutsideLoop("Cache.Set");
        Of(value.Sizes);
        recording.Caches[this] = (recording.Caches[this].Leaf, value);
    }

    /// <summary>
    /// Writes values over a part of one axis, from a position on, and gives all it holds then. A run costs as much as is
    /// written, not as much as the cache is long, so this is how the newest word is added to what was read before. Call
    /// <see cref="Of"/> first, or give the whole shape to it, so that the cache has one.
    /// </summary>
    /// <param name="values">As large as the cache, but possibly shorter along the axis.</param>
    /// <param name="axis">Which axis the position is on; -1 for the last.</param>
    /// <param name="at">The position, a whole number. It may be computed, such as how many words have been read.</param>
    /// <remarks>If a run fails, what a cache has written into is lost: it holds 0 again.</remarks>
    public Tensor Write(Tensor values, int axis, Tensor at)
    {
        var recording = Recording.NeedOutsideLoop("Cache.Write");
        if (!recording.Caches.TryGetValue(this, out var cache))
            throw new InvalidOperationException("Ask the cache for its shape with Of before writing into it.");
        var written = Tensor.Put(cache.Now, values, axis, at);
        recording.Caches[this] = (cache.Leaf, written);
        return written;
    }
}
