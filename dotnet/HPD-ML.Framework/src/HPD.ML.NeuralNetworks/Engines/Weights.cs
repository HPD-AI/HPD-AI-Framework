namespace HPD.ML.NeuralNetworks;

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

/// <summary>Numbers of a weight as they are stored: the values in their format, and their scales, if the format has any.</summary>
internal sealed record StoredWeight(ElementType Format, ReadOnlyMemory<byte> Values, ReadOnlyMemory<float> Scales)
{
    /// <summary>Float numbers. Nothing is copied.</summary>
    public static StoredWeight Of(float[] numbers) => new(ElementType.Float32, new FloatBytes(numbers).Memory, default);

    /// <summary>The numbers of a float weight: the very array it was made of, if there is one.</summary>
    public float[] Floats()
    {
        if (Format != ElementType.Float32)
            throw new NotSupportedException($"These are {Format} numbers, not {ElementType.Float32}.");
        return MemoryMarshal.TryGetMemoryManager<byte, FloatBytes>(Values, out var manager, out int start, out int length)
            && start == 0 && length == manager.Numbers.Length * sizeof(float)
                ? manager.Numbers
                : MemoryMarshal.Cast<byte, float>(Values.Span).ToArray();
    }

    private sealed class FloatBytes(float[] numbers) : MemoryManager<byte>
    {
        public float[] Numbers => numbers;
        public override Span<byte> GetSpan() => MemoryMarshal.AsBytes(numbers.AsSpan());
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }
}

/// <summary>
/// The weights that are frozen, as they are in prediction. What kernels prepare from them is kept here, so that the
/// programs for several shapes of the same network share it.
/// </summary>
internal sealed class Weights
{
    /// <summary>Where prepared memory starts: on a boundary of this many bytes.</summary>
    public const int Alignment = 64;

    private readonly ConcurrentDictionary<Tensor, StoredWeight> _stored = new();
    private readonly ConcurrentDictionary<(Tensor Weight, IKernel Kernel, object? Layout), Lazy<ReadOnlyMemory<byte>>> _prepared = new();

    /// <summary>No weight is frozen. A new one each time, because it keeps what is prepared.</summary>
    public static Weights None => new();

    public void Add(Tensor weight, StoredWeight numbers) => _stored[weight] = numbers;

    public void Add(Tensor weight, float[] numbers) => Add(weight, StoredWeight.Of(numbers));

    public bool TryGet(Tensor weight, out StoredWeight numbers) => _stored.TryGetValue(weight, out numbers!);

    /// <summary>What a kernel made of a weight. It is made the first time only.</summary>
    public ReadOnlyMemory<byte> Prepared(Tensor weight, IKernel kernel, IKernelPlan plan)
        => plan.TakesStored ? _stored[weight].Values : _prepared.GetOrAdd((weight, kernel, plan.Layout), _ => new(() =>
        {
            var memory = Aligned(checked((int)plan.Sizes.Prepared));
            plan.Prepare(_stored[weight], memory.Span);
            return memory;
        })).Value;

    public static Memory<byte> Aligned(int bytes)
    {
        // Pinned, so that it stays where it is. It is freed with whatever holds it.
        var all = GC.AllocateUninitializedArray<byte>(bytes + Alignment, pinned: true);
        int skip = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(all, 0) & (Alignment - 1));
        return all.AsMemory(skip, bytes);
    }
}
