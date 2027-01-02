namespace HPD.ML.Core;

using System.Diagnostics;
using System.Text;

/// <summary>
/// Writes the checkpoints of one fit, and goes on from the one that is there. A checkpoint holds the seed, what must be
/// the same for it to belong to a fit (the learner's settings, and the fingerprints of the data and its pipeline), and
/// the learner's state, which says where it is in the data.
/// </summary>
internal sealed class CheckpointRun
{
    private readonly CheckpointFolder _folder;
    private readonly (string What, string Value)[] _run;
    private readonly int _seed;
    private readonly Func<(int, int, bool)> _place;
    private readonly Action<BinaryWriter> _write;
    private readonly Action<BinaryReader> _read;
    private readonly Action _saved;
    private readonly TimeSpan _every;
    private readonly Stopwatch _since = Stopwatch.StartNew();
    private (int, int, bool) _written = (-1, -1, false);

    /// <param name="run">What must be the same for a checkpoint to belong to this fit.</param>
    /// <param name="place">Where the run is: a checkpoint of the same place is not written again.</param>
    /// <param name="write">Writes the learner's state.</param>
    /// <param name="read">Takes up what <paramref name="write"/> wrote.</param>
    /// <param name="saved">Called after each checkpoint.</param>
    public CheckpointRun(
        CheckpointFolder folder, double everyMinutes, (string What, string Value)[] run, int seed,
        Func<(int, int, bool)> place, Action<BinaryWriter> write, Action<BinaryReader> read, Action saved)
    {
        (_folder, _run, _seed, _place, _write, _read, _saved) = (folder, run, seed, place, write, read, saved);
        _every = everyMinutes < TimeSpan.MaxValue.TotalMinutes ? TimeSpan.FromMinutes(everyMinutes) : TimeSpan.MaxValue;
    }

    /// <summary>The seed of a checkpoint, for a fit that was given none.</summary>
    public static int? SeedOf(byte[]? checkpoint)
    {
        if (checkpoint is null)
            return null;
        using var reader = new BinaryReader(new MemoryStream(checkpoint), Encoding.UTF8);
        return reader.ReadInt32();
    }

    /// <summary>Gives the fit what the checkpoint holds, after checking that it is from the same run.</summary>
    public void Load(byte[] checkpoint)
    {
        using var reader = new BinaryReader(new MemoryStream(checkpoint), Encoding.UTF8);
        int seed = reader.ReadInt32();
        var saved = new Dictionary<string, string>();
        for (int i = reader.ReadInt32(); i > 0; i--)
            saved[reader.ReadString()] = reader.ReadString();

        var differences = _run
            .Where(r => saved.GetValueOrDefault(r.What) != r.Value)
            .Select(r => Differs(r.What, saved.GetValueOrDefault(r.What) ?? "nothing", r.Value))
            .ToList();
        if (seed != _seed)
            differences.Add(Differs("the seed", $"{seed}", $"{_seed}"));
        if (differences.Count > 0)
            throw new InvalidOperationException(
                $"The checkpoint in '{_folder.Folder}' is from another run: {string.Join("; ", differences)}. " +
                "Change that back to go on, or delete the folder or name another one to train from the start.");

        _read(reader);
        _written = _place();
    }

    public void SaveIfDue()
    {
        if (_since.Elapsed >= _every)
            Save();
    }

    /// <summary>Saves where the run is now, unless the last checkpoint already holds it.</summary>
    public void Save()
    {
        if (_written == _place())
            return;
        _folder.Write(writer =>
        {
            writer.Write(_seed);
            writer.Write(_run.Length);
            foreach (var (what, value) in _run)
            {
                writer.Write(what);
                writer.Write(value);
            }
            _write(writer);
        });
        _written = _place();
        _since.Restart();
        _saved();
    }

    // Long values, such as hashes, say nothing to a reader. The settings of an optimizer do, however long they are.
    private static string Differs(string what, string was, string now)
        => what != "the Optimizer" && was.Length + now.Length > 160 || what is "the settings of the network" or "the training rows" or "the validation rows"
                or "the model given as 'from:'" or "the data or its pipeline"
            ? $"{what} changed"
            : $"{what} changed from {was} to {now}";
}
