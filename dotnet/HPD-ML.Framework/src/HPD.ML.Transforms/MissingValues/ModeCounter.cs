namespace HPD.ML.Transforms;

using System.Numerics;
using System.Runtime.InteropServices;
using HPD.ML.Core;

/// <summary>
/// Counts equal numbers and gives the most frequent one; of equally frequent ones, the one that came first. Where the
/// different numbers do not fit the memory budget, their counts are written to files, split by hash, and each part is
/// added up on its own.
/// </summary>
/// <remarks>-0 and 0 are equal, and the answer is the one that came first.</remarks>
internal sealed class ModeCounter : IDisposable
{
    private const int Parts = 64, BytesPerValue = 48, Fewest = 64;

    private readonly int _most;
    private readonly int _depth;
    private readonly Dictionary<float, (long Count, long First, float Value)> _counts = [];
    private BinaryWriter?[]? _parts;
    private long _place;

    public ModeCounter() : this(0) { }

    private ModeCounter(int depth)
    {
        _depth = depth;
        var pool = HPD.ML.Abstractions.BatchPool.Shared;
        _most = (int)Math.Clamp(AllRows.Most(pool) / BytesPerValue, Fewest, int.MaxValue / 2);
    }

    public void Add(float value) => Add(value, 1, _place++, value);

    private void Add(float key, long count, long first, float value)
    {
        ref var held = ref CollectionsMarshal.GetValueRefOrAddDefault(_counts, key, out bool there);
        if (!there)
            held = (count, first, value);
        else
        {
            held.Count += count;
            if (first < held.First)
                (held.First, held.Value) = (first, value);
        }
        // Each level splits by other bits of the hash, which has 32: beyond that all equal hashes stay together.
        if (!there && _counts.Count > _most && _depth < 5)
            Write();
    }

    private void Write()
    {
        _parts ??= new BinaryWriter?[Parts];
        foreach (var (key, (count, first, value)) in _counts)
        {
            // The dictionary's own equality: -0 with 0.
            uint hash = BitOperations.RotateLeft((uint)(key == 0 ? 0 : BitConverter.SingleToInt32Bits(key)) * 0x9E3779B1u, 6 * _depth);
            var part = _parts[hash >> 26] ??= new BinaryWriter(Create());
            part.Write(value);
            part.Write(count);
            part.Write(first);
        }
        _counts.Clear();
    }

    private static FileStream Create()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.DeleteOnClose, BufferSize = 4096
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new(Path.Combine(Path.GetTempPath(), $"hpd-ml-mode-{Guid.NewGuid():N}.bin"), options);
    }

    /// <summary>0 if there were no numbers. Call once, after the last one.</summary>
    public float Mode(CancellationToken ct) => Best(ct) is { Count: > 0 } best ? best.Value : 0f;

    private (long Count, long First, float Value) Best(CancellationToken ct)
    {
        (long Count, long First, float Value) best = (0, long.MaxValue, 0f);
        if (_parts is null)
        {
            foreach (var entry in _counts.Values)
                Take(entry);
            return best;
        }

        Write();
        for (int i = 0; i < _parts.Length; i++)
        {
            if (_parts[i] is not { } part)
                continue;
            ct.ThrowIfCancellationRequested();
            using (part)
            using (var child = new ModeCounter(_depth + 1))
            {
                part.Flush();
                part.BaseStream.Position = 0;
                using var reader = new BinaryReader(part.BaseStream);
                long entries = part.BaseStream.Length / (sizeof(float) + 2 * sizeof(long));
                for (long e = 0; e < entries; e++)
                {
                    float value = reader.ReadSingle();
                    long count = reader.ReadInt64(), first = reader.ReadInt64();
                    child.Add(value, count, first, value);
                }
                Take(child.Best(ct));
            }
            _parts[i] = null;
        }
        return best;

        void Take((long Count, long First, float Value) entry)
        {
            if (entry.Count > best.Count || (entry.Count == best.Count && entry.First < best.First))
                best = entry;
        }
    }

    public void Dispose()
    {
        foreach (var part in _parts ?? [])
            part?.Dispose();
    }
}
