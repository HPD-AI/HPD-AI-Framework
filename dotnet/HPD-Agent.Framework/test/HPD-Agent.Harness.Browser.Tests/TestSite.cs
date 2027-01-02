using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Sites of these tests. Their names go through the filter of the sandbox to the proxy of this machine, which here is the sites themselves. Only one at a time: <see cref="Alone"/>.</summary>
internal sealed class TestSite : IAsyncDisposable
{
    /// <param name="Cookies">What the browser sent of them.</param>
    public sealed record Asked(string Method, Uri At, string Cookies, string Body);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string? _before = System.Environment.GetEnvironmentVariable("HTTP_PROXY");
    private readonly Func<Asked, (string Headers, string Body)> _answer;

    /// <param name="answer">Lines of the head beside the usual ones, each with its end, and the body.</param>
    public TestSite(Func<Asked, (string Headers, string Body)> answer)
    {
        _answer = answer;
        _listener.Start();
        System.Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
        _ = ServeAsync();
    }

    private async Task ServeAsync()
    {
        try { while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync()); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var head = new StringBuilder();
            for (var one = new byte[1]; !head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal); head.Append((char)one[0])) if (await stream.ReadAsync(one) == 0) return;
            var lines = head.ToString().Split("\r\n");
            string Header(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)) is { } line ? line[(name.Length + 1)..].Trim() : "";
            var body = new byte[int.TryParse(Header("Content-Length"), out var length) ? length : 0];
            await stream.ReadExactlyAsync(body);
            var (headers, text) = _answer(new(lines[0].Split(' ')[0], new(lines[0].Split(' ')[1]), Header("Cookie"), Encoding.UTF8.GetString(body)));
            var bytes = Encoding.UTF8.GetBytes(text);
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {(headers.StartsWith("Location:", StringComparison.Ordinal) ? "303 See Other" : "200 OK")}\r\n{(headers.Contains("Content-Type:") ? "" : "Content-Type: text/html; charset=utf-8\r\n")}{headers}Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(bytes);
        }
        catch (IOException) { }
    }

    public ValueTask DisposeAsync()
    {
        System.Environment.SetEnvironmentVariable("HTTP_PROXY", _before);
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}
