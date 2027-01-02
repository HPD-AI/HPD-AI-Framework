using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>Something that is sent with a request.</summary>
/// <param name="Name">As the page calls it; in JSON the way to it, e.g. <c>items[0].count</c>.</param>
/// <param name="Value">Null for a file.</param>
/// <param name="File">The name of a file.</param>
/// <param name="Size">Of a file, in bytes; null when the browser does not say it.</param>
internal sealed record SentField(string Name, string? Value, string? File = null, long? Size = null);

/// <summary>What the browser is about to send, as a person is shown it.</summary>
internal sealed record HeldSending
{
    public required string Method { get; init; }

    /// <summary>The host, with its port when it is not the usual one.</summary>
    public required string Site { get; init; }

    /// <summary>Without what is after the question mark, where pages put names and keys.</summary>
    public required string Address { get; init; }

    /// <summary>What is to be done, where many things go to one address: the action or operation the page names. It tells them apart.</summary>
    public string? Operation { get; init; }

    /// <summary>The first of them. Long values are cut, and secret ones are <c>(secret)</c>.</summary>
    public required IReadOnlyList<SentField> Fields { get; init; }

    /// <summary>How many fields there are; null when what is sent cannot be read.</summary>
    public int? FieldCount { get; init; }

    /// <summary>Whether a page is opened with it, as by a form.</summary>
    public bool OpensPage { get; init; }

    /// <summary>The frame it is from, and the address of what is in it, when that is known.</summary>
    public string? Frame { get; init; }
    public string? FrameAddress { get; init; }
}

/// <param name="Words">What the person said with it.</param>
internal sealed record SendingAnswer(bool Allowed, string? Words = null);

/// <summary>A request that is not one for reading, as the browser tells of it.</summary>
internal sealed partial class SentRequest
{
    private const int MostShown = 50, MostFields = 2000, LongestShown = 200;
    public const string Secret = "(secret)";

