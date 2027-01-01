namespace HPD.ML.DataSources.Tests;

using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

/// <summary>A large file is read in blocks by several cores. Nobody may notice.</summary>
public sealed class CsvBlocksTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    /// <summary>
    /// What a simple reader makes of the file: one record after another, and every field a text. Null if a quote is
    /// never closed.
    /// </summary>
    private static List<(string Text, bool IsQuoted)[]>? Lines(string text, CsvOptions options)
    {
        var rows = new List<(string Text, bool IsQuoted)[]>();
        int at = 0, skip = options.SkipRows;
        bool isHeader = true;
        while (at < text.Length && !(rows.Count >= options.MaxRows))
        {
            if (Record(text, ref at, options) is not { } record)
                return null;
            if (!isHeader && !(record.Length > 0 && record[0] == options.CommentPrefix) && skip-- <= 0)
                rows.Add(Reference(record, options.Separator, options.Quote));
            isHeader = false;
        }
        return rows;
    }

    /// <summary>One character after another: a line break ends the record, except in quotes.</summary>
    private static string? Record(string text, ref int at, CsvOptions options)
    {
        int start = at;
        bool inQuotes = false, startsField = true, isComment = text[at] == options.CommentPrefix;
        for (; at < text.Length; at++)
        {
            char c = text[at];
            if (inQuotes)
            {
                if (c != options.Quote)
                    continue;
                if (at + 1 < text.Length && text[at + 1] == options.Quote)
                    at++;
                else
                {
                    inQuotes = false;
                    startsField = false;
                }
            }
            else if (c is '\r' or '\n')
            {
                string record = text[start..at++];
                if (c == '\r' && at < text.Length && text[at] == '\n')
                    at++;
                return record;
            }
            else
            {
                inQuotes = !isComment && startsField && c == options.Quote;
                startsField = c == options.Separator;
            }
        }
        return inQuotes ? null : text[start..];
    }

    private static List<object?[]> Rows(IDataHandle data) => data.AllRows();

    [Fact]
    public void AnyFile_GivesTheSameAsASimpleReader()
    {
        var random = new Random(1);
        string[] fields = ["1", " 23 ", "-4", "5000000000", "1.5", "1e3", "true", "False", "", "  ", "é", "x y", "\"a,b\"", "\"say \"\"hi\"\"\"", "\"open", "\"open", "\"q\"rest", "\"a,b\" ", "\"3\"  ", "\"q\" \"r\"", "\"\"\t", "\"say \"\"hi\"\"\"!", "\"\"", "#no", "\"3\"", "\"1,234\"", "\"  in  \"", "\" \"", " \"no\"",
            "\"two\nlines\"", "\"\r\n\"", "\"a\rb\"\"\n\"\",\"", "\"end\n\"\"\""];
        int broken = 0, severalLines = 0;
        string[] ends = ["\n", "\r\n", "\r"];
        for (int file = 0; file < 400; file++)
        {
            int width = random.Next(1, 5), count = random.Next(0, 30);
            string end = ends[file % 3];
            // A column mostly has one kind of field, so that not all are text.
            var kinds = Enumerable.Range(0, width).Select(_ => random.Next(2) == 0 ? fields[..random.Next(1, 7)] : fields).ToArray();
            var text = new StringBuilder(string.Join(",", Enumerable.Range(0, width).Select(i => $"C{i}")) + end);
            for (int row = 0; row < count; row++)
            {
                text.Append(random.Next(12) == 0 ? "" : random.Next(12) == 0 ? "#comment,1"
                    : string.Join(",", Enumerable.Range(0, random.Next(8) == 0 ? random.Next(width + 3) : width)
                        .Select(i => kinds[Math.Min(i, width - 1)] is var kind ? kind[random.Next(kind.Length)] : "")));
                text.Append(random.Next(20) == 0 ? ends[random.Next(3)] : end);
            }
            if (random.Next(2) == 0)
                text.Append('7'); // the last line has no end
            File.WriteAllText(_path, text.ToString());
            var options = new CsvOptions
            {
                CommentPrefix = random.Next(2) == 0 ? '#' : null,
                SkipRows = random.Next(3) == 0 ? random.Next(4) : 0,
                MaxRows = random.Next(3) == 0 ? random.Next(20) : null
            };

            var expected = Lines(text.ToString(), options);
            if (expected is null)
                broken++;
            else if (expected.Any(r => r.Any(f => f.Text.AsSpan().ContainsAny('\r', '\n'))))
                severalLines++;
            if (expected is null)
            {
                string message = Assert.Throws<InvalidOperationException>(() => CsvSource.Open(_path, options)).Message;
                Assert.Contains("never closed", message);
                // The same if the file is not read for its schema first.
                var texts = new DataSchema(new DataField("C0", DataType.Text));
                Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => CsvSource.Open(_path, texts, options)).Message);
                continue;
            }

            var data = CsvSource.Open(_path, options);
            var rows = Rows(data);
            Assert.Equal(expected.Count, rows.Count);
            Assert.Equal(expected.Count, data.RowCount);
            for (int row = 0; row < rows.Count; row++)
                for (int column = 0; column < width; column++)
                {
                    (string field, bool isQuoted) = column < expected[row].Length ? expected[row][column] : ("", false);
                    if (data.Schema[column].Type.Equals(DataType.Text))
                        Assert.Equal(isQuoted ? field : field.Trim() is { Length: > 0 } trimmed ? trimmed : null, rows[row][column]);
                    else if (field.Trim().Length == 0)
                        Assert.Null(rows[row][column]);
                    else if (rows[row][column] is not bool)
                        Assert.Equal(double.Parse(field, System.Globalization.CultureInfo.InvariantCulture), Convert.ToDouble(rows[row][column]));
                }
        }
        // Enough of both kinds.
        Assert.InRange(broken, 20, 300);
        Assert.InRange(severalLines, 50, 300);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void WhatIsWritten_IsReadAgain_WithItsLineBreaks(string lineBreak)
    {
        // Enough rows for several blocks, so that a line break in quotes does not end one.
        string[] kinds = [$"first{lineBreak}second", $"a \"quote\"{lineBreak}{lineBreak}and, more", "plain", $"x{lineBreak}#no comment"];
        string[] texts = [.. Enumerable.Range(0, 10_000).Select(i => kinds[i % 4])];
        int[] ids = [.. Enumerable.Range(1, 10_000)];
        using var written = Table.From(("Many\nwords", texts), ("Id", ids));
        CsvWriter.Write(written, _path);

        var data = CsvSource.Open(_path, new CsvOptions { CommentPrefix = '#' });

        Assert.Equal(written.Schema.Fields, data.Schema.Fields);
        Assert.Equal(texts.Select((t, i) => new object?[] { t, i + 1 }), Rows(data));
    }

    [Fact]
    public void AnyText_IsReadAgainExactlyAsItWasWritten()
    {
        var random = new Random(1);
        string[] parts = [" ", "\t", "\n", "\r", "\"", ",", "#", "a", "1", "\u00a0", "é", ""];
        var options = new CsvOptions { CommentPrefix = '#' };
        for (int file = 0; file < 200; file++)
        {
            string?[] Column() => [.. Enumerable.Range(0, 20).Select(_ => random.Next(6) == 0 ? null
                : string.Concat(Enumerable.Range(0, random.Next(5)).Select(_ => parts[random.Next(parts.Length)])))];
            (string Name, Array Values)[] columns = [.. Enumerable.Range(0, random.Next(1, 4)).Select(i => ($" {i}", (Array)Column()))];
            using var written = Table.From(columns);
            CsvWriter.Write(written, _path, options);

            var data = CsvSource.Open(_path, written.Schema, options);
            Assert.Equal(Rows(written), Rows(data));
            Assert.Equal(columns.Select(c => c.Name), CsvSource.Open(_path, options).Schema.Fields.Select(c => c.Name));
        }
    }

    [Fact]
    public void NothingInQuotes_IsAnEmptyText_ButAMissingNumber()
    {
        File.WriteAllText(_path, "Text,Number\n\"\",\"\"\n,\n\" x \",\" 3 \"\n x , 4 \n");
        var data = CsvSource.Open(_path);
        Assert.Equal([DataType.Text, DataType.Int32], data.Schema.Fields.Select(c => c.Type));
        object?[][] expected = [["", null], [null, null], [" x ", 3], ["x", 4]];
        Assert.Equal(expected, Rows(data));

        // Only what is really missing is refused.
        File.WriteAllText(_path, "Text,Number\n\"\",1\n");
        var strict = CsvSource.Open(_path, new CsvOptions { MissingValuePolicy = MissingValuePolicy.Error });
        Assert.Equal([["", 1]], Rows(strict));
    }

    [Fact]
    public void ARowLongerThanEveryBuffer_IsRead()
    {
        string text = string.Concat(Enumerable.Repeat("line, with a comma\n", 20_000)) + "end";
        File.WriteAllText(_path, $"A,B\n1,\"{text}\"\n2,short\n");
        var data = CsvSource.Open(_path);

        Assert.Equal([[1, text], [2, "short"]], Rows(data));
    }

    [Fact]
    public void AQuoteThatIsNeverClosed_IsNamed_UnlessTheRowIsNotAskedFor()
    {
        File.WriteAllText(_path, "A,B\n1,x\n2,\"open\n3,y\n");

        Assert.Contains("in the row that starts with '2,\"open'",
            Assert.Throws<InvalidOperationException>(() => CsvSource.Open(_path)).Message);
        Assert.Equal([[1, "x"]], Rows(CsvSource.Open(_path, new CsvOptions { MaxRows = 1 })));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public void IfSeveralFieldsAreWrong_TheFirstInTheFileIsReported(int threads)
    {
        var schema = new DataSchema(new DataField("A", DataType.Int32), new DataField("B", DataType.Float64));
        File.WriteAllText(_path, "A,B\n" + string.Concat(Enumerable.Range(0, 20_000).Select(i => i switch
        {
            5000 => "1,wrong\n",
            5001 => "bad,1\n",
            > 9000 => "worse,worst\n",
            _ => $"{i},{i}.5\n"
        })));
        var data = CsvSource.Open(_path, schema);

        for (int again = 0; again < 5; again++)
        {
            var error = Assert.Throws<InvalidDataException>(() => data.ToTable(new() { Threads = threads }));
            Assert.Contains("Row 5000", error.Message);
            Assert.Contains("holds 'wrong' in column 'B'", error.Message);
        }
        // Rows that are not asked for are not looked at.
        Assert.Equal(5000, CsvSource.Open(_path, schema, new() { MaxRows = 5000 }).ToTable().RowCount);
    }

    [Fact]
    public void AMissingValue_IsRefused_IfAskedFor()
    {
        File.WriteAllText(_path, "A,B\n1,x\n2,y\n,z\n4\n");
        var data = CsvSource.Open(_path, new CsvOptions { MissingValuePolicy = MissingValuePolicy.Error });

        Assert.Contains("Missing value in column 'A' at row 2", Assert.Throws<InvalidOperationException>(() => data.ToTable()).Message);
    }

    [Theory]
    [InlineData("A,A\n1,x\n2,y\n")]
    [InlineData("A,B,A\n1,2,x\n3,4,y\n")]
    public void OfTwoColumnsWithOneName_TheLastIsMeant_AsInTheSchema(string text)
    {
        File.WriteAllText(_path, text);
        var data = CsvSource.Open(_path);

        Assert.Equal(DataType.Text, data.Schema["A"].Type);
        Assert.Equal(["x", "y"], data.Values<string>("A"));
        using var table = data.ToTable();
        Assert.Equal(["x", "y"], table.Values<string>("A"));
    }

    [Fact]
    public void OtherTypes_AndHints_Work()
    {
        File.WriteAllText(_path, "A,B,C\n1.10,2024-05-06,3\n2.20,2025-06-07,4\n");
        var data = CsvSource.Open(_path, new CsvOptions
        {
            TypeHints = new Dictionary<string, Type> { ["A"] = typeof(decimal), ["B"] = typeof(DateTime), ["C"] = typeof(float) }
        });

        Assert.Equal([[1.10m, new DateTime(2024, 5, 6), 3f], [2.20m, new DateTime(2025, 6, 7), 4f]], Rows(data));
        Assert.Equal([3f, 4f], data.ReadSingles("C"));
    }

    [Fact]
    public void Reading_CanBeCancelledBetweenBatches()
    {
        File.WriteAllText(_path, "A\n" + string.Concat(Enumerable.Range(0, 20_000).Select(i => $"{i}\n")));
        var data = CsvSource.Open(_path);
        using var cancel = new CancellationTokenSource();
        int batches = 0;

        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            foreach (var batch in data.Batches(ct: cancel.Token))
                using (batch)
                {
                    batches++;
                    cancel.Cancel();
                }
        });
        Assert.Equal(1, batches);
    }

    [Fact]
    public void Numbers_DoNotDependOnTheCountryOfTheComputer()
    {
        var before = Thread.CurrentThread.CurrentCulture;
        try
        {
            var other = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            other.NumberFormat.NegativeSign = "~";
            Thread.CurrentThread.CurrentCulture = other;
            File.WriteAllText(_path, "A\n-1\n2\n");
            var data = CsvSource.Open(_path);

            Assert.Equal(DataType.Int32, data.Schema[0].Type);
            Assert.Equal([[-1], [2]], Rows(data));

            other.NumberFormat.NumberDecimalSeparator = ",";
            using var written = Table.From(("A", new[] { -1, 2 }), ("B", new[] { 1.5, -1e-300 }),
                ("C", new[] { 0.1f, float.NaN }), ("D", new[] { 1.10m, -2m }),
                ("E", new[] { new DateTime(2024, 5, 6, 7, 8, 9).AddTicks(10), DateTime.MaxValue }));
            CsvWriter.Write(written, _path);
            Assert.Equal(Rows(written), Rows(CsvSource.Open(_path, written.Schema)));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = before;
        }
    }

    // The rules, one character after another.
    private static (string Text, bool IsQuoted)[] Reference(string line, char separator, char quote)
    {
        var fields = new List<(string Text, bool IsQuoted)>();
        int i = 0;

        while (i < line.Length)
        {
            if (line[i] == quote)
            {
                // Quoted field
                i++; // skip opening quote
                var field = new StringBuilder();
                while (i < line.Length)
                {
                    if (line[i] == quote)
                    {
                        if (i + 1 < line.Length && line[i + 1] == quote)
                        {
                            field.Append(quote);
                            i += 2;
                        }
                        else
                        {
                            i++; // skip closing quote
                            break;
                        }
                    }
                    else
                    {
                        field.Append(line[i]);
                        i++;
                    }
                }
                int after = i;
                while (i < line.Length && line[i] != separator) i++;
                if (line[after..i].Trim() != "")
                    field.Append(line, after, i - after);
                fields.Add((field.ToString(), true));
                i++; // skip separator
            }
            else
            {
                // Unquoted field
                int start = i;
                while (i < line.Length && line[i] != separator) i++;
                fields.Add((line[start..i], false));
                if (i < line.Length) i++; // skip separator
            }
        }

        // Trailing separator means one more empty field
        if (line.Length > 0 && line[^1] == separator)
            fields.Add(("", false));

        return fields.ToArray();
    }
}
