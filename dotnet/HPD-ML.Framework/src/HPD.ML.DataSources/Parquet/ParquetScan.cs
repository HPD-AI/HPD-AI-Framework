namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Parquet files as a source in blocks, one for each row group. Conditions are applied here: a row group that its
/// statistics prove empty is not fetched, the columns of the conditions are decoded first, and the others only for the
/// rows that remain.
/// </summary>
internal sealed class ParquetScan : ScanNode
{
    private sealed record ParquetFile(IRandomAccessSource Source, FileMetadata Metadata, SchemaTree Tree, long FooterStart);

    private sealed record Group(ParquetFile File, RowGroupMetadata Metadata, int Index);

    private readonly ParquetOptions _options;
    private readonly Group[] _groups;
    private readonly long[] _starts;
    private readonly Dictionary<ParquetFile, Node?[]> _columns;     // for each column of the schema, its place in the file
    private readonly ulong _identity;
    private readonly ulong? _version;
    private DataSchema _schema = new();

    private ParquetScan(ParquetOptions options, Group[] groups, Dictionary<ParquetFile, Node?[]> columns, DataSchema schema, ulong identity, ulong? version)
    {
        (_options, _groups, _columns, _schema, _identity, _version) = (options, groups, columns, schema, identity, version);
        _starts = new long[groups.Length + 1];
        for (int i = 0; i < groups.Length; i++)
            _starts[i + 1] = checked(_starts[i] + groups[i].Metadata.Rows);
    }

    public override DataSchema Schema => _schema;
    public override int BlockCount => _groups.Length;
    public override long BlockStart(int block) => _starts[block];
    /// <summary>The footers, lengths and schema: the same for a copy of the files, which is shuffled alike.</summary>
    public override ulong Identity => _identity;

    /// <summary>
    /// The sources' versions, or the one given in the options. The footers do not tell every change of values, and
    /// reading the values here would mean reading the files.
    /// </summary>
    public override ulong? Version => _version;
    public override FilterUse Uses(Expr<bool> condition) => FilterUse.Exact;

    public static ParquetScan Open(IReadOnlyList<IRandomAccessSource> sources, ParquetOptions options)
    {
        if (sources.Count == 0)
            throw new ArgumentException("There is no Parquet file to open.", nameof(sources));
        var files = new ParquetFile[sources.Count];
        var hashes = new List<ulong>();
        for (int i = 0; i < files.Length; i++)
        {
            try
            {
                files[i] = Footer(sources[i], options, hashes);
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"'{sources[i].Name}': {error.Message}", error);
            }
        }

        var (schema, columns) = Combine(files, options);

        var groups = new List<Group>();
        foreach (var file in files)
            for (int g = 0; g < file.Metadata.RowGroups.Count; g++)
            {
                var group = file.Metadata.RowGroups[g];
                if (group.Columns.Count != file.Tree.Leaves.Count || group.Rows > int.MaxValue)
                    throw new InvalidDataException(
                        $"'{file.Source.Name}': row group {g} has {group.Columns.Count} columns of {file.Tree.Leaves.Count}, or too many rows ({group.Rows}).");
                groups.Add(new(file, group, g));
            }
        if (options.RowGroups is { } chosen)
        {
            foreach (int g in chosen)
                if ((uint)g >= (uint)groups.Count)
                    throw new ArgumentOutOfRangeException(nameof(options), g, $"There are {groups.Count} row groups.");
            groups = [.. chosen.Select(g => groups[g])];
        }