    /// <summary>What lets it go or refuses it, and what the events of its end call it. They differ on CDP.</summary>
    public required string Id { get; init; }
    public required string NetworkId { get; init; }
    public required string Method { get; init; }
    public required Uri Address { get; init; }
    public required IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; }
    public string? Frame { get; init; }
    public bool OpensPage { get; init; }

    /// <summary>Null while it has to be read.</summary>
    public byte[]? Body { get; set; }

    /// <summary>GET, HEAD and OPTIONS change nothing by their definition; the last is the browser's own question before a request to another site.</summary>
    public static bool OnlyReads(JsonElement said) => said.GetProperty("request").GetProperty("method").GetString() is "GET" or "HEAD" or "OPTIONS";

    public static SentRequest? Of(JsonElement said)
    {
        var request = said.GetProperty("request");
        string? Text(JsonElement of, string name) => of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (!Uri.TryCreate(Text(request, "url"), UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")) return null;
        var cdp = Text(said, "requestId");
        var id = cdp ?? Text(request, "request")!;
        return new()
        {
            Id = id,
            NetworkId = Text(said, "networkId") ?? id,
            Method = Text(request, "method")!,
            Address = address,
            Frame = Text(said, "frameId") ?? Text(said, "context"),
            OpensPage = (Text(said, "resourceType") ?? Text(said, "type")) == "Document" || Text(said, "navigation") is not null,
            Headers = [.. Pairs(request)],
            Body = cdp is null ? null : Given(request),
        };

        // CDP has an object of them, BiDi a list.
        static IEnumerable<KeyValuePair<string, string>> Pairs(JsonElement request)
        {
            if (!request.TryGetProperty("headers", out var headers)) yield break;
            if (headers.ValueKind == JsonValueKind.Object) foreach (var h in headers.EnumerateObject()) yield return new(h.Name, h.Value.ToString());
            else if (headers.ValueKind == JsonValueKind.Array) foreach (var h in headers.EnumerateArray()) yield return new(h.GetProperty("name").GetString()!, Encoding.UTF8.GetString(Bytes(h.GetProperty("value")) ?? []));
        }

        static byte[]? Given(JsonElement request)
        {
            // The entries are exact; the text has lost what is not text.
            if (request.TryGetProperty("postDataEntries", out var entries) && entries.ValueKind == JsonValueKind.Array && entries.EnumerateArray().Any(static e => e.TryGetProperty("bytes", out _)))
                return [.. entries.EnumerateArray().SelectMany(static e => e.TryGetProperty("bytes", out var bytes) ? bytes.GetBytesFromBase64() : [])];
            if (request.TryGetProperty("postData", out var text)) return Encoding.UTF8.GetBytes(text.GetString()!);
            return request.TryGetProperty("hasPostData", out var has) && has.ValueKind == JsonValueKind.True ? null : [];
        }
    }

    /// <summary>A value of BiDi: a text, or bytes as base64.</summary>
    public static byte[]? Bytes(JsonElement value) =>
        value.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? value.GetProperty("type").ValueEquals("base64") ? v.GetBytesFromBase64() : Encoding.UTF8.GetBytes(v.GetString()!) : null;

    private (IReadOnlyList<SentField> Fields, bool Read)? _fields;

    /// <summary>What is in it. When that cannot be told, the second is false, and the first may have what there is as text.</summary>
    private (IReadOnlyList<SentField> Fields, bool Read) Fields => _fields ??= Body is null ? ([], false) : Parse(Body, Header("content-type") ?? "");

    private string? Header(string name) => Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>
    /// The address with (id) for each part that is a random one. Many pages send each of their log entries to an address of its own. Only of a POST: what changes or deletes one thing is about that one.
    /// </summary>
    public static string Like(string method, string address) => method == "POST" ? RandomId().Replace(address, "/(id)") : address;

    [GeneratedRegex(@"/[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}(?=/|$)")] private static partial Regex RandomId();

    private string Place => $"{Address.Scheme}://{Address.Authority}{Address.AbsolutePath}";

    /// <summary>
    /// What makes two of them the same: method, address, the names in both parts, and what the page says is to be done. Null when it cannot be read: then it is like no other.
    /// </summary>
    public string? Shape
    {
        get
        {
            if (!Fields.Read) return null;
            IEnumerable<string> Names(IEnumerable<SentField> of) => of.Select(static f => Index().Replace(f.Name, "[]") + (f.File is null ? "" : " (file)")).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            var all = string.Join('\n', [Method, Like(Method, Place), "?", .. Names(Query), "=", .. Names(Fields.Fields), "!", Operation]);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(all)));
        }
    }

    private IReadOnlyList<SentField> Query => Form(Address.Query.TrimStart('?'));

    // An application often has one address for all it does, and names the thing in a field or a header. Only the names of fields would make reading and buying the same there.
    private string? Operation
    {
        get
        {
            var named = Query.Concat(Fields.Fields).Where(static f => f.Value is { Length: > 0 } && OperationField().IsMatch(f.Name) && !(f.Name.EndsWith("query", StringComparison.OrdinalIgnoreCase) && !Operations().IsMatch(f.Value)))
                .Select(static f => (Name: Index().Replace(f.Name, "[]"), Value: Spaces().Replace(f.Value!, " ").Trim()))
                .Concat(Headers.Where(static h => OperationHeader().IsMatch(h.Key)).Select(static h => (Name: h.Key.ToLowerInvariant(), h.Value)))
                .Select(static o => $"{o.Name}={(o.Value.Length <= LongestShown ? o.Value : $"{o.Value[..LongestShown]}… {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(o.Value)))[..16]}")}")
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return named.Length == 0 ? null : string.Join("; ", named);
        }
    }

    public HeldSending Shown(Func<SentField, bool>? secret, string? frameAddress)
    {
        var (fields, read) = Fields;
        return new()
        {
            Method = Method, Site = Address.Authority, Address = Place, Operation = Operation, OpensPage = OpensPage, Frame = Frame, FrameAddress = frameAddress, FieldCount = read ? fields.Count : null,
            Fields = [.. fields.Take(MostShown).Select(f => f.Value is null ? f : SecretName().IsMatch(f.Name) || secret?.Invoke(f) == true ? f with { Value = Secret } : f.Value.Length > LongestShown ? f with { Value = f.Value[..LongestShown] + "…" } : f)],
        };
    }

    // ------------------------------------------------------------------ forms, JSON, and both with files

    private static (IReadOnlyList<SentField>, bool) Parse(byte[] body, string type)
    {
        if (body.Length == 0) return ([], true);
        if (type.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase)) return Multipart(body, type) is { } parts ? (parts, true) : ([], false);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(body); }
        catch (DecoderFallbackException) { return ([], false); }

        // Many pages send JSON and forms as plain text, so it is the text that says what it is.
        if (text.AsSpan().TrimStart() is ['{' or '[', ..])
            try
            {
                using var json = JsonDocument.Parse(text);
                var all = new List<SentField>();
                return Flat(json.RootElement, "", all) ? (all, true) : ([], false);
            }
            catch (JsonException) { }
        if (type.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) || LikeForm().IsMatch(text)) return Form(text) is { Count: <= MostFields } form ? (form, true) : ([], false);
        return ([new("text", text)], false);
    }

    private static List<SentField> Form(string text) =>
        [.. text.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(static pair => pair.Split('=', 2)).Select(static pair => new SentField(Plain(pair[0]), pair.Length > 1 ? Plain(pair[1]) : ""))];

    private static string Plain(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));

    private static bool Flat(JsonElement e, string name, List<SentField> into)
    {
        if (into.Count >= MostFields) return false;
        switch (e.ValueKind)
        {
            case JsonValueKind.Object when e.EnumerateObject().Any():
                foreach (var p in e.EnumerateObject())
                    if (!Flat(p.Value, name.Length == 0 ? p.Name : $"{name}.{p.Name}", into)) return false;
                return true;
            case JsonValueKind.Array when e.GetArrayLength() > 0:
                var i = 0;
                foreach (var item in e.EnumerateArray())
                    if (!Flat(item, $"{name}[{i++}]", into)) return false;
                return true;
            default:
                into.Add(new(name, e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText()));
                return true;
        }
    }

    private static List<SentField>? Multipart(byte[] body, string type)
    {
        if (Boundary().Match(type) is not { Success: true } found) return null;
        var between = Encoding.Latin1.GetBytes("--" + found.Groups[1].Value);
        var all = new List<SentField>();
        for (var at = body.AsSpan().IndexOf(between); at >= 0;)
        {
            var from = at + between.Length;
            var length = body.AsSpan(from).IndexOf(between);
            if (length < 0) return all;                 // what follows the last one
            var part = body.AsSpan(from, length);
            var end = part.IndexOf("\r\n\r\n"u8);
            if (end < 0 || all.Count >= MostFields) return null;
            var head = Encoding.UTF8.GetString(part[..end]);
            var content = part[(end + 4)..];
            if (content.EndsWith("\r\n"u8)) content = content[..^2];
            if (PartName().Match(head) is not { Success: true } name) return null;
            // Chrome leaves out what is in a file on a disk, and nothing of it is said here either.
            all.Add(PartFile().Match(head) is { Success: true } file ? new(Quoted(name), null, Quoted(file), content.Length == 0 ? null : content.Length) : new(Quoted(name), Encoding.UTF8.GetString(content)));
            at = from + length;
        }

        return null;

        static string Quoted(System.Text.RegularExpressions.Match m) => m.Groups[1].Value.Replace("%22", "\"", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\[\d+\]")] private static partial Regex Index();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"(?:^|[.\[\]])[$_]?(?:operation(?:_?name|_?id)?|op|action|method|cmd|command|intent|mutation|query|doc(?:ument)?_?id|sha256hash)\]?$", RegexOptions.IgnoreCase)] private static partial Regex OperationField();
    [GeneratedRegex(@"^\s*(?:#.*\s+)*(?:query|mutation|subscription|fragment|\{)", RegexOptions.IgnoreCase)] private static partial Regex Operations();
    [GeneratedRegex(@"^(?!sec-|access-control-).*(?:action|operation|method-override|target)(?:-name|-id)?$", RegexOptions.IgnoreCase)] private static partial Regex OperationHeader();
    [GeneratedRegex(@"passw|passphrase|passcode|pwd|secret|token|cvv|cvc|credential|api_?key|card_?num|iban|(?:^|[.\]_])(?:pin|pass|csc|otp|totp)$", RegexOptions.IgnoreCase)] private static partial Regex SecretName();
    [GeneratedRegex(@"^[^=&\s<>{}]{1,100}=[^&\r\n]*(?:&[^=&\s<>{}]{1,100}=[^&\r\n]*)*$")] private static partial Regex LikeForm();
    [GeneratedRegex("boundary=\"?([^\";,]+)", RegexOptions.IgnoreCase)] private static partial Regex Boundary();
    [GeneratedRegex("[; ]name=\"([^\"]*)\"", RegexOptions.IgnoreCase)] private static partial Regex PartName();
    [GeneratedRegex("filename=\"([^\"]*)\"", RegexOptions.IgnoreCase)] private static partial Regex PartFile();
}
