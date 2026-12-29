namespace HPD.ML.Runtime;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>What a name serves, kept so that it serves the same after a restart.</summary>
/// <param name="LoadedVersion">The version of the file that the name was first loaded with in a process.</param>
/// <param name="Path">The file that serves, which a promotion or a later load may have made another one.</param>
/// <param name="Version">Its version.</param>
public sealed record ServingRecord(string LoadedVersion, string Path, string Version);

/// <summary>Keeps one <see cref="ServingRecord"/> for each name. It is used by several threads at once.</summary>
public interface IServingStore
{
    /// <summary>The record that was written last, or null if there is none.</summary>
    ServingRecord? Read(string model);

    void Write(string model, ServingRecord record);

    void Remove(string model);
}

/// <summary>
/// Keeps each name's record in a file of a folder, replaced as a whole when it is written. The model files that it names
/// have to be there after a restart too.
/// </summary>
public sealed class FileServingStore : IServingStore
{
    private readonly string _folder;

    public FileServingStore(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = Directory.CreateDirectory(folder).FullName;
    }

    public ServingRecord? Read(string model)
    {
        string file = Name(model);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(file);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        using var document = JsonDocument.Parse(bytes);
        string Text(string property)
            => document.RootElement.TryGetProperty(property, out var value) && value.GetString() is { } text
                ? text
                : throw new InvalidDataException($"'{file}' is damaged: it has no '{property}'.");
        return new(Text("loadedVersion"), Text("path"), Text("version"));
    }

    public void Write(string model, ServingRecord record)
    {
        string file = Name(model);
        string temporary = $"{file}.{System.IO.Path.GetRandomFileName()}.tmp";
        try
        {
            using (var stream = File.Create(temporary))
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                json.WriteString("model", model);
                json.WriteString("loadedVersion", record.LoadedVersion);
                json.WriteString("path", record.Path);
                json.WriteString("version", record.Version);
                json.WriteEndObject();
            }

            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Remove(string model) => File.Delete(Name(model));

    // A hash, so that no name can name a file outside the folder.
    private string Name(string model)
        => System.IO.Path.Combine(_folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(model))) + ".json");
}
