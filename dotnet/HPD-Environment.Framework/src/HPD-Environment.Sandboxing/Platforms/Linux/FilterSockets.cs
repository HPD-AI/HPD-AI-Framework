using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>
/// The internet filter's proxies as Unix sockets. A sandbox has no network at all; these are bound into it, and
/// <c>hpd-sandbox-init</c> offers them to its command as ports on 127.0.0.1.
/// </summary>
internal sealed class FilterSockets : IAsyncDisposable
{
    public const int HttpPort = 3128;
    public const int SocksPort = 1080;

    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-net-").FullName;
    private readonly CancellationTokenSource _closing = new();
    private readonly ConcurrentDictionary<Task, byte> _connections = [];
    private readonly List<Socket> _listeners = [];
    private readonly List<Task> _accepting = [];
    private readonly ILogger? _logger;

    public FilterSockets(int httpProxyPort, int socksProxyPort, ILogger? logger)
    {
        _logger = logger;
        try
        {
            Listen(HttpSocket, httpProxyPort);
            Listen(SocksSocket, socksProxyPort);
        }
        catch
        {
            foreach (var listener in _listeners)
                listener.Dispose();
            Directory.Delete(_directory, recursive: true);
            throw;
        }
    }

    public string HttpSocket => Path.Combine(_directory, "http");

    public string SocksSocket => Path.Combine(_directory, "socks");

    /// <summary>What tells a command in the sandbox to use them. By address: "localhost" can also be ::1, where nothing listens.</summary>
    public static IReadOnlyDictionary<string, string> Environment { get; } = CreateEnvironment();

    private static Dictionary<string, string> CreateEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal) { ["SANDBOX_RUNTIME"] = "1" };
        foreach (var (name, value) in new[]
        {
            ("NO_PROXY", "localhost,127.0.0.1,::1,*.local,.local,169.254.0.0/16,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"),
            ("HTTP_PROXY", $"http://127.0.0.1:{HttpPort}"),
            ("HTTPS_PROXY", $"http://127.0.0.1:{HttpPort}"),
            ("ALL_PROXY", $"socks5h://127.0.0.1:{SocksPort}"),
        })
        {
            environment[name] = value;
            environment[name.ToLowerInvariant()] = value;
        }

        return environment;
    }

    private void Listen(string path, int proxyPort)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listeners.Add(listener);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(128);
        _accepting.Add(AcceptAsync(listener, proxyPort));
    }

    private async Task AcceptAsync(Socket listener, int proxyPort)
    {
        while (!_closing.IsCancellationRequested)
        {
            Socket client;
            try { client = await listener.AcceptAsync(_closing.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException error)
            {
                _logger?.LogWarning(error, "A connection to the internet filter was not accepted");
                await Task.Delay(50).ConfigureAwait(false);
                continue;
            }

            var connection = CarryAsync(client, proxyPort);
            _connections[connection] = 0;
            _ = connection.ContinueWith(done => _connections.TryRemove(done, out _), TaskScheduler.Default);
        }
    }

    private async Task CarryAsync(Socket client, int proxyPort)
    {
        using (client)
        using (var proxy = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true })
        {
            try
            {
                await proxy.ConnectAsync(IPAddress.Loopback, proxyPort, _closing.Token).ConfigureAwait(false);
                await Task.WhenAll(CopyAsync(client, proxy), CopyAsync(proxy, client)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // One end is gone; closing both tells the other.
            }
        }

        async Task CopyAsync(Socket from, Socket to)
        {
            byte[] buffer = new byte[32 * 1024];
            try
            {
                int read;
                while ((read = await from.ReceiveAsync(buffer, _closing.Token).ConfigureAwait(false)) > 0)
                {
                    for (int sent = 0; sent < read;)
                        sent += await to.SendAsync(buffer.AsMemory(sent, read - sent), _closing.Token).ConfigureAwait(false);
                }

                to.Shutdown(SocketShutdown.Send);
            }
            catch
            {
                from.Dispose();
                to.Dispose();
                throw;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closing.IsCancellationRequested)
            return;
        await _closing.CancelAsync().ConfigureAwait(false);
        foreach (var listener in _listeners)
            listener.Dispose();
        await Task.WhenAll(_accepting).ConfigureAwait(false);
        await Task.WhenAll(_connections.Keys).ConfigureAwait(false);
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException error) { _logger?.LogWarning(error, "The sockets of the internet filter were not deleted"); }
    }
}
