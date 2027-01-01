namespace HPD.ML.Transforms;

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Replaces the values of a vector column by fewer ones, the principal components: (value - mean) · components.
/// The output is always a vector, also if there is only one component.
/// </summary>
public sealed class PcaTransform : ITransform, IRequiresColumns
{
    private const int ValuesOnStack = 256;

    private readonly double[] _mean;
    private readonly double[] _weights; // the components as Strips, with whitening included

    public string ColumnName { get; }
    public string? OutputColumnName { get; }
    /// <summary>True if every component is scaled to a variance of 1.</summary>
    public bool Whiten { get; }
    public PcaParameters Parameters { get; }

    public PcaTransform(string columnName, PcaParameters parameters, bool whiten = false, string? outputColumnName = null)
    {
        int inputs = parameters.Mean.Length, count = parameters.Components.Length;
        if (count == 0 || parameters.Components.Any(c => c.Length != inputs))
            throw new ArgumentException($"There must be components, each with {inputs} weights like the mean.", nameof(parameters));
        if (parameters.ExplainedVariance.Length != count || parameters.ExplainedVarianceRatio.Length != count)
            throw new ArgumentException($"There must be one explained variance and one ratio for each of the {count} components.", nameof(parameters));

        ColumnName = columnName;
        OutputColumnName = outputColumnName;
        Whiten = whiten;
        Parameters = parameters;

        _mean = Strips.Padded(parameters.Mean);
        _weights = new double[Strips.RoundUp(count) * inputs];
        for (int c = 0; c < count; c++)
        {
            // Rows that do not vary along a component cannot be scaled to a variance of 1. They all give 0 there, and
            // anything else would blow up rounding errors.
            double variance = parameters.ExplainedVariance[c];
            double scale = !whiten ? 1 : variance > 0 ? 1 / Math.Sqrt(variance) : 0;
            for (int i = 0; i < inputs; i++)
                _weights[Strips.At(i, c, inputs)] = parameters.Components[c][i] * scale;
        }
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(ColumnName, ColumnKind.Features)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => GetOutputSchema(inputSchema, ColumnName, OutputColumnName, Parameters.Components.Length);

    /// <param name="count">How many components come out, or null if the data will decide.</param>
    internal static DataSchema GetOutputSchema(DataSchema input, string columnName, string? outputColumnName, int? count)
    {
        if (input.Find(columnName) is not { } source)
            throw new InvalidOperationException($"Column '{columnName}' not found.");

        var type = source.Type.Kind == DataKind.Large ? source.Type.Element! : source.Type;
        int? inputs = type.IsNumber ? 1 : type.Kind == DataKind.Vector ? type.Size : null;
        if (count > inputs)
            throw new InvalidOperationException(TooMany(columnName, count.Value, $"{inputs} values in a row"));

        // The old column's annotations tell about values that are gone.
        return input.With(new DataField(outputColumnName ?? columnName, count is { } size
            ? DataType.Vector(DataType.Float32, size)
            : DataType.List(DataType.Float32)));
    }

    internal static string TooMany(string columnName, int count, string limit)
        => $"PCA cannot make {count} components of column '{columnName}', which has only {limit}. " +
           $"Ask for fewer {nameof(PcaOptions.Components)}.";

    public IDataHandle Apply(IDataHandle input)
    {
        var output = this.OutputSchemaFor(input.Schema)[OutputColumnName ?? ColumnName];
        return input.Compute([output], [ColumnName], batch =>
        {
            int width = Parameters.Mean.Length, count = Parameters.Components.Length;
            ColumnSteps.CheckWidth(batch, ColumnName, width, "PCA");
            // A missing value is NaN, which makes all components of its row NaN.
            var rows = batch.ReadFeatures(ColumnName, MissingNumbers.NaN);
            var result = new float[rows.Rows * count];
            for (int row = 0; row < rows.Rows; row++)
                Project(rows[row], result.AsSpan(row * count, count));
            return [ColumnData.From<float>(result, output.Type)];
        });
    }

    private void Project(ReadOnlySpan<float> values, Span<float> result)
    {
        double[]? rented = _mean.Length > ValuesOnStack ? ArrayPool<double>.Shared.Rent(_mean.Length) : null;
        Span<double> centered = rented ?? stackalloc double[ValuesOnStack];

        // In double and before the product, because float loses the digits of large values that are close together.
        Strips.Subtract(values, _mean, centered);
        Multiply(centered[..values.Length], result);

        if (rented is not null)
            ArrayPool<double>.Shared.Return(rented);
    }

    /// <summary>
    /// Two vectors of components at a time, for all inputs. Inputs go four by four into sums of their own, because an
    /// addition has to wait for the one before it.
    /// </summary>
    private void Multiply(ReadOnlySpan<double> values, Span<float> result)
    {
        Span<double> sums = stackalloc double[Strips.Width];
        int n = values.Length, count = Vector<double>.Count;
        ref double value = ref MemoryMarshal.GetReference(values);

        for (int first = 0; first < result.Length; first += Strips.Width)
        {
            ref double weight = ref _weights[first * n];
            for (int lane = 0; lane < Strips.Width; lane += 2 * count)
            {
                Vector<double> a0 = default, a1 = default, b0 = default, b1 = default,
                    c0 = default, c1 = default, d0 = default, d1 = default;
                int i = 0;
                nuint at = (nuint)lane;
                for (; i <= n - 4; i += 4, at += 4 * Strips.Width)
                {
                    var a = new Vector<double>(Unsafe.Add(ref value, i));
                    a0 = Vector.MultiplyAddEstimate(a, Vector.LoadUnsafe(ref weight, at), a0);
                    a1 = Vector.MultiplyAddEstimate(a, Vector.LoadUnsafe(ref weight, at + (nuint)count), a1);
                    var b = new Vector<double>(Unsafe.Add(ref value, i + 1));
                    b0 = Vector.MultiplyAddEstimate(b, Vector.LoadUnsafe(ref weight, at + Strips.Width), b0);
                    b1 = Vector.MultiplyAddEstimate(b, Vector.LoadUnsafe(ref weight, at + Strips.Width + (nuint)count), b1);
                    var c = new Vector<double>(Unsafe.Add(ref value, i + 2));
                    c0 = Vector.MultiplyAddEstimate(c, Vector.LoadUnsafe(ref weight, at + 2 * Strips.Width), c0);
                    c1 = Vector.MultiplyAddEstimate(c, Vector.LoadUnsafe(ref weight, at + 2 * Strips.Width + (nuint)count), c1);
                    var d = new Vector<double>(Unsafe.Add(ref value, i + 3));
                    d0 = Vector.MultiplyAddEstimate(d, Vector.LoadUnsafe(ref weight, at + 3 * Strips.Width), d0);
                    d1 = Vector.MultiplyAddEstimate(d, Vector.LoadUnsafe(ref weight, at + 3 * Strips.Width + (nuint)count), d1);
                }
                for (; i < n; i++, at += Strips.Width)
                {
                    var a = new Vector<double>(Unsafe.Add(ref value, i));
                    a0 = Vector.MultiplyAddEstimate(a, Vector.LoadUnsafe(ref weight, at), a0);
                    a1 = Vector.MultiplyAddEstimate(a, Vector.LoadUnsafe(ref weight, at + (nuint)count), a1);
                }
                (a0 + b0 + (c0 + d0)).CopyTo(sums[lane..]);
                (a1 + b1 + (c1 + d1)).CopyTo(sums[(lane + count)..]);
            }

            var target = result[first..];
            for (int c = 0; c < Math.Min(Strips.Width, target.Length); c++)
                target[c] = (float)sums[c];
        }
    }
}
