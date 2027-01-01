# HPD-ML-DataSources

HPD ML DataSources package for HPD applications.

## Install

```bash
dotnet add package HPD-ML-DataSources
```

## Column names that the compiler checks

`"Prise"` in place of `"Price"` is found when the program runs. To find it when you build, point a class at the file:

```csharp
[Columns("houses.csv")]
public static partial class House
{
    public static partial ColumnName<float> Price { get; }
    public static partial ColumnName<string> City { get; }
}
```

Now `House` has every column of the file, your editor suggests them, and a wrong one does not compile. A CSV file does
not say what its columns hold, so you declare those whose type you want; the others get a name without a type:

```csharp
var houses = IDataHandle.LoadCsv("houses.csv");
var cheap = houses.Where(House.Price < 100_000f & House.City.Is("Boston"));
var model = (ILearner.MinMaxNormalize(House.Size)
    | ILearner.LightGbmRegression(House.Price, House.Size))
    .Fit(cheap);
```

- A name is text wherever text is wanted, so `LightGbmRegression(House.Price)` works. Text still works too.
- The path starts at the folder of the project. The build reads the first line of the file and nothing after it.
- A name that C# does not allow gets underscores: `House size (m²)` is `House.House_size__m__`, and `2nd floor` is
  `House._2nd_floor`. Your editor shows the real name.
- For columns that you make yourself, add them to the class: `public static ColumnName<float[]> Features { get; } = new("Features");`.
- With another separator, say so: `[Columns("houses.csv", Separator = ';')]`. `LoadCsv` needs it in its options too.

**Large or private files.** The file has to be there wherever the program is built, also on a server. If it is not part of
your code, keep a copy that has only the first line, such as `houses.columns.csv`, and name that one.

**When the file changes**, the next build sees it. For a file outside the folder of the project, first add
`<None Include="../data/houses.csv" />` to the project. Without it, the build does not notice until some code changes too.

It does not check what is in a column, or whether a file that you load later has the same ones. That is checked when the
program runs, before training starts.

| Message | What to do |
| --- | --- |
| `HPDDS001` | Write `partial` before `class`, also for the classes around it |
| `HPDDS002` | The file is not there. See "Large or private files" |
| `HPDDS003` | The first line cannot be read. The message says why |
| `HPDDS004` | A column is called like the class. Give the class another name |
| `HPDDS005` | Two columns would get the same name in C#. Write them in the class yourself |
| `HPDDS006` | Only one column was found. The separator is probably another one |
| `HPDDS007` | A property that you declared names no column. Correct it |

## Parquet

```csharp
var data = IDataHandle.LoadParquet("train-*.parquet");
var model = ILearner.LightGbmRegression(House.Price, House.Size).Fit(data.Where(House.Size > 0));
```

Only the footers are read when data is opened. A row group whose statistics prove that no row matches a condition is not
fetched; the columns of the conditions are decoded first, and the others only for the rows that remain.

- **Read:** all physical types; whole and floating numbers (with `Float16`), dates, times, timestamps (`INT96` as
  nanoseconds), decimals up to 38 digits, UUID, text, bytes, lists (also the old layouts), structs, maps,
  `FINITE_VECTOR`.
- **Encodings:** plain, dictionary, RLE, the three delta encodings and byte stream split. Data pages of both versions.
- **Compression:** none, Snappy, gzip, Zstandard, LZ4 and LZ4_RAW.
- **Refused with an error that says so:** encrypted files, Brotli and LZO, ALP, `INTERVAL`, `VARIANT`, decimals over 38
  digits, 12-byte timestamps, levels that are bit-packed, and `INT96` times outside 1677 to 2262. A column that is not
  read can be left out with `ParquetOptions.Columns`.
- An annotation that is unknown, or does not fit its column, is ignored: the column is read as it is stored.
- A page that is read is compared with its CRC-32 where the writer stored one (pyarrow does with
  `write_page_checksum=True`), and damage is an error that names the file, row group, column and page.
  `ParquetOptions.VerifyPageChecksums` turns this off.

