namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Something made when it is first asked for, once for all threads. A making that fails is not remembered, as
/// <see cref="Lazy{T}"/> would remember it: the next one to ask makes it again, such as after memory was freed.
/// </summary>
internal sealed class Once<T>
{
    private T? _value;
    private bool _made;
    private object? _making;

    public T Get(Func<T> make) => LazyInitializer.EnsureInitialized(ref _value, ref _made, ref _making, make)!;
}
