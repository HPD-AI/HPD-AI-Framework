namespace HPD.ML.Transforms;

using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Hashes column values to a fixed-size integer range (feature hashing / hashing trick). A missing value stays missing.
/// </summary>
public sealed class HashTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly int _numBits;
    private readonly uint _seed;

    public string ColumnName => _columnName;
    public string? OutputColumnName => _outputColumnName;
    public int NumBits => _numBits;
    public uint Seed => _seed;

    public HashTransform(string columnName, int numBits = 16, uint seed = 314489979, string? outputColumnName = null)
    {
        _columnName = columnName;
        _numBits = numBits;
        _seed = seed;
        _outputColumnName = outputColumnName;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => ColumnSteps.OutputSchema(inputSchema, _columnName, _outputColumnName, DataType.UInt32);

    public IDataHandle Apply(IDataHandle input)
    {
        uint mask = (1u << _numBits) - 1;
        return ColumnSteps.Apply(input, this.OutputSchemaFor(input.Schema), _columnName, _outputColumnName, batch =>
        {
            var column = batch[_columnName];
            bool isText = column.Type.Kind is DataKind.Text or DataKind.Bytes or DataKind.Categorical;
            using var hashes = new ColumnWriter<uint>(capacity: batch.Rows);
            for (int row = 0; row < batch.Rows; row++)
                if (column.IsMissing(row))
                    hashes.AppendMissing();
                else
                    hashes.Append(mask & MurmurHash3(
                        isText ? column.Text()[row] : Encoding.UTF8.GetBytes(column.GetValue(row)!.ToString()!), _seed));
            return hashes.Finish();
        });
    }

    internal static uint MurmurHash3(ReadOnlySpan<byte> bytes, uint seed)
    {
        uint h = seed;
        int i = 0;

        while (i + 4 <= bytes.Length)
        {
            uint k = BitConverter.ToUInt32(bytes[i..]);
            k *= 0xcc9e2d51; k = (k << 15) | (k >> 17); k *= 0x1b873593;
            h ^= k; h = (h << 13) | (h >> 19); h = h * 5 + 0xe6546b64;
            i += 4;
        }

        uint remaining = 0;
        switch (bytes.Length - i)
        {
            case 3: remaining ^= (uint)bytes[i + 2] << 16; goto case 2;
            case 2: remaining ^= (uint)bytes[i + 1] << 8; goto case 1;
            case 1: remaining ^= bytes[i];
                remaining *= 0xcc9e2d51;
                remaining = (remaining << 15) | (remaining >> 17);
                remaining *= 0x1b873593;
                h ^= remaining;
                break;
        }

        h ^= (uint)bytes.Length;
        h ^= h >> 16; h *= 0x85ebca6b; h ^= h >> 13; h *= 0xc2b2ae35; h ^= h >> 16;
        return h;
    }
}
