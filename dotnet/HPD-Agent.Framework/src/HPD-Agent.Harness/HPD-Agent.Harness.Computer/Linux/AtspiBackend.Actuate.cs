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
/// </summary>
public sealed partial class AtspiBackend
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
        Task<T>? running = null;
        try
        {
            return await AtspiCall.Run(() => running = call(direct, null!), d, ct).ConfigureAwait(false);
        }
        finally
        {
            // A call still inside the app's handler keeps its connection until the handler returns.
            if (running is { IsCompleted: false }) _ = running.ContinueWith((t, c) => { _ = t.Exception; ((DBusConnection)c!).Dispose(); }, direct, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            else direct.Dispose();
        }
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
            // LibreOffice advertises an address its main loop never serves (CUA Driver): a harmless read has to be answered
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
