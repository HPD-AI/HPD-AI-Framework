namespace HPD.ML.Serialization.Zip;

using HPD.ML.Abstractions;

/// <summary>
/// C# 14 extension members that keep a complete model in one file.
/// Enables: model.Save("model.zip") and IModel.Load("model.zip")
/// </summary>
public static class ModelFileExtensions
{
    extension(IModel model)
    {
        /// <summary>
        /// Saves the complete model, replacing any file at <paramref name="path"/>. If saving fails, that file
        /// is left as it was.
        /// </summary>
        /// <param name="path">The file to write. Its directory must exist.</param>
        /// <param name="serializer">Needed only for types with a codec of your own.</param>
        public void Save(string path, ZipSerializer? serializer = null)
        {
            var target = new FileInfo(path);
            if (target.Exists && target.ResolveLinkTarget(returnFinalTarget: true) is FileInfo linked)
                target = linked;

            // Written next to the target, so that replacing it is one rename within a file system.
            string temporary = $"{target.FullName}.{Path.GetRandomFileName()}.tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew))
                {
                    if (target.Exists && !OperatingSystem.IsWindows())
                        File.SetUnixFileMode(file.SafeFileHandle, target.UnixFileMode);
                    (serializer ?? new ZipSerializer()).Save(model, SaveContent.All, new ZipFormat(), file);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, target.FullName, overwrite: true);
            }
            catch
            {
                File.Delete(temporary);
                throw;
            }
        }
    }

    extension(IModel)
    {
        /// <summary>Loads a complete model, as <c>model.Save(path)</c> wrote it.</summary>
        /// <param name="path">The file to read.</param>
        /// <param name="serializer">Needed only for types with a codec of your own.</param>
        public static IModel Load(string path, ZipSerializer? serializer = null)
        {
            using var file = File.OpenRead(path);
            return (serializer ?? new ZipSerializer()).Load(new ZipFormat(), file);
        }
    }
}
