namespace HPD.ML.NeuralNetworks;

using System.Text;

/// <summary>
/// The files of one run: the last checkpoint and the one before it. While it is open, no other fit can use the folder.
/// </summary>
internal sealed class CheckpointFolder : IDisposable
{
    private const string Format = "hpd-ml-checkpoint-2";

    private readonly string _folder, _last, _before, _temporary;
    private readonly FileStream _lock;
    private bool _lastIsWhole;

    public CheckpointFolder(string folder)
    {
        _folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(_folder);
        _last = Path.Combine(_folder, "checkpoint");
        _before = Path.Combine(_folder, "checkpoint.before");
        _temporary = Path.Combine(_folder, "checkpoint.tmp");
        try
        {
            _lock = new(Path.Combine(_folder, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new InvalidOperationException(
                $"Another fit is using the checkpoint folder '{_folder}'. Give each run that may happen at the same time its own folder.", error);
        }
    }

    public string Folder => _folder;

    /// <summary>
    /// The newest checkpoint that is whole, or null if there is none yet. If only damaged ones are there, that is an
    /// error: training again from the start would throw them away unasked.
    /// </summary>
    public byte[]? Read()
    {
        if (Read(_last) is { } last)
        {
            _lastIsWhole = true;
            return last;
        }
        if (Read(_before) is { } before)
            return before;
        return !File.Exists(_last) && !File.Exists(_before)
            ? null
            : throw new InvalidDataException(
                $"The checkpoints in '{_folder}' are damaged or not checkpoints of this version. Delete the folder to train from the start.");
    }

    public void Write(Action<BinaryWriter> content)
    {
        CheckedFile.Write(_last, _temporary, Format, content, () =>
        {
            // A damaged one must not take the place of the whole one before it.
            if (_lastIsWhole)
                File.Move(_last, _before, overwrite: true);
        });
        _lastIsWhole = true;
    }

    public void Dispose() => _lock.Dispose();

    private static byte[]? Read(string path)
    {
        if (!File.Exists(path))
            return null;
        byte[] all = File.ReadAllBytes(path);
        using var reader = new BinaryReader(new MemoryStream(all), Encoding.UTF8);
        return CheckedFile.IsOfFormat(reader, Format) && CheckedFile.IsWhole(reader)
            ? all[(int)reader.BaseStream.Position..]
            : null;
    }
}
