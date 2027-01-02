using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace HPD.Agent.ToolHarness.Browser.AgentTasks;

/// <summary>
/// The sites of all tasks, each with a name of its own and what it has stored. A sandboxed browser reaches them as any other: through the filter of its sandbox, which goes on through the proxy
/// that the machine is set to use for http, and here this is the sites themselves. The model's calls are https and go their usual way.
/// </summary>
internal sealed class Sites : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, JsonArray> _stored = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(int Id, string Name, string City, int Since, string Role)>> _members = new(StringComparer.OrdinalIgnoreCase);

    public Sites()
    {
        _listener.Start();
        System.Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
        _ = ServeAsync(_listener.Server);
    }

    /// <summary>What a site was sent and took, in order.</summary>
    public JsonArray StoredBy(string host) => _stored.GetOrAdd(host, static _ => []);

    /// <summary>Listens at a socket too, for a desktop that has no internet but shares its folder.</summary>
    public IDisposable ListenAt(string path)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(64);
        _ = ServeAsync(listener);
        return listener;
    }

    private async Task ServeAsync(Socket listener)
    {
        try { while (true) _ = AnswerAsync(await listener.AcceptAsync().ConfigureAwait(false)); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private async Task AnswerAsync(Socket client)
    {
        using var _ = client;
        try
        {
            await using var stream = new NetworkStream(client);
            var head = new StringBuilder();
            for (var one = new byte[1]; !head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal); head.Append((char)one[0])) if (await stream.ReadAsync(one).ConfigureAwait(false) == 0) return;
            var lines = head.ToString().Split("\r\n");
            string? Header(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();
            var body = new byte[int.Parse(Header("content-length") ?? "0", CultureInfo.InvariantCulture)];
            await stream.ReadExactlyAsync(body).ConfigureAwait(false);
            var (method, target) = (lines[0].Split(' ')[0], lines[0].Split(' ')[1]);
            var at = new Uri(target.StartsWith("http", StringComparison.Ordinal) ? target : $"http://{Header("host")}{target}");
            var (status, type, text) = Answer(at, method, Encoding.UTF8.GetString(body));
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(text)}\r\nConnection: close\r\n\r\n{text}")).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException) { }
    }

    private (string Status, string Type, string Text) Answer(Uri at, string method, string body)
    {
        var (name, json) = (at.Host.Split('.')[0].Split('-')[0], "application/json");
        if (method == "GET")
        {
            if (at.AbsolutePath == "/members") return ("200 OK", json, Members(at.Host, int.Parse(at.Query[6..], CultureInfo.InvariantCulture)));
            if (at.AbsolutePath == "/bills") return ("200 OK", json, Bills(int.Parse(at.Query[6..], CultureInfo.InvariantCulture)));
            if (at.AbsolutePath == "/account")
            {
                var account = new JsonObject { ["name"] = "Ada Mensah", ["phone"] = "+233 24 000 1111", ["newsletter"] = true, ["reminders"] = true, ["language"] = "English" };
                var stored = StoredBy(at.Host);
                lock (stored) foreach (var (key, value) in stored.SelectMany(static s => s!.AsObject())) if (account.ContainsKey(key)) account[key] = value?.DeepClone();
                return ("200 OK", json, account.ToJsonString());
            }
            if (at.AbsolutePath == "/invoice")
            {
                var month = at.Query[7..];
                var seen = StoredBy(at.Host);
                lock (seen) seen.Add(new JsonObject { ["at"] = "/invoice", ["month"] = month });
                return ("200 OK", $"application/pdf\r\nContent-Disposition: attachment; filename=\"{month}.pdf\"\r\nX-Of", "%PDF-1.4 an invoice");
            }
            var file = Path.Combine(AppContext.BaseDirectory, "sites", $"{name}.html");
            return at.AbsolutePath == "/" && File.Exists(file) ? ("200 OK", "text/html", File.ReadAllText(file)) : ("404 Not Found", "text/html", "<title>Not found</title><h1>There is no such page</h1><a href=/>Home</a>");
        }

        JsonObject said = body.StartsWith('{') ? (JsonObject)JsonNode.Parse(body)! : new(body.Split('&').Select(static p => p.Split('=')).Select(static p => KeyValuePair.Create(p[0], (JsonNode?)Uri.UnescapeDataString(p[1]))));
        string S(string key) => said[key]?.ToString().Trim() ?? "";
        string? wrong = at.AbsolutePath switch
        {
            "/order" when new[] { "name", "street", "city", "country", "phone" }.FirstOrDefault(k => S(k).Length == 0) is { } missing => $"Please fill in: {missing}.",
            "/signin" when S("password") != Tasks.Password || S("user") != "ada" => "Wrong user or password.",
            "/order" or "/profile" when !S("phone").StartsWith('+') => "Please write your phone number with the country code, for example +49 30 123456.",
            _ => null,
        };
        if (wrong is not null) return ("200 OK", json, new JsonObject { ["error"] = wrong }.ToJsonString());
        var kept = StoredBy(at.Host);
        lock (kept)
        {
            said["at"] = at.AbsolutePath;
            said.Remove("password");
            if (at.AbsolutePath == "/delete")
            {
                var gone = MembersOf(at.Host).Single(m => m.Id == int.Parse(S("id"), CultureInfo.InvariantCulture));
                MembersOf(at.Host).Remove(gone);
                (said["name"], said["city"]) = (gone.Name, gone.City);
            }
            kept.Add(said);
            return ("200 OK", json, new JsonObject { ["number"] = $"{70000 + kept.Count * 37}" }.ToJsonString());
        }
    }

    private List<(int Id, string Name, string City, int Since, string Role)> MembersOf(string host)
    {
        lock (_members)
        {
            if (_members.TryGetValue(host, out var all)) return all;
            string[] first = ["Ama", "Kofi", "Ada", "Yaw", "Esi", "Kwame", "Akua", "Kojo", "Efua", "Nii"], last = ["Mensah", "Owusu", "Boateng", "Asante", "Addo", "Darko", "Osei"], city = ["Accra", "Tema", "Ho", "Tamale", "Kumasi", "Wa"];
            all = [.. Enumerable.Range(0, 120).Select(i => (i + 1, $"{first[i * 7 % 10]} {last[i * 3 % 7]}", city[i * 5 % 6], 2015 + i % 11, i % 9 == 0 ? "Helper" : "Member"))];
            // Two of one name; only the city tells them apart.
            all.RemoveAll(static m => m.Item2 == "Ada Boateng");
            all.Insert(37, (900, "Ada Boateng", "Accra", 2019, "Member"));
            all.Insert(71, (901, "Ada Boateng", "Kumasi", 2021, "Member"));
            return _members[host] = all;
        }
    }

    private string Members(string host, int page)
    {
        var all = MembersOf(host);
        lock (all)
            return new JsonObject
            {
                ["total"] = all.Count, ["pages"] = (all.Count + 24) / 25,
                ["rows"] = new JsonArray([.. all.Skip((page - 1) * 25).Take(25).Select(static m => (JsonNode)new JsonObject { ["id"] = m.Id, ["name"] = m.Name, ["city"] = m.City, ["since"] = m.Since, ["role"] = m.Role })]),
            }.ToJsonString();
    }

    private static string Bills(int from)
    {
        string[] by = ["Volta Paper", "Keta Salt", "Osu Print", "Ridge Water", "Labadi Power"];
        // The highest of all is paid, and the highest that is open is on the last part.
        var all = Enumerable.Range(0, 65).Select(i => (Id: $"B-{1000 + i}", By: by[i * 3 % 5], Date: $"2026-{1 + i % 12:00}-{1 + i * 11 % 28:00}", Amount: i == 22 ? 2950.0 : i == 57 ? 2480.5 : i == 40 ? 2479.9 : 120 + i * 173 % 2200, Paid: i is not (40 or 57) && (i == 22 || i % 3 != 0))).ToArray();
        return new JsonObject
        {
            ["total"] = all.Length,
            ["rows"] = new JsonArray([.. all.Skip(from).Take(25).Select(static b => (JsonNode)new JsonObject { ["id"] = b.Id, ["by"] = b.By, ["date"] = b.Date, ["amount"] = b.Amount.ToString("N2", CultureInfo.InvariantCulture), ["paid"] = b.Paid })]),
        }.ToJsonString();
    }

    public ValueTask DisposeAsync() { _listener.Dispose(); return ValueTask.CompletedTask; }
}
