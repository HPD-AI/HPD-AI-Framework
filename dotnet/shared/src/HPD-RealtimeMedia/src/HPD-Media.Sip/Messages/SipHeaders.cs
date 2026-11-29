#nullable enable

using System.Buffers;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>One header line: the name as written and the value (unfolded, leading and trailing whitespace removed).</summary>
/// <param name="Name">The header name as written (a compact form stays compact).</param>
/// <param name="Value">The value of the line; a list header line may hold several comma-separated values.</param>
public readonly record struct SipHeader(string Name, string Value);

/// <summary>Parses every value of one header (list headers already split at top-level commas) into a typed value.</summary>
/// <typeparam name="T">The typed value.</typeparam>
/// <param name="values">The values in message order; never empty.</param>
/// <param name="value">The parsed value.</param>
/// <returns>False when the values are malformed.</returns>
public delegate bool SipHeaderValueParser<T>(IReadOnlyList<string> values, [MaybeNullWhen(false)] out T value);

/// <summary>
/// An AOT-safe descriptor of a typed header: its name, compact form, parser, and formatter. <see cref="SipHeaders.TryGet{T}"/>
/// parses a field once per message and caches the result.
/// </summary>
/// <typeparam name="T">The typed value.</typeparam>
public sealed class SipHeaderField<T>
{
    private readonly SipHeaderValueParser<T> parser;
    private readonly Func<T, string> formatter;

    /// <summary>Creates a field descriptor.</summary>
    /// <param name="name">The full header name.</param>
    /// <param name="parser">Parses the header's values.</param>
    /// <param name="formatter">Formats a value for <see cref="SipHeaders.Set{T}"/>; null uses <see cref="object.ToString"/>.</param>
    public SipHeaderField(string name, SipHeaderValueParser<T> parser, Func<T, string>? formatter = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(parser);
        if (!SipTextScanner.IsToken(name))
        {
            throw new ArgumentException($"'{name}' is not a header name token.", nameof(name));
        }

        Id = SipHeaderTable.Lookup(name);
        Name = Id == SipHeaderId.Unknown ? name : SipHeaderTable.FullName(Id);
        CompactForm = SipHeaderTable.CompactForm(Id);
        this.parser = parser;
        this.formatter = formatter ?? (static value => value?.ToString() ?? string.Empty);
    }

    /// <summary>Gets the full header name.</summary>
    public string Name { get; }

    /// <summary>Gets the compact form, or null when the header has none.</summary>
    public char? CompactForm { get; }

    internal SipHeaderId Id { get; }

    /// <summary>Parses <paramref name="values"/> with this field's parser.</summary>
    public bool TryParse(IReadOnlyList<string> values, [MaybeNullWhen(false)] out T value) => parser(values, out value);

    /// <summary>Formats <paramref name="value"/> as a header value.</summary>
    public string Format(T value) => formatter(value);

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>
/// The header lines of a message, in order, names stored as written. Lookups match names ASCII case-insensitively and
/// accept compact forms. Headers of a received message are read-only: they reference the received bytes and materialize
/// strings only when read; mutators throw <see cref="InvalidOperationException"/>.
/// </summary>
public sealed class SipHeaders : IEnumerable<SipHeader>
{
    private readonly ReadOnlyMemory<byte> raw;
    private readonly bool readOnly;
    private Entry[] entries;
    private int count;
    private string?[]? names;
    private string?[]? values;
    private CacheEntry[]? cache;
    private int version;

    /// <summary>Creates an empty, writable header collection.</summary>
    public SipHeaders()
    {
        entries = new Entry[8];
        names = new string?[8];
        values = new string?[8];
    }

    internal SipHeaders(ReadOnlyMemory<byte> raw, Entry[] entries, int count)
    {
        this.raw = raw;
        this.entries = entries;
        this.count = count;
        readOnly = true;
    }

    /// <summary>Gets the number of header lines.</summary>
    public int Count => count;

    /// <summary>Gets whether the headers belong to a received message and cannot change.</summary>
    public bool IsReadOnly => readOnly;