        foreach (var field in schema.Fields)
            hashes.Add(StreamNodeHash($"{field.Name}\n{field.Type}"));
        hashes.AddRange((options.RowGroups ?? []).Select(g => (ulong)g));
        string?[] versions = options.Version is { } given ? [given] : [.. sources.Select(source => source.Version)];
        ulong? version = versions.Contains(null) ? null : SeededRandom.Key([.. versions.Select(v => StreamNodeHash(v!))]);
        return new(options, [.. groups], columns, schema, SeededRandom.Key([.. hashes]), version);
    }

    /// <summary>What a file's footer has under a key of ours, or null.</summary>
    public static string? FooterValue(IRandomAccessSource source, string key)
        => Footer(source, new(), []).Metadata.Values.GetValueOrDefault(key);

    private static ulong StreamNodeHash(string text) => Hash(System.Text.Encoding.UTF8.GetBytes(text));

    private static ulong Hash(ReadOnlySpan<byte> bytes)
    {
        ulong hash = 14695981039346656037;
        foreach (byte b in bytes)
            hash = (hash ^ b) * 1099511628211;
        return hash;
    }

    private static void Fetch(IRandomAccessSource source, IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into)
    {
        var reading = source.ReadAsync(ranges, into, default);
        if (reading.IsCompleted)
            reading.GetAwaiter().GetResult();
        else
            reading.AsTask().GetAwaiter().GetResult();
    }

    private static ParquetFile Footer(IRandomAccessSource source, ParquetOptions options, List<ulong> hashes)
    {
        long length = source.Length;
        if (length < 12)
            throw new InvalidDataException("It is too short to be a Parquet file.");
        var head = new byte[4];
        var tail = new byte[8];
        Fetch(source, [new(0, 4), new(length - 8, 8)], [head, tail]);
        if (tail.AsSpan(4).SequenceEqual("PARE"u8))
            throw new NotSupportedException($"'{source.Name}' is an encrypted Parquet file, which is not read.");
        if (!head.AsSpan().SequenceEqual("PAR1"u8) || !tail.AsSpan(4).SequenceEqual("PAR1"u8))
            throw new InvalidDataException("It is not a Parquet file, or it is cut off: it does not begin and end with PAR1.");
        long size = BinaryPrimitives.ReadUInt32LittleEndian(tail);
        if (size > length - 12 || size > options.MaxFooterBytes)
            throw new InvalidDataException(size > length - 12
                ? $"Its footer is said to be {size:N0} bytes, which is more than the file holds."
                : $"Its footer of {size:N0} bytes is over the limit of {options.MaxFooterBytes:N0}. Raise ParquetOptions.MaxFooterBytes if the file is sound.");
        var footer = new byte[size];
        long start = length - 8 - size;
        Fetch(source, [new(start, (int)size)], [footer]);
        var metadata = FileMetadata.Parse(footer);
        var tree = new SchemaTree(metadata.Schema, options.MaxDepth);
        if (metadata.Values.TryGetValue(Note.Key, out var note))
            Note.Apply(note, tree.Columns);
        hashes.Add(Hash(footer));
        hashes.Add((ulong)length);
        return new(source, metadata, tree, start);
    }

    /// <summary>One schema for all files: columns match by name, and types may only widen.</summary>
    private static (DataSchema, Dictionary<ParquetFile, Node?[]>) Combine(ParquetFile[] files, ParquetOptions options)
    {
        if (options.Vectors is { } vectors)
            foreach (var file in files)
                foreach (var column in file.Tree.Columns)
                    if (vectors.TryGetValue(column.Name, out int size))
                    {
                        if (column.VectorSize == 0)
                            SchemaTree.AsVector(column, size);
                        else if (column.VectorSize != size)
                            throw new InvalidOperationException($"'{file.Source.Name}': column '{column.Name}' holds vectors of {column.VectorSize}, not {size}.");
                    }

        // One file may have two columns of a name, as a schema may; several are matched by name, so theirs must differ.
        var names = new List<string>();
        var found = new List<Node?[]>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int f = 0; f < files.Length; f++)
        {
            var here = new HashSet<string>(StringComparer.Ordinal);
            foreach (var column in files[f].Tree.Columns)
            {
                bool again = !here.Add(column.Name);
                if (again && files.Length > 1)
                    throw new InvalidDataException($"'{files[f].Source.Name}' has two columns called '{column.Name}', so files cannot be matched by name.");
                if (again || !index.TryGetValue(column.Name, out int at))
                {
                    index[column.Name] = at = names.Count;
                    names.Add(column.Name);
                    found.Add(new Node?[files.Length]);
                }
                found[at][f] = column;
            }
        }

        foreach (var name in (options.Vectors?.Keys ?? []).Concat(options.Columns ?? []))
            if (!index.ContainsKey(name))
                throw new KeyNotFoundException($"There is no column '{name}'. The columns are: {string.Join(", ", names)}.");
        int[] wanted = options.Columns is { } chosen ? [.. chosen.Select(name => index[name])] : [.. Enumerable.Range(0, names.Count)];

        var fields = new DataField[wanted.Length];
        for (int i = 0; i < wanted.Length; i++)
        {
            var nodes = found[wanted[i]];
            string name = names[wanted[i]];
            DataType? type = null;
            for (int f = 0; f < files.Length; f++)
            {
                if (nodes[f] is not { } node)
                {
                    if (!options.Schema.AllowMissingColumns)
                        throw new InvalidOperationException(
                            $"'{files[f].Source.Name}' has no column '{name}', which another file has. " +
                            "Set ParquetOptions.Schema.AllowMissingColumns to read it as missing values.");
                    continue;
                }
                if (node.Problem is { } problem)
                    throw new NotSupportedException(
                        $"'{files[f].Source.Name}': column '{name}' cannot be read: {problem}. Leave it out with ParquetOptions.Columns.");
                var wider = type is null ? node.Type : SchemaTree.Widen(type, node.Type);
                type = wider ?? throw new InvalidOperationException(
                    $"Column '{name}' is {type} in one file and {node.Type} in '{files[f].Source.Name}', and neither widens into the other.");
            }
            fields[i] = new(name, type!);
        }

        var columns = new Dictionary<ParquetFile, Node?[]>(ReferenceEqualityComparer.Instance);
        for (int f = 0; f < files.Length; f++)
            columns[files[f]] = [.. wanted.Select(c => found[c][f])];
        return (new(fields), columns);
    }

    private ColumnBounds? Bounds(Group group, string name)
    {
        int column = _schema.IndexOf(name);
        long rows = group.Metadata.Rows;
        if (_columns[group.File][column] is not { } node)
            return new(rows, rows, 0, false, null, null);
        if (node.Leaf is not { MaxRepetition: 0 } leaf || node.Kind != NodeKind.Leaf)
            return null;
        var statistics = group.Metadata.Columns[leaf.Column].Statistics;
        bool floating = node.Type.Kind is DataKind.Float16 or DataKind.Float32 or DataKind.Float64;
        if (statistics is null || statistics.Nulls is < 0 || statistics.Nulls > rows)
            return new(rows, null, null, floating, null, null);
        // Without a known order, minimum and maximum mean nothing.
        var orders = group.File.Metadata.ColumnOrders;
        bool ordered = !node.NoStatistics && leaf.Column < orders.Count && orders[leaf.Column] is 1 or 2;
        var min = ordered ? ParquetPlanner.Bound(statistics.Min, leaf, node.Type) : null;
        var max = ordered ? ParquetPlanner.Bound(statistics.Max, leaf, node.Type) : null;
        if (min?.CompareTo(max ?? default) > 0)
            (min, max) = (null, null);
        return new(rows, statistics.Nulls, statistics.Nans, floating, min, max);
    }

    public override async ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var group = _groups[block];
        int rows = (int)group.Metadata.Rows;
        int count = rows;
        int[]? selection = null;                        // the rows that remain, null for all
        var decoded = new Dictionary<int, ColumnData>();
        try
        {
            if (filters.Any(f => !ParquetPlanner.MayMatch(f, name => Bounds(group, name))))
                (count, selection) = (0, []);

            foreach (var condition in filters)
            {
                if (count == 0)
                    break;
                string[] names = [.. condition.ColumnNames];
                int[] places = [.. names.Select(_schema.IndexOf)];
                await Decode(group, places, selection, count, decoded, pool, ct).ConfigureAwait(false);

                int[] kept = new int[count];
                int keep = 0;
                var schema = new DataSchema(places.Select(c => _schema[c]));
                using (var batch = new ColumnBatch(schema, [.. places.Select(c => decoded[c].Retain())], count))
                using (var result = condition.Evaluate(batch, pool))
                {
                    var column = result.Column<bool>();
                    var values = column.Values;
                    var valid = column.Validity;
                    for (int row = 0; row < values.Length; row++)
                        if (values[row] && valid[row])
                            kept[keep++] = row;
                }
                if (keep == count)
                    continue;
                foreach (int c in decoded.Keys.ToArray())
                {
                    var all = decoded[c];
                    decoded[c] = all.Gather(kept.AsSpan(0, keep), pool);
                    all.Dispose();
                }
                var remaining = new int[keep];
                for (int i = 0; i < keep; i++)
                    remaining[i] = selection is null ? kept[i] : selection[kept[i]];
                (count, selection) = (keep, remaining);
            }

            if (count > 0)
                await Decode(group, columns, selection, count, decoded, pool, ct).ConfigureAwait(false);

            var data = new ColumnData[columns.Count];
            try
            {
                for (int i = 0; i < data.Length; i++)
                    data[i] = count > 0 ? decoded[columns[i]].Retain() : Assembly.Missing(_schema[columns[i]].Type, 0, pool);
            }
            catch
            {
                foreach (var column in data)
                    column?.Dispose();
                throw;
            }

            long start = _starts[block];
            RowPositions sources;
            if (selection is null)
                sources = RowPositions.Range(0, start, rows);
            else
            {
                var positions = new SourceRow[selection.Length];
                for (int i = 0; i < positions.Length; i++)
                    positions[i] = new(0, start + selection[i]);
                sources = RowPositions.From(positions);
            }
            return new(new DataSchema(columns.Select(c => _schema[c])), data, count, block, sources);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException($"'{group.File.Source.Name}', row group {group.Index}: {error.Message}", error);
        }
        finally
        {
            foreach (var column in decoded.Values)
                column.Dispose();
        }
    }

    /// <summary>
    /// Adds to <paramref name="decoded"/> those of these columns that it lacks, fetched with one read. One column after
    /// another is decoded and put together, and what that took is given back before the next.
    /// </summary>
    private async ValueTask Decode(Group group, IReadOnlyList<int> columns, int[]? selection, int count,
        Dictionary<int, ColumnData> decoded, BatchPool pool, CancellationToken ct)
    {
        int rows = (int)group.Metadata.Rows;
        var nodes = _columns[group.File];
        int[] missing = [.. columns.Distinct().Where(c => !decoded.ContainsKey(c))];
        Node[] leaves = [.. missing.SelectMany(c => nodes[c]?.Leaves ?? []).DistinctBy(l => l.Leaf!.Column)];

        var ranges = new ByteRange[leaves.Length];
        for (int i = 0; i < leaves.Length; i++)
        {
            var chunk = group.Metadata.Columns[leaves[i].Leaf!.Column];
            if (chunk.Encrypted)
                throw new NotSupportedException($"Column '{leaves[i].Name}' is encrypted, which is not read.");
            if (chunk.ExternalFile is not null)
                throw new NotSupportedException($"Column '{leaves[i].Name}' is in another file, which is not read.");
            if (chunk.Type != leaves[i].Leaf!.Physical)
                throw new InvalidDataException($"Column '{leaves[i].Name}' is {leaves[i].Leaf!.Physical} in the schema and {chunk.Type} in the row group.");
            if (!Compression.Reads(chunk.Codec))
                throw new NotSupportedException(
                    $"Column '{leaves[i].Name}' is compressed with {chunk.Codec}. Read are none, Snappy, gzip, Zstandard and LZ4.");
            ranges[i] = ParquetPlanner.Chunk(chunk, group.File.FooterStart,
                ParquetPlanner.UnderstatesSizes(group.File.Metadata.CreatedBy));
        }

        using var fetched = new ReadMemory(pool, _options.MaxRowGroupBytes);
        var (fetch, places) = ParquetPlanner.Join(ranges);
        var buffers = fetch.Select(range => (Memory<byte>)fetched.Rent<byte>(range.Length).AsMemory(0, range.Length)).ToArray();
        if (fetch.Count > 0)
            await group.File.Source.ReadAsync(fetch, buffers, ct).ConfigureAwait(false);

        int first = 0;                                  // the leaves of a column follow one another
        foreach (int c in missing)
        {
            using var memory = new ReadMemory(pool, _options.MaxRowGroupBytes);
            var chunks = new Dictionary<int, ChunkDecoder>();
            var node = nodes[c];
            foreach (var wanted in node?.Leaves ?? [])
            {
                int i = first;
                while (leaves[i].Leaf!.Column != wanted.Leaf!.Column)
                    i++;
                ct.ThrowIfCancellationRequested();
                var leaf = leaves[i].Leaf!;
                var chunk = group.Metadata.Columns[leaf.Column];
                // A column of text by itself may stay codes; one inside a list or struct is made plain.
                bool keep = leaves[i].Type.Kind is DataKind.Text or DataKind.Bytes && node == leaves[i];
                var decoder = chunks[leaf.Column] = new(leaf, chunk.Codec, _options, memory, keep);
                try
                {
                    decoder.Decode(buffers[places[i].Range].Slice(places[i].Start, ranges[i].Length), chunk.Values, rows, selection, ranges[i].Start);
                }
                catch (InvalidDataException error)
                {
                    var column = _schema[c].Name;
                    var within = column == leaves[i].Name ? "" : $" (its field '{leaves[i].Name}')";
                    throw new InvalidDataException($"Column '{column}'{within}: {error.Message}", error);
                }
                catch (NotSupportedException error)
                {
                    throw new NotSupportedException($"'{group.File.Source.Name}', column '{leaves[i].Name}': {error.Message}", error);
                }
            }
            try
            {
                decoded[c] = node is not null ? new Assembly(chunks, count, memory).Column(node, _schema[c].Type) : Assembly.Missing(_schema[c].Type, count, pool);
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException)
            {
                throw new InvalidDataException($"Column '{_schema[c].Name}': {error.Message}", error);
            }
        }
    }
}
