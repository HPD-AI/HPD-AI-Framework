using System.Collections.Concurrent;
using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// How calls that make an app do something travel. A GTK 3 button's handler may run a modal dialog before it returns
/// (<c>gtk_dialog_run</c>), and the app then answers nothing more on the connection the press came by: on the shared
/// accessibility bus the whole app goes silent, dialog included, until a person closes it. The app's bridge also listens
/// on an address of its own (<c>Application.GetApplicationBusAddress</c>), and connections do not block each other: each
/// such call gets a connection of its own, and the bus stays free to read the dialog and answer it.
/// <para>
/// That connection stays open after the call. The bridge answers before it runs the handler, so an answer does not say
/// that the handler has returned, and while it has not, anything arriving on the connection, its closing too, waits for
/// it: at the next key the bridge serves all its connections before it goes on, and the app waits for itself for good.
/// </para>
/// </summary>
internal sealed partial class AtspiBackend
{
    /// <summary>How long the app's own address may take to accept a connection before the bus is used.</summary>
    private static readonly TimeSpan DirectConnect = TimeSpan.FromMilliseconds(500);

    /// <summary>Each app's own address by its bus name; null when it has none (Qt) or it cannot be reached (another container).</summary>
    private readonly ConcurrentDictionary<string, string?> _directAddresses = new(StringComparer.Ordinal);

    /// <summary>Runs a call that acts on the app over its own connection, or over the bus when the app offers none.</summary>
    /// <param name="call">The call, on a connection and with the destination that fits it (none on a direct one).</param>
    private async Task<Evidence<T>> ActuateAsync<T>(string bus, Func<DBusConnection, string, Task<T>> call, Deadline d, CancellationToken ct)
    {
        var direct = await DirectAsync(bus, d, ct).ConfigureAwait(false);
        if (direct is null) return await AtspiCall.Run(() => call(_a11y, bus), d, ct).ConfigureAwait(false);
        try { return await AtspiCall.Run(() => call(direct, null!), d, ct).ConfigureAwait(false); }
        finally { await KeepAsync(bus, direct, d).ConfigureAwait(false); }
    }

    /// <summary>How many used connections an app keeps before those it is surely done with are closed.</summary>
    private const int KeptConnections = 32;

    /// <summary>The connections actions went by, by the app's bus name.</summary>
    private readonly ConcurrentDictionary<string, List<DBusConnection>> _kept = new(StringComparer.Ordinal);

    /// <summary>Keeps a used connection open, and closes the earlier ones when there are many and no dialog holds a handler.</summary>
    private async Task KeepAsync(string bus, DBusConnection used, Deadline d)
    {
        var kept = _kept.GetOrAdd(bus, _ => []);
        // The app's end closes its side: then nothing is left to keep.
        _ = used.DisconnectedAsync().ContinueWith(_ =>
        {
            used.Dispose();
            lock (kept) kept.Remove(used);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        lock (kept)
        {
            kept.Add(used);
            if (kept.Count <= KeptConnections) return;
        }
        // A dialog that is not known to be gone may still be running inside the handler of any of them.
        if (await ModalAsync(bus, d, CancellationToken.None).ConfigureAwait(false) is not { Count: 0 }) return;
        List<DBusConnection> done;
        lock (kept)
        {
            // The newest may have opened a dialog that does not show yet.
            done = kept.Count > 1 ? kept.GetRange(0, kept.Count - 1) : [];
            kept.RemoveRange(0, done.Count);
        }
        foreach (var c in done) c.Dispose();
    }

    private async Task<DBusConnection?> DirectAsync(string bus, Deadline d, CancellationToken ct)
    {
        if (!_directAddresses.TryGetValue(bus, out var address))
        {
            var read = await AtspiCall.Run(new Application(_a11y, bus, RootPath).GetApplicationBusAddressAsync, d, ct).ConfigureAwait(false);
            if (read.IsUnknown) return null; // asked again next time
            _directAddresses[bus] = address = read is { IsKnown: true, Value.Length: > 0 } ? read.Value : null;
        }
        if (address is null) return null;
        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(d.Remaining < DirectConnect ? d.Remaining : DirectConnect, ct).ConfigureAwait(false);
            // LibreOffice advertises an address its main loop never serves: a harmless read has to be answered
            // before anything that acts is sent this way, so an action is never lost here and never sent twice.
            _ = await new Accessible(connection, null!, RootPath).GetRoleAsync().WaitAsync(d.Remaining < DirectConnect ? d.Remaining : DirectConnect, ct).ConfigureAwait(false);
            return connection;
        }
        catch (Exception e) when (e is DBusConnectionException or TimeoutException or DBusErrorReplyException or ArgumentException)
        {
            connection.Dispose();
            _directAddresses[bus] = null;
            return null;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