    /// <summary>Gets the header line at <paramref name="index"/>.</summary>
    public SipHeader this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)count, nameof(index));
            return new SipHeader(GetName(index), GetValue(index));
        }
    }

    /// <summary>
    /// Gets the first value of <paramref name="name"/>: for a list header the first comma-separated value, otherwise the
    /// first line's value. Null when absent.
    /// </summary>
    public string? Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        SipHeaderId id = SipHeaderTable.Lookup(name);
        for (int i = 0; i < count; i++)
        {
            if (!Matches(i, id, name))
            {
                continue;
            }

            string value = GetValue(i);
            if (!SipHeaderTable.IsList(id))
            {
                return value;
            }

            foreach (string element in Split(value))
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>
    /// Gets every value of <paramref name="name"/> in order. Lines of list headers (Via, Route, Contact, Allow, Supported,
    /// and the other list headers of RFC 3261 section 7.3.1) are split at commas outside quoted strings and angle brackets, with empty elements
    /// dropped; other headers give one value per line.
    /// </summary>
    public IReadOnlyList<string> GetAll(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return GetAll(SipHeaderTable.Lookup(name), name);
    }

    /// <summary>Gets whether at least one line of <paramref name="name"/> is present.</summary>
    public bool Contains(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return IndexOf(SipHeaderTable.Lookup(name), name, 0) >= 0;
    }

    /// <summary>Counts the lines of <paramref name="name"/>.</summary>
    public int CountOf(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        SipHeaderId id = SipHeaderTable.Lookup(name);
        int result = 0;
        for (int i = 0; i < count; i++)
        {
            if (Matches(i, id, name))
            {
                result++;
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the typed value of <paramref name="field"/>, parsed once and cached. Returns false when the header is absent or
    /// malformed; <see cref="Contains"/> tells the two apart.
    /// </summary>
    public bool TryGet<T>(SipHeaderField<T> field, [MaybeNullWhen(false)] out T value)
    {
        ArgumentNullException.ThrowIfNull(field);
        CacheEntry[]? current = Volatile.Read(ref cache);
        if (current is not null)
        {
            foreach (CacheEntry entry in current)
            {
                if (ReferenceEquals(entry.Field, field) && entry.Version == version)
                {
                    value = entry.Success ? (T)entry.Value! : default;
                    return entry.Success;
                }
            }
        }

        IReadOnlyList<string> all = GetAll(field.Id, field.Name);
        bool present = all.Count > 0 || IndexOf(field.Id, field.Name, 0) >= 0;
        value = default;
        bool success = present && field.TryParse(all, out value);
        if (!success)
        {
            value = default;
        }

        Store(new CacheEntry(field, success ? value : null, success, version));
        return success;
    }

    /// <summary>Appends a header line.</summary>
    /// <exception cref="ArgumentException">The name is not a token or the value contains CR or LF.</exception>
    /// <exception cref="InvalidOperationException">The headers are read-only.</exception>
    public void Add(string name, string value)
    {
        Insert(count, name, value);
    }

    /// <summary>Inserts a header line at <paramref name="index"/> (0 puts it first, as a new top Via).</summary>
    /// <exception cref="ArgumentException">The name is not a token or the value contains CR or LF.</exception>
    /// <exception cref="InvalidOperationException">The headers are read-only.</exception>
    public void Insert(int index, string name, string value)
    {
        ThrowIfReadOnly();
        Validate(name, value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)index, (uint)count, nameof(index));
        if (count == entries.Length)
        {
            int size = entries.Length * 2;
            Array.Resize(ref entries, size);
            Array.Resize(ref names, size);
            Array.Resize(ref values, size);
        }

        Array.Copy(entries, index, entries, index + 1, count - index);
        Array.Copy(names!, index, names!, index + 1, count - index);
        Array.Copy(values!, index, values!, index + 1, count - index);
        entries[index] = new Entry { Id = SipHeaderTable.Lookup(name), NameStart = -1, ValueStart = -1 };
        names![index] = name;
        values![index] = Trimmed(value);
        count++;
        version++;
    }

    /// <summary>Replaces every line of <paramref name="name"/> with one line holding <paramref name="value"/>, at the position of the first.</summary>
    /// <exception cref="InvalidOperationException">The headers are read-only.</exception>
    public void Set(string name, string value)
    {
        ThrowIfReadOnly();
        Validate(name, value);
        SipHeaderId id = SipHeaderTable.Lookup(name);
        int first = IndexOf(id, name, 0);
        if (first < 0)
        {
            Add(name, value);
            return;
        }

        values![first] = Trimmed(value);
        for (int i = count - 1; i > first; i--)
        {
            if (Matches(i, id, name))
            {
                RemoveAt(i);
            }
        }

        version++;
    }

    /// <summary>Formats <paramref name="value"/> with <paramref name="field"/> and sets it as the only line of that header.</summary>
    public void Set<T>(SipHeaderField<T> field, T value)
    {
        ArgumentNullException.ThrowIfNull(field);
        Set(field.Name, field.Format(value));
    }

    /// <summary>Formats <paramref name="value"/> with <paramref name="field"/> and appends it as a new line.</summary>
    public void Add<T>(SipHeaderField<T> field, T value)
    {
        ArgumentNullException.ThrowIfNull(field);
        Add(field.Name, field.Format(value));
    }

    /// <summary>Removes every line of <paramref name="name"/>. Returns whether any was removed.</summary>
    /// <exception cref="InvalidOperationException">The headers are read-only.</exception>
    public bool Remove(string name)
    {
        ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(name);
        SipHeaderId id = SipHeaderTable.Lookup(name);
        bool removed = false;
        for (int i = count - 1; i >= 0; i--)
        {
            if (Matches(i, id, name))
            {
                RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }

    /// <summary>Removes the line at <paramref name="index"/>.</summary>
    /// <exception cref="InvalidOperationException">The headers are read-only.</exception>
    public void RemoveAt(int index)
    {
        ThrowIfReadOnly();
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)count, nameof(index));
        count--;
        Array.Copy(entries, index + 1, entries, index, count - index);
        Array.Copy(names!, index + 1, names!, index, count - index);
        Array.Copy(values!, index + 1, values!, index, count - index);
        names![count] = null;
        values![count] = null;
        version++;
    }

    /// <summary>Returns a writable copy of these headers.</summary>
    public SipHeaders Clone()
    {
        var copy = new SipHeaders();
        for (int i = 0; i < count; i++)
        {
            copy.Add(GetName(i), GetValue(i));
        }

        return copy;
    }

    /// <inheritdoc />
    public IEnumerator<SipHeader> GetEnumerator()
    {
        for (int i = 0; i < count; i++)
        {
            yield return new SipHeader(GetName(i), GetValue(i));
        }
    }

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal SipHeaderId GetId(int index) => entries[index].Id;

    /// <summary>Gets the name as written.</summary>
    internal string GetName(int index)
    {
        string?[]? array = names;
        string? name = array?[index];
        if (name is not null)
        {
            return name;
        }

        Entry entry = entries[index];
        name = Encoding.Latin1.GetString(raw.Span.Slice(entry.NameStart, entry.NameLength));
        EnsureArray(ref names)[index] = name;
        return name;
    }

    /// <summary>Gets the value (UTF-8 decoded, unfolded).</summary>
    internal string GetValue(int index)
    {
        string?[]? array = values;
        string? value = array?[index];
        if (value is not null)
        {
            return value;
        }

        Entry entry = entries[index];
        ReadOnlySpan<byte> bytes = raw.Span.Slice(entry.ValueStart, entry.ValueLength);
        value = entry.Folded ? DecodeFolded(bytes) : Encoding.UTF8.GetString(bytes);
        EnsureArray(ref values)[index] = value;
        return value;
    }

    /// <summary>Gets the raw value bytes of a received header (folding included), or empty for built headers.</summary>
    internal ReadOnlySpan<byte> GetRawValue(int index)
    {
        Entry entry = entries[index];
        return entry.ValueStart < 0 ? default : raw.Span.Slice(entry.ValueStart, entry.ValueLength);
    }

    internal int IndexOf(SipHeaderId id, string name, int start)
    {
        for (int i = start; i < count; i++)
        {
            if (Matches(i, id, name))
            {
                return i;
            }
        }

        return -1;
    }

    internal IReadOnlyList<string> GetAll(SipHeaderId id, string name)
    {
        List<string>? result = null;
        bool list = SipHeaderTable.IsList(id);
        for (int i = 0; i < count; i++)
        {
            if (!Matches(i, id, name))
            {
                continue;
            }

            result ??= new List<string>(2);
            string value = GetValue(i);
            if (list)
            {
                result.AddRange(Split(value));
            }
            else
            {
                result.Add(value);
            }
        }

        return result is null ? Array.Empty<string>() : result;
    }

    /// <summary>Splits a list header line at top-level commas, trimming and dropping empty elements.</summary>
    internal static IEnumerable<string> Split(string value)
    {
        int start = 0;
        while (start <= value.Length)
        {
            int comma = SipTextScanner.IndexOfTopLevelComma(value.AsSpan(start));
            int end = comma < 0 ? value.Length : start + comma;
            ReadOnlySpan<char> element = SipTextScanner.TrimLws(value.AsSpan(start, end - start));
            if (!element.IsEmpty)
            {
                yield return element.Length == value.Length ? value : element.ToString();
            }

            if (comma < 0)
            {
                yield break;
            }

            start = end + 1;
        }
    }

    private bool Matches(int index, SipHeaderId id, string name)
    {
        Entry entry = entries[index];
        if (id != SipHeaderId.Unknown || entry.Id != SipHeaderId.Unknown)
        {
            return entry.Id == id;
        }

        string?[]? array = names;
        string? known = array?[index];
        if (known is not null)
        {
            return known.Equals(name, StringComparison.OrdinalIgnoreCase);
        }

        ReadOnlySpan<byte> rawName = raw.Span.Slice(entry.NameStart, entry.NameLength);
        if (rawName.Length != name.Length)
        {
            return false;
        }

        for (int i = 0; i < rawName.Length; i++)
        {
            char a = (char)rawName[i];
            char b = name[i];
            if (a != b && !(SipTextScanner.IsAlpha(a) && (a | 0x20) == (b | 0x20)))
            {
                return false;
            }
        }

        return true;
    }

    private string?[] EnsureArray(ref string?[]? array)
    {
        string?[]? current = Volatile.Read(ref array);
        if (current is not null)
        {
            return current;
        }

        Interlocked.CompareExchange(ref array, new string?[entries.Length], null);
        return array!;
    }

    private void Store(CacheEntry entry)
    {
        while (true)
        {
            CacheEntry[]? current = Volatile.Read(ref cache);
            CacheEntry[] next;
            if (current is null)
            {
                next = [entry];
            }
            else
            {
                next = new CacheEntry[current.Length + 1];
                int written = 0;
                foreach (CacheEntry existing in current)
                {
                    if (!ReferenceEquals(existing.Field, entry.Field) && existing.Version == version)
                    {
                        next[written++] = existing;
                    }
                }

                next[written++] = entry;
                Array.Resize(ref next, written);
            }

            if (Interlocked.CompareExchange(ref cache, next, current) == current)
            {
                return;
            }
        }
    }

    private void ThrowIfReadOnly()
    {
        if (readOnly)
        {
            throw new InvalidOperationException("The headers of a received message cannot change; use Clone() for a writable copy.");
        }
    }

    private static string Trimmed(string value)
    {
        ReadOnlySpan<char> trimmed = SipTextScanner.TrimLws(value);
        return trimmed.Length == value.Length ? value : trimmed.ToString();
    }

    private static void Validate(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        if (!SipTextScanner.IsToken(name))
        {
            throw new ArgumentException($"'{name}' is not a header name token.", nameof(name));
        }

        if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("Header values must not contain CR or LF.", nameof(value));
        }
    }

    /// <summary>Decodes a folded value: each line break and the whitespace after it become one SP (RFC 3261 section 7.3.1).</summary>
    private static string DecodeFolded(ReadOnlySpan<byte> bytes)
    {
        byte[]? rented = null;
        Span<byte> buffer = bytes.Length <= 1024 ? stackalloc byte[1024] : (rented = ArrayPool<byte>.Shared.Rent(bytes.Length));
        try
        {
            int written = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                if (b is (byte)'\r' or (byte)'\n')
                {
                    while (i + 1 < bytes.Length && bytes[i + 1] is (byte)'\r' or (byte)'\n' or (byte)' ' or (byte)'\t')
                    {
                        i++;
                    }

                    buffer[written++] = (byte)' ';
                    continue;
                }

                buffer[written++] = b;
            }

            return Encoding.UTF8.GetString(buffer[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>The position of one received header line inside the message bytes.</summary>
    internal struct Entry
    {
        public int NameStart;
        public int NameLength;
        public int ValueStart;
        public int ValueLength;
        public SipHeaderId Id;
        public bool Folded;
    }

    private sealed record CacheEntry(object Field, object? Value, bool Success, int Version);
}

/// <summary>
/// Typed descriptors for every header the stack parses. Authentication headers are described by the digest
/// package.
/// </summary>
public static class SipHeaderFields
{
    /// <summary>Gets Via: every value, top first.</summary>
    public static SipHeaderField<IReadOnlyList<SipVia>> Via { get; } = List<SipVia>(SipHeaderNames.Via, SipVia.TryParse);

    /// <summary>Gets From.</summary>
    public static SipHeaderField<SipNameAddress> From { get; } = Single<SipNameAddress>(SipHeaderNames.From, SipNameAddress.TryParse);

    /// <summary>Gets To.</summary>
    public static SipHeaderField<SipNameAddress> To { get; } = Single<SipNameAddress>(SipHeaderNames.To, SipNameAddress.TryParse);

    /// <summary>Gets Call-ID.</summary>
    public static SipHeaderField<string> CallId { get; } = Single(SipHeaderNames.CallId, static (ReadOnlySpan<char> text, [MaybeNullWhen(false)] out string value) =>
    {
        value = SipCallIdSyntax.IsValid(text) ? text.ToString() : null;
        return value is not null;
    });

    /// <summary>Gets CSeq.</summary>
    public static SipHeaderField<SipCSeq> CSeq { get; } = SingleStruct<SipCSeq>(SipHeaderNames.CSeq, SipCSeq.TryParse);

    /// <summary>Gets Max-Forwards (0-255).</summary>
    public static SipHeaderField<int> MaxForwards { get; } = SingleStruct(SipHeaderNames.MaxForwards, static (ReadOnlySpan<char> text, out int value) =>
    {
        bool ok = SipTextScanner.TryParseDecimal(text, 255, out ulong number);
        value = (int)number;
        return ok;
    });

    /// <summary>Gets Content-Length.</summary>
    public static SipHeaderField<int> ContentLength { get; } = SingleStruct(SipHeaderNames.ContentLength, static (ReadOnlySpan<char> text, out int value) =>
    {
        bool ok = SipTextScanner.TryParseDecimal(text, int.MaxValue, out ulong number);
        value = (int)number;
        return ok;
    });

    /// <summary>Gets Content-Type.</summary>
    public static SipHeaderField<SipMediaType> ContentType { get; } = Single<SipMediaType>(SipHeaderNames.ContentType, SipMediaType.TryParse);

    /// <summary>Gets Contact: every value (a REGISTER may carry the wildcard <c>*</c>).</summary>
    public static SipHeaderField<IReadOnlyList<SipContact>> Contact { get; } = List<SipContact>(SipHeaderNames.Contact, SipContact.TryParse);

    /// <summary>Gets Route.</summary>
    public static SipHeaderField<IReadOnlyList<SipNameAddress>> Route { get; } = List<SipNameAddress>(SipHeaderNames.Route, SipNameAddress.TryParse);

    /// <summary>Gets Record-Route.</summary>
    public static SipHeaderField<IReadOnlyList<SipNameAddress>> RecordRoute { get; } = List<SipNameAddress>(SipHeaderNames.RecordRoute, SipNameAddress.TryParse);

    /// <summary>Gets Path (RFC 3327).</summary>
    public static SipHeaderField<IReadOnlyList<SipNameAddress>> Path { get; } = List<SipNameAddress>(SipHeaderNames.Path, SipNameAddress.TryParse);

    /// <summary>Gets Service-Route (RFC 3608).</summary>
    public static SipHeaderField<IReadOnlyList<SipNameAddress>> ServiceRoute { get; } = List<SipNameAddress>(SipHeaderNames.ServiceRoute, SipNameAddress.TryParse);

    /// <summary>Gets Expires (delta-seconds, 32-bit).</summary>
    public static SipHeaderField<uint> Expires { get; } = SingleStruct<uint>(SipHeaderNames.Expires, ParseDeltaSeconds);

    /// <summary>Gets Min-Expires (delta-seconds, 32-bit).</summary>
    public static SipHeaderField<uint> MinExpires { get; } = SingleStruct<uint>(SipHeaderNames.MinExpires, ParseDeltaSeconds);

    /// <summary>Gets Allow: the methods.</summary>
    public static SipHeaderField<IReadOnlyList<SipMethod>> Allow { get; } = ListStruct<SipMethod>(SipHeaderNames.Allow, static (ReadOnlySpan<char> text, out SipMethod value) => SipMethod.TryParse(text, out value), static methods => string.Join(", ", methods));

    /// <summary>Gets Supported: option tags.</summary>
    public static SipHeaderField<IReadOnlyList<string>> Supported { get; } = Tokens(SipHeaderNames.Supported);

    /// <summary>Gets Require: option tags.</summary>
    public static SipHeaderField<IReadOnlyList<string>> Require { get; } = Tokens(SipHeaderNames.Require);

    /// <summary>Gets Proxy-Require: option tags.</summary>
    public static SipHeaderField<IReadOnlyList<string>> ProxyRequire { get; } = Tokens(SipHeaderNames.ProxyRequire);

    /// <summary>Gets Unsupported: option tags.</summary>
    public static SipHeaderField<IReadOnlyList<string>> Unsupported { get; } = Tokens(SipHeaderNames.Unsupported);

    /// <summary>Gets Allow-Events: event types (RFC 6665).</summary>
    public static SipHeaderField<IReadOnlyList<string>> AllowEvents { get; } = Tokens(SipHeaderNames.AllowEvents);

    /// <summary>Gets Content-Encoding: content codings.</summary>
    public static SipHeaderField<IReadOnlyList<string>> ContentEncoding { get; } = Tokens(SipHeaderNames.ContentEncoding);

    /// <summary>Gets Accept: media ranges. An Accept header with an empty value yields an empty list (no body is acceptable).</summary>
    public static SipHeaderField<IReadOnlyList<SipMediaType>> Accept { get; } = new(SipHeaderNames.Accept, static (IReadOnlyList<string> values, [MaybeNullWhen(false)] out IReadOnlyList<SipMediaType> value) =>
    {
        var result = new List<SipMediaType>(values.Count);
        foreach (string text in values)
        {
            if (!SipMediaType.TryParse(text, out SipMediaType? item))
            {
                value = null;
                return false;
            }

            result.Add(item);
        }

        value = result;
        return true;
    }, static list => string.Join(", ", list));

    /// <summary>Gets Accept-Encoding: codings with their parameters, as written.</summary>
    public static SipHeaderField<IReadOnlyList<string>> AcceptEncoding { get; } = RawList(SipHeaderNames.AcceptEncoding);

    /// <summary>Gets Accept-Language: language ranges with their parameters, as written.</summary>
    public static SipHeaderField<IReadOnlyList<string>> AcceptLanguage { get; } = RawList(SipHeaderNames.AcceptLanguage);

    /// <summary>Gets Content-Disposition.</summary>
    public static SipHeaderField<SipContentDisposition> ContentDisposition { get; } = Single<SipContentDisposition>(SipHeaderNames.ContentDisposition, SipContentDisposition.TryParse);

    /// <summary>Gets RSeq (RFC 3262).</summary>
    public static SipHeaderField<SipRSeq> RSeq { get; } = SingleStruct<SipRSeq>(SipHeaderNames.RSeq, SipRSeq.TryParse);

    /// <summary>Gets RAck (RFC 3262).</summary>
    public static SipHeaderField<SipRAck> RAck { get; } = SingleStruct<SipRAck>(SipHeaderNames.RAck, SipRAck.TryParse);

    /// <summary>Gets Session-Expires (RFC 4028; compact form <c>x</c>).</summary>
    public static SipHeaderField<SipSessionExpires> SessionExpires { get; } = Single<SipSessionExpires>(SipHeaderNames.SessionExpires, SipSessionExpires.TryParse);

    /// <summary>Gets Min-SE (RFC 4028).</summary>
    public static SipHeaderField<SipMinSE> MinSE { get; } = Single<SipMinSE>(SipHeaderNames.MinSE, SipMinSE.TryParse);

    /// <summary>Gets Retry-After.</summary>
    public static SipHeaderField<SipRetryAfter> RetryAfter { get; } = Single<SipRetryAfter>(SipHeaderNames.RetryAfter, SipRetryAfter.TryParse);

    /// <summary>Gets Reason (RFC 3326): every value.</summary>
    public static SipHeaderField<IReadOnlyList<SipReason>> Reason { get; } = List<SipReason>(SipHeaderNames.Reason, SipReason.TryParse);

    /// <summary>Gets Warning: every value.</summary>
    public static SipHeaderField<IReadOnlyList<SipWarning>> Warning { get; } = List<SipWarning>(SipHeaderNames.Warning, SipWarning.TryParse);

    /// <summary>Gets Event (RFC 6665; compact form <c>o</c>).</summary>
    public static SipHeaderField<SipEvent> Event { get; } = Single<SipEvent>(SipHeaderNames.Event, SipEvent.TryParse);

    /// <summary>Gets Subscription-State (RFC 6665).</summary>
    public static SipHeaderField<SipSubscriptionState> SubscriptionState { get; } = Single<SipSubscriptionState>(SipHeaderNames.SubscriptionState, SipSubscriptionState.TryParse);

    /// <summary>Gets Refer-To (RFC 3515; compact form <c>r</c>).</summary>
    public static SipHeaderField<SipReferTo> ReferTo { get; } = Single<SipReferTo>(SipHeaderNames.ReferTo, SipReferTo.TryParse);

    /// <summary>Gets Referred-By (RFC 3892; compact form <c>b</c>).</summary>
    public static SipHeaderField<SipNameAddress> ReferredBy { get; } = Single<SipNameAddress>(SipHeaderNames.ReferredBy, SipNameAddress.TryParse);

    /// <summary>Gets Refer-Sub (RFC 4488): <c>true</c> or <c>false</c>.</summary>
    public static SipHeaderField<bool> ReferSub { get; } = SingleStruct(SipHeaderNames.ReferSub, static (ReadOnlySpan<char> text, out bool value) =>
    {
        int semicolon = text.IndexOf(';');
        ReadOnlySpan<char> token = SipTextScanner.TrimLws(semicolon < 0 ? text : text[..semicolon]);
        value = token.Equals("true", StringComparison.OrdinalIgnoreCase);
        return value || token.Equals("false", StringComparison.OrdinalIgnoreCase);
    }, static value => value ? "true" : "false");

    /// <summary>Gets Replaces (RFC 3891).</summary>
    public static SipHeaderField<SipReplaces> Replaces { get; } = Single<SipReplaces>(SipHeaderNames.Replaces, SipReplaces.TryParse);

    /// <summary>Gets P-Asserted-Identity (RFC 3325).</summary>
    public static SipHeaderField<IReadOnlyList<SipNameAddress>> PAssertedIdentity { get; } = List<SipNameAddress>(SipHeaderNames.PAssertedIdentity, SipNameAddress.TryParse);

    /// <summary>Gets P-Preferred-Identity (RFC 3325).</summary>
    public static SipHeaderField<IReadOnlyList<SipNameAddress>> PPreferredIdentity { get; } = List<SipNameAddress>(SipHeaderNames.PPreferredIdentity, SipNameAddress.TryParse);

    /// <summary>Gets Privacy (RFC 3323).</summary>
    public static SipHeaderField<SipPrivacy> Privacy { get; } = Single<SipPrivacy>(SipHeaderNames.Privacy, SipPrivacy.TryParse);

    /// <summary>Gets Remote-Party-ID.</summary>
    public static SipHeaderField<IReadOnlyList<SipRemotePartyId>> RemotePartyId { get; } = List<SipRemotePartyId>(SipHeaderNames.RemotePartyId, SipRemotePartyId.TryParse);

    /// <summary>Gets Diversion (RFC 5806).</summary>
    public static SipHeaderField<IReadOnlyList<SipDiversion>> Diversion { get; } = List<SipDiversion>(SipHeaderNames.Diversion, SipDiversion.TryParse);

    /// <summary>Gets User-Agent, as written.</summary>
    public static SipHeaderField<string> UserAgent { get; } = Text(SipHeaderNames.UserAgent);

    /// <summary>Gets Server, as written.</summary>
    public static SipHeaderField<string> Server { get; } = Text(SipHeaderNames.Server);

    /// <summary>Gets Timestamp.</summary>
    public static SipHeaderField<SipTimestamp> Timestamp { get; } = Single<SipTimestamp>(SipHeaderNames.Timestamp, SipTimestamp.TryParse);

    /// <summary>Gets Date (RFC 1123 form, GMT only, RFC 3261 section 20.17; RFC 4475 section 3.1.2.12).</summary>
    public static SipHeaderField<DateTimeOffset> Date { get; } = SingleStruct<DateTimeOffset>(SipHeaderNames.Date, SipDateSyntax.TryParse, static value => value.UtcDateTime.ToString("r", System.Globalization.CultureInfo.InvariantCulture));

    private delegate bool SpanParser<T>(ReadOnlySpan<char> text, [MaybeNullWhen(false)] out T value);

    private delegate bool SpanStructParser<T>(ReadOnlySpan<char> text, out T value)
        where T : struct;

    private static bool ParseDeltaSeconds(ReadOnlySpan<char> text, out uint value) => SipTextScanner.TryParseUInt32(SipTextScanner.TrimLws(text), out value);

    private static SipHeaderField<T> Single<T>(string name, SpanParser<T> parse)
        where T : class =>
        new(name, (IReadOnlyList<string> values, [MaybeNullWhen(false)] out T value) =>
        {
            if (values.Count != 1)
            {
                value = null;
                return false;
            }

            return parse(values[0], out value);
        });

    private static SipHeaderField<T> SingleStruct<T>(string name, SpanStructParser<T> parse, Func<T, string>? format = null)
        where T : struct =>
        new(name, (IReadOnlyList<string> values, out T value) =>
        {
            if (values.Count != 1)
            {
                value = default;
                return false;
            }

            return parse(values[0], out value);
        }, format);

    private static SipHeaderField<IReadOnlyList<T>> List<T>(string name, SpanParser<T> parse)
        where T : class =>
        new(name, (IReadOnlyList<string> values, [MaybeNullWhen(false)] out IReadOnlyList<T> value) =>
        {
            var result = new List<T>(values.Count);
            foreach (string text in values)
            {
                if (!parse(text, out T? item))
                {
                    value = null;
                    return false;
                }

                result.Add(item);
            }

            value = result;
            return true;
        }, static list => string.Join(", ", list));

    private static SipHeaderField<IReadOnlyList<T>> ListStruct<T>(string name, SpanStructParser<T> parse, Func<IReadOnlyList<T>, string> format)
        where T : struct =>
        new(name, (IReadOnlyList<string> values, [MaybeNullWhen(false)] out IReadOnlyList<T> value) =>
        {
            var result = new List<T>(values.Count);
            foreach (string text in values)
            {
                if (!parse(SipTextScanner.TrimLws(text), out T item))
                {
                    value = null;
                    return false;
                }

                result.Add(item);
            }

            value = result;
            return true;
        }, format);

    private static SipHeaderField<IReadOnlyList<string>> Tokens(string name) =>
        new(name, static (IReadOnlyList<string> values, [MaybeNullWhen(false)] out IReadOnlyList<string> value) =>
        {
            foreach (string text in values)
            {
                if (!SipTextScanner.IsToken(text))
                {
                    value = null;
                    return false;
                }
            }

            value = values;
            return true;
        }, static list => string.Join(", ", list));

    private static SipHeaderField<IReadOnlyList<string>> RawList(string name) =>
        new(name, static (IReadOnlyList<string> values, [MaybeNullWhen(false)] out IReadOnlyList<string> value) =>
        {
            value = values;
            return true;
        }, static list => string.Join(", ", list));

    private static SipHeaderField<string> Text(string name) =>
        new(name, static (IReadOnlyList<string> values, [MaybeNullWhen(false)] out string value) =>
        {
            value = values.Count == 1 ? values[0] : null;
            return value is not null;
        });
}

/// <summary>SIP-date parsing (RFC 3261 section 25.1: rfc1123-date, GMT only).</summary>
internal static class SipDateSyntax
{
    private static readonly string[] Formats = ["ddd, dd MMM yyyy HH:mm:ss 'GMT'", "ddd, d MMM yyyy HH:mm:ss 'GMT'"];

    /// <summary>Parses a SIP-date; any zone other than GMT fails.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out DateTimeOffset value) =>
        DateTimeOffset.TryParseExact(
            SipTextScanner.TrimLws(text),
            Formats,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out value);
}