A list has no size in Parquet. To read one as a vector, say its size, and every row is checked:
`new ParquetOptions { Vectors = new Dictionary<string, int> { ["embedding"] = 768 } }`.

Several files are one data. Columns match by name and types may only widen. A column that a file lacks is an error
unless `ParquetOptions.Schema` allows missing columns.

### What is noticed of damage and change

| Case | What happens |
|---|---|
| Damaged bytes in a page that has a checksum | An error when the page is read. A page that is not read, because a filter or the choice of columns leaves it out, is not checked. |
| A file without page checksums | Read as it is: damaged values can come out as values. |
| Damage in a footer or page header | Neither has a checksum. Most of it fails to parse, but a changed number or statistic may go unnoticed. |
| A local file written while open | Refused, by its length and write time. A write that leaves both is not seen. |
| A saved read position, and files whose footers or lengths differ | Refused. |
| A saved read position, and files with other write times | Refused, also if the values are the same, such as after a copy that did not keep the times. |
| A source whose `Version` is null, such as one that knows only a length | A position is not taken up. |

`ParquetOptions.Version` is your own name for a version of the files, such as a dataset's revision. Given when saving and
when resuming, it takes the place of write times and `IRandomAccessSource.Version`, and then the files are the same
because you say so. Neither a position nor these checks is proof of the values against someone who means to change them.

A file is untrusted input. `ParquetOptions` bounds the footer, pages, dictionaries, nesting and the memory for one row
group. Bytes in storage of your own are read through `IRandomAccessSource`.

### Writing and caching

```csharp
data.SaveParquet("clean.parquet", new() { Compression = ParquetCompression.Zstd, RowGroupBytes = 64 << 20 });
var cached = data.Where(House.Size > 0).CacheTo("sized.parquet");
```

Rows are gathered into row groups of `RowGroupBytes` and written column by column, so one row group is held in memory,
however large the data is. Columns are encoded at once, on as many threads as `Threads` says (one per processor unless
given), and the file is the same whatever that is. Each chunk gets a dictionary if that makes it smaller. Statistics, the page index and page
checksums are written. The file is written beside the one named and renamed when it is whole.

Every type that is read is written and read back as it was, missing values included; vectors keep their shape and
timestamps their time zone (other readers see a list, and UTC). Categorical columns are written as text. Refused: sparse
columns, large values, times and timestamps in seconds, structs without fields, missing map keys, and data without
columns. Annotations, such as roles, and hidden columns are not written. Vectors are written as lists, not as
`FINITE_VECTOR`, which released readers do not open.

`CacheTo(path)` reads the file at `path` if it was made of the same source files, expressions, selected columns and
`key`, and otherwise writes it. A delegate step, which every transform's is, and data that is not from files need a
`key` that you give. It cannot see that what a delegate does or holds has changed, such as a model fitted anew, nor
files that a delegate reads itself: change the key then. A shuffled order over a cache is not the one over the data,
and a row's position is its place in the cache.

## Missing values

A blank field in a CSV file, and a property that is null or absent in a JSON file, is a missing value. NaN is a number
and not a missing value. A column of whole numbers with gaps stays a column of whole numbers.
`ITransform.ReplaceMissing`, `ITransform.IndicateMissing` and `ITransform.DropMissing` deal with them. Learners that
cannot take them refuse them and name the column and row.

To refuse gaps when the file is read, say so:

```csharp
var data = IDataHandle.LoadCsv("customers.csv", new() { MissingValuePolicy = MissingValuePolicy.Error });
```

## Quotes in CSV files

A field in quotes can hold separators and line breaks. A quote inside it is written as two:

```text
Id,Comment
1,"Good, but slow.
She said ""never again""."
```

A text in quotes is read exactly as it is, with the spaces around it. `""` is an empty text, and a field with nothing in
it is a missing one. `CsvWriter` writes them that way, so texts come back as they were saved.

Spaces between a closing quote and the separator do not count. Other text there belongs to the field, as in Excel and
pandas: `"a"b` is `ab`.

A quote that is never closed is an error that names the row it starts in.

## Use When

Use this package when you need this HPD ML capability.
