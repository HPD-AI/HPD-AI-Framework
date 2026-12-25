namespace HPD.ML.DataSources.Tests;

using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A large file is read in pieces by several cores. Nobody may notice.</summary>
public sealed class CsvPiecesTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly int _pieceLength = CsvText.PieceLength;

    public void Dispose()
    {
        CsvText.PieceLength = _pieceLength;
        File.Delete(_path);
    }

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

    private static List<object?[]> Rows(IDataHandle data)
    {
        string[] names = [.. data.Schema.Columns.Select(c => c.Name)];
        var rows = new List<object?[]>();
        using var cursor = data.GetCursor(names);
        while (cursor.MoveNext())
            rows.Add(Array.ConvertAll(names, name => cursor.Current.GetValue<object?>(name)));
        return rows;
    }

    [Fact]
    public void AnyFile_InPiecesOfAnySize_GivesTheSameAsASimpleReader()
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
            ISchema? first = null;
            string? error = null;
            foreach (int length in new[] { 1, 2, 7, 64, 1 << 20 })
            {
                CsvText.PieceLength = length;
                if (expected is null)
                {
                    string message = Assert.Throws<InvalidOperationException>(() => CsvDataHandle.Create(_path, options)).Message;
                    Assert.Contains("never closed", message);
                    Assert.Equal(error ??= message, message);
                    // The same if the file is not read for its schema first.
                    var texts = CsvDataHandle.Create(_path, new SchemaBuilder().AddColumn("C0", new FieldType(typeof(string))).Build(), options);
                    Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => Rows(texts)).Message);
                    Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => texts.Materialize()).Message);
                    continue;
                }

                var data = CsvDataHandle.Create(_path, options);
                first ??= data.Schema;
                Assert.Equal(first.Columns, data.Schema.Columns);

                var table = data.Materialize();
                Assert.Equal(expected.Count, table.RowCount);
                var rows = Rows(data);
                Assert.Equal(rows, Rows(table));
                for (int row = 0; row < rows.Count; row++)
                    for (int column = 0; column < width; column++)
                    {
                        (string field, bool isQuoted) = column < expected[row].Length ? expected[row][column] : ("", false);
                        if (data.Schema.Columns[column].Type.ClrType == typeof(string))
                            Assert.Equal(isQuoted ? field : field.Trim() is { Length: > 0 } trimmed ? trimmed : null, rows[row][column]);
                        else if (field.Trim().Length > 0 && rows[row][column] is not bool)
                            Assert.Equal(double.Parse(field, System.Globalization.CultureInfo.InvariantCulture), Convert.ToDouble(rows[row][column]));
                    }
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
        string[] texts = [$"first{lineBreak}second", $"a \"quote\"{lineBreak}{lineBreak}and, more", "plain", $"x{lineBreak}#no comment"];
        var schema = new SchemaBuilder().AddColumn("Many\nwords", new FieldType(typeof(string))).AddColumn<int>("Id").Build();
        var written = InMemoryDataHandle.FromColumns(("Many\nwords", texts), ("Id", new[] { 1, 2, 3, 4 }));
        CsvWriter.Write(written, _path);

        foreach (int length in new[] { 1, 10, 1 << 20 })
        {
            CsvText.PieceLength = length;
            var data = CsvDataHandle.Create(_path, new CsvOptions { CommentPrefix = '#' });
            Assert.Equal(schema.Columns, data.Schema.Columns);
            Assert.Equal(texts.Select((t, i) => new object?[] { t, i + 1 }), Rows(data));
            Assert.Equal(Rows(data), Rows(data.Materialize()));
        }
    }

    [Theory]
    [InlineData(MissingValuePolicy.NaN)]
    [InlineData(MissingValuePolicy.DefaultValue)]
    public void AnyText_IsReadAgainExactlyAsItWasWritten(MissingValuePolicy policy)
    {
        var random = new Random(1);
        string[] parts = [" ", "\t", "\n", "\r", "\"", ",", "#", "a", "1", "\u00a0", "é", ""];
        var options = new CsvOptions { CommentPrefix = '#', MissingValuePolicy = policy };
        for (int file = 0; file < 200; file++)
        {
            string?[] Column() => [.. Enumerable.Range(0, 20).Select(_ => random.Next(6) == 0 ? null
                : string.Concat(Enumerable.Range(0, random.Next(5)).Select(_ => parts[random.Next(parts.Length)])))];
            (string Name, Array Values)[] columns = [.. Enumerable.Range(0, random.Next(1, 4)).Select(i => ($" {i}", (Array)Column()))];
            var written = InMemoryDataHandle.FromColumns(columns);
            CsvWriter.Write(written, _path, options);

            CsvText.PieceLength = random.Next(1, 100);
            var data = CsvDataHandle.Create(_path, (Schema)written.Schema, options);
            Assert.Equal(Rows(written), Rows(data));
            Assert.Equal(Rows(written), Rows(data.Materialize()));
            Assert.Equal(columns.Select(c => c.Name), CsvDataHandle.Create(_path, options).Schema.Columns.Select(c => c.Name));
        }
    }

    [Fact]
    public void NothingInQuotes_IsAnEmptyText_ButAMissingNumber()
    {
        File.WriteAllText(_path, "Text,Number\n\"\",\"\"\n,\n\" x \",\" 3 \"\n x , 4 \n");
        var data = CsvDataHandle.Create(_path);
        Assert.Equal([typeof(string), typeof(double)], data.Schema.Columns.Select(c => c.Type.ClrType));
        object?[][] expected = [["", double.NaN], [null, double.NaN], [" x ", 3.0], ["x", 4.0]];
        Assert.Equal(expected, Rows(data));
        Assert.Equal(expected, Rows(data.Materialize()));

        // Only what is really missing is refused.
        File.WriteAllText(_path, "Text,Number\n\"\",1\n");
        var strict = CsvDataHandle.Create(_path, new CsvOptions { MissingValuePolicy = MissingValuePolicy.Error });
        Assert.Equal([["", 1]], Rows(strict));
        Assert.Equal([["", 1]], Rows(strict.Materialize()));
    }

    [Fact]
    public void ARowLongerThanEveryBuffer_IsRead()
    {
        string text = string.Concat(Enumerable.Repeat("line, with a comma\n", 20_000)) + "end";
        File.WriteAllText(_path, $"A,B\n1,\"{text}\"\n2,short\n");
        CsvText.PieceLength = 1000;
        var data = CsvDataHandle.Create(_path);

        Assert.Equal([[1, text], [2, "short"]], Rows(data));
        Assert.Equal([[1, text], [2, "short"]], Rows(data.Materialize()));
    }

    [Fact]
    public void AQuoteThatIsNeverClosed_IsNamed_UnlessTheRowIsNotAskedFor()
    {
        File.WriteAllText(_path, "A,B\n1,x\n2,\"open\n3,y\n");

        Assert.Contains("in the row that starts with '2,\"open'",
            Assert.Throws<InvalidOperationException>(() => CsvDataHandle.Create(_path)).Message);
        Assert.Equal([[1, "x"]], Rows(CsvDataHandle.Create(_path, new CsvOptions { MaxRows = 1 }).Materialize()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(1 << 20)]
    public void IfSeveralFieldsAreWrong_TheFirstInTheFileIsReported(int pieceLength)
    {
        CsvText.PieceLength = pieceLength;
        var schema = new SchemaBuilder().AddColumn<int>("A").AddColumn<double>("B").Build();
        File.WriteAllText(_path, "A,B\n" + string.Concat(Enumerable.Range(0, 200).Select(i => i switch
        {
            120 => "1,wrong\n",
            121 => "bad,1\n",
            > 150 => "worse,worst\n",
            _ => $"{i},{i}.5\n"
        })));
        var data = CsvDataHandle.Create(_path, schema);

        var error = Assert.Throws<InvalidCastException>(() => data.Materialize());
        Assert.Contains("Column 'B' holds the text 'wrong'", error.Message);
        // The same as row by row.
        Assert.Equal(Assert.Throws<InvalidCastException>(() => Rows(data)).Message, error.Message);
        // Rows that are not asked for are not looked at.
        Assert.Equal(120, CsvDataHandle.Create(_path, schema, new() { MaxRows = 120 }).Materialize().RowCount);
    }

    [Fact]
    public void AMissingValue_IsRefused_IfAskedFor()
    {
        CsvText.PieceLength = 10;
        File.WriteAllText(_path, "A,B\n1,x\n2,y\n,z\n4\n");
        var data = CsvDataHandle.Create(_path, new CsvOptions { MissingValuePolicy = MissingValuePolicy.Error });

        Assert.Equal("Missing value in column 'A'.", Assert.Throws<InvalidOperationException>(() => data.Materialize()).Message);
    }

    [Theory]
    [InlineData("A,A\n1,x\n2,y\n")]
    [InlineData("A,B,A\n1,2,x\n3,4,y\n")]
    public void OfTwoColumnsWithOneName_TheLastIsMeant_AsInTheSchema(string text)
    {
        File.WriteAllText(_path, text);
        var data = CsvDataHandle.Create(_path);

        Assert.Equal(typeof(string), data.Schema.FindByName("A")!.Type.ClrType);
        foreach (var rows in new[] { data, data.Materialize() })
        {
            var values = new List<string>();
            using var cursor = rows.GetCursor(["A"]);
            while (cursor.MoveNext())
                values.Add(cursor.Current.GetValue<string>("A"));
            Assert.Equal(["x", "y"], values);
        }
    }

    [Fact]
    public void OtherTypes_AndHints_Work()
    {
        CsvText.PieceLength = 16;
        File.WriteAllText(_path, "A,B,C\n1.10,2024-05-06,3\n2.20,2025-06-07,4\n");
        var data = CsvDataHandle.Create(_path, new CsvOptions
        {
            TypeHints = new Dictionary<string, Type> { ["A"] = typeof(decimal), ["B"] = typeof(DateTime), ["C"] = typeof(float) }
        }).Materialize();

        Assert.Equal([[1.10m, new DateTime(2024, 5, 6), 3f], [2.20m, new DateTime(2025, 6, 7), 4f]], Rows(data));
        Assert.True(data.TryGetColumnBatch<float>("C", 0, 2, out _));
    }

    [Fact]
    public void Learning_CanBeCancelledWhileTheFileIsRead()
    {
        CsvText.PieceLength = 100;
        File.WriteAllText(_path, "A\n" + string.Concat(Enumerable.Range(0, 5000).Select(i => $"{i}\n")));
        int rows = 0;
        Assert.Throws<OperationCanceledException>(() => ((IColumnSource)CsvDataHandle.Create(_path)).Read(["A"], () =>
        {
            if (Interlocked.Increment(ref rows) > 100)
                throw new OperationCanceledException();
        }));
        Assert.InRange(rows, 101, 1000);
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
            var data = CsvDataHandle.Create(_path);

            Assert.Equal(typeof(int), data.Schema.Columns[0].Type.ClrType);
            Assert.Equal([[-1], [2]], Rows(data));

            other.NumberFormat.NumberDecimalSeparator = ",";
            var written = InMemoryDataHandle.FromColumns(("A", new[] { -1, 2 }), ("B", new[] { 1.5, -1e-300 }),
                ("C", new[] { 0.1f, float.NaN }), ("D", new[] { 1.10m, -2m }),
                ("E", new[] { new DateTime(2024, 5, 6, 7, 8, 9).AddTicks(1), DateTime.MaxValue }));
            CsvWriter.Write(written, _path);
            Assert.Equal(Rows(written), Rows(CsvDataHandle.Create(_path, (Schema)written.Schema)));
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
