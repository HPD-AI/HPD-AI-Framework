namespace HPD.ML.NeuralNetworks;

using System.Runtime.InteropServices;

/// <summary>
/// <see cref="Op.ByteMatMul"/> of the plain kernel, one number after another. A ternary matrix is prepared as its
/// scale, and then its stored bytes as they are.
/// </summary>
internal sealed class PlainByteMatMulPlan(Tensor node, bool prepared) : IKernelPlan
{
    private readonly int _rows = node.Sizes[0], _columns = node.Sizes[1], _inner = node.Inputs[0].Sizes[1];
    private readonly bool _ternary = node.Inputs[1].Type == ElementType.Ternary;

    // The rounded rows.
    public KernelSizes Sizes => new(
        _ternary ? sizeof(float) + Ternary.Bytes(_inner * _columns) : 0, (long)_inner * sizeof(float), 1);

    public void Prepare(StoredWeight weight, Span<byte> into)
    {
        MemoryMarshal.Write(into, weight.Scales.Span[0]);
        weight.Values.Span.CopyTo(into[sizeof(float)..]);
    }

    public void Run(in KernelCall call, int tile)
    {
        if (_ternary && !prepared)
            throw new NotSupportedException("A ternary weight must be frozen.");
        Span<float> bytes = call.Scratch.AsSpan(0, _inner);
        var codes = _ternary ? call.Prepared.Span[sizeof(float)..] : default;
        float scale = _ternary ? MemoryMarshal.Read<float>(call.Prepared.Span) : 1;

        for (int r = 0; r < _rows; r++)
        {
            var row = call.A.Floats.AsSpan(r * _inner, _inner);
            var result = call.Output.Floats.AsSpan(r * _columns, _columns);
            float largest = 0;
            foreach (float number in row)
                largest = MathF.Max(largest, MathF.Abs(number));
            if (!float.IsFinite(largest))
            {
                result.Fill(float.NaN);
                continue;
            }
            float step = Ternary.Step(largest), factor = 1 / step;
            for (int k = 0; k < _inner; k++)
                bytes[k] = Math.Clamp(MathF.Round(row[k] * factor), -127, 127);

            for (int c = 0; c < _columns; c++)
            {
                if (_ternary)
                {
                    int sum = 0;
                    for (int k = 0; k < _inner; k++)
                        sum += (int)bytes[k] * Ternary.At(codes, k * _columns + c);
                    result[c] = sum * step * scale;
                }
                else
                {
                    float sum = 0;
                    for (int k = 0; k < _inner; k++)
                        sum = MathF.FusedMultiplyAdd(bytes[k], call.B.Floats[k * _columns + c], sum);
                    result[c] = sum * step;
                }
            }
        }
    }
}
