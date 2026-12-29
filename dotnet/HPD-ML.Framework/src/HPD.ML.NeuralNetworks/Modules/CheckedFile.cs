namespace HPD.ML.NeuralNetworks;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// A file that says what it is, holds a checksum, and is never half written: it is written beside the old one and
/// renamed into place.
/// </summary>
internal static class CheckedFile
{
    /// <summary>Called while a file is written, with what is written and where. The tests throw in it, as if stopped.</summary>
    [ThreadStatic]
    internal static Action<string, FileStream>? Writing;

    /// <param name="path">Where the file goes.</param>
    /// <param name="temporary">Where it is written first, in the same folder.</param>
    /// <param name="format">What kind of file it is.</param>
    /// <param name="content">Writes what it holds.</param>
    /// <param name="before">Called when the new file is complete, to keep the old one.</param>
    public static void Write(string path, string temporary, string format, Action<BinaryWriter> content, Action? before = null)
    {
        bool written = false;
        try
        {
            using (var file = File.Create(temporary))
            using (var writer = new BinaryWriter(file, Encoding.UTF8))
            {
                writer.Write(format);
                long start = file.Position;
                writer.Write(new byte[SHA256.HashSizeInBytes]);
                content(writer);
                writer.Flush();
                Writing?.Invoke(path, file);

                file.Position = start + SHA256.HashSizeInBytes;
                byte[] check = SHA256.HashData(file);
                file.Position = start;
                writer.Write(check);
                writer.Flush();
                // On the disk before it takes the place of the old one.
                file.Flush(flushToDisk: true);
            }
            before?.Invoke();
            File.Move(temporary, path, overwrite: true);
            written = true;
        }
        finally
        {
            if (!written)
                File.Delete(temporary);
        }
    }

    /// <summary>Whether the file starts as one of this format does.</summary>
    public static bool IsOfFormat(BinaryReader reader, string format)
    {
        // Compared as bytes: a file of another kind may not even start with text.
        byte[] start = [(byte)format.Length, .. Encoding.UTF8.GetBytes(format)];
        return reader.ReadBytes(start.Length).SequenceEqual(start);
    }

    /// <summary>Whether it holds what was written. Leaves the reader at the start of the content.</summary>
    public static bool IsWhole(BinaryReader reader)
    {
        // Checked before anything is read: a wrong size could ask for all memory.
        byte[] check = reader.ReadBytes(SHA256.HashSizeInBytes);
        long start = reader.BaseStream.Position;
        bool whole = check.SequenceEqual(SHA256.HashData(reader.BaseStream));
        reader.BaseStream.Position = start;
        return whole;
    }
}
