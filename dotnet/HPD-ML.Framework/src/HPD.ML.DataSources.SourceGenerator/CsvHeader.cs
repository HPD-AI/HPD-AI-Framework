using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HPD.ML.DataSources.SourceGenerator;

/// <summary>
/// Reads the names of the columns, and nothing after them, because the file can be large. The names must be those that
/// LoadCsv gives. Its own reader needs .NET 10, and the compiler can also run on .NET Framework, so a test compares the two.
/// </summary>
internal static class CsvHeader
{
    private const int MostCharacters = 1 << 24;

    /// <exception cref="InvalidDataException">The file does not start with names.</exception>
    public static List<string> Read(string path, char separator, char quote)
    {
        // Excel keeps a file open that others may read.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var text = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        if (text.Peek() < 0)
            throw new InvalidDataException("the file is empty.");

        var names = new List<string>();
        var name = new StringBuilder();
        int read = 0;
        int Next()
        {
            if (++read > MostCharacters)
                throw new InvalidDataException("its first line has no end.");
            return text.Read();
        }

        int c = Next();
        if (c is '\r' or '\n')
            throw new InvalidDataException("its first line is empty.");
        while (true)
        {
            if (c == quote)
            {
                while ((c = Next()) != quote || text.Peek() == quote)
                {
                    if (c < 0)
                        throw new InvalidDataException("a quote in its first line is never closed.");
                    if (c == quote)
                        Next(); // a quote in the name is written as two
                    name.Append((char)c);
                }
                c = Next();
                // Other text after the quote belongs to the name, and spaces alone do not.
                var after = new StringBuilder();
                for (; !IsEnd(c, separator); c = Next())
                    after.Append((char)c);
                if (!string.IsNullOrWhiteSpace(after.ToString()))
                    name.Append(after);
            }
            else
            {
                for (; !IsEnd(c, separator); c = Next())
                    name.Append((char)c);
            }
            names.Add(name.ToString());
            name.Clear();
            if (c != separator)
                return names;
            c = Next();
        }
    }

    private static bool IsEnd(int c, char separator) => c == separator || c is < 0 or '\r' or '\n';
}
