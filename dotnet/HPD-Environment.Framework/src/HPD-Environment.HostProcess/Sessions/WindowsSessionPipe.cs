using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// The Windows session launcher's wire: a named pipe per agent account, <c>\\.\pipe\hpd-session-launcher-&lt;account&gt;</c>,
/// carrying <see cref="SessionLauncherProtocol"/> frames, one connection per process (as the macOS launcher's socket).
/// <para>
/// Both ends check the other. The launcher creates the pipe as the agent account, owned by it, with a DACL that
/// lets in only the users it was given (the agent's owner), never the network (NT AUTHORITY\NETWORK is denied); it
/// then, once the first frame is read (only then can a pipe server see its client), reads the connecting user from the
/// client's identification token and refuses anyone not on its list. The
/// client connects at identification level, so the launcher can learn who it is but never act as it, and before it
/// sends anything checks that the pipe is owned by the agent account and served from the agent's session: another
/// local user cannot stand in for the launcher by creating the pipe first.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsSessionPipe
{
    /// <summary>The pipe's name (under <c>\\.\pipe\</c>): named pipes are machine-wide, so the name carries the account.</summary>
    public static string Name(string account) => "hpd-session-launcher-" + account.ToLowerInvariant();

    /// <summary>The pipe's security: the agent account owns it and may make instances; the allowed users may connect; the network may not.</summary>
    internal static PipeSecurity Security(SecurityIdentifier agent, IEnumerable<SecurityIdentifier> allowed)
    {
        var security = new PipeSecurity();
        security.SetOwner(agent);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(agent, PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in allowed)
            security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// The launcher's loop: serves the pipe until cancelled, each connection on its own task, after the peer check.
    /// <paramref name="serve"/> runs one connection (<see cref="SessionLauncherServer.RunAsync"/>). When the loop ends it ends
    /// its connections and waits for them, so that nothing holds the pipe's name afterwards.
    /// </summary>
    public static async Task ServeAsync(string account, IReadOnlyCollection<SecurityIdentifier> allowed,
        Func<Stream, Func<bool>, CancellationToken, Task> serve, Action<string> log, CancellationToken ct)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connections = new List<Task>();
        try { await AcceptAsync(account, allowed, serve, log, connections, ending.Token).ConfigureAwait(false); }
        finally
        {
            await ending.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(connections).ConfigureAwait(false);
        }
    }

    private static async Task AcceptAsync(string account, IReadOnlyCollection<SecurityIdentifier> allowed,
        Func<Stream, Func<bool>, CancellationToken, Task> serve, Action<string> log, List<Task> connections, CancellationToken ct)
    {
        var agent = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The launcher's account has no SID.");
        var security = Security(agent, allowed);
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
            // FirstPipeInstance: if another process already serves this name, the launcher fails instead of joining it.
            var server = NamedPipeServerStreamAcl.Create(Name(account), PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, options, 0, 0, security);
            first = false;
            try { await WaitForClientAsync(server, ct).ConfigureAwait(false); }
            catch (Exception e)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (e is OperationCanceledException) return;
                throw;
            }

            connections.RemoveAll(static connection => connection.IsCompleted);
            connections.Add(Task.Run(async () =>
            {
                await using (server)
                {
                    // Who connected is known once the first frame has been read (the server calls this then).
                    bool Admit()
                    {
                        var peer = ClientUser(server, out var error);
                        if (peer is not null && allowed.Contains(peer)) return true;
                        log($"refused a connection from {peer?.Value ?? $"an unknown user (error {error})"}");
                        return false;
                    }
                    try { await serve(server, Admit, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    catch (Exception e) { log($"{e.GetType().Name}: {e.Message}"); }
                }
            }, CancellationToken.None));
        }
    }

    /// <summary>
    /// Waits for a client that is still there. One can connect as soon as the pipe exists, and be gone before anybody waits for
    /// it. Windows then reports an error, which must not end the launcher, and wants the pipe disconnected before the next client.
    /// </summary>
    private static async Task WaitForClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        const int ClientHasLeft = unchecked((int)0x800700E8); // ERROR_NO_DATA
        while (true)
        {
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (IOException e) when (e.HResult == ClientHasLeft && DisconnectNamedPipe(server.SafePipeHandle)) { }
        }
    }

    /// <summary>
    /// Connects to the agent account's launcher and checks it is that account's, in <paramref name="sessionId"/> when
    /// given (the agent's session): the pipe's owner is the account, and its server runs in that session.
    /// </summary>
    public static async Task<NamedPipeClientStream> ConnectAsync(string account, SecurityIdentifier agent, int? sessionId,
        TimeSpan timeout, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", Name(account), PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        try
        {
            try { await pipe.ConnectAsync(timeout, ct).ConfigureAwait(false); }
            catch (TimeoutException e)
            {
                throw new IOException($"no session launcher answers on \\\\.\\pipe\\{Name(account)}: is {account}'s session up, with the launcher started at its logon?", e);
            }
            var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner != agent)
                throw new IOException($"\\\\.\\pipe\\{Name(account)} is owned by {owner?.Value ?? "nobody"}, not {account} ({agent.Value}): refusing it");
            if (sessionId is { } expected)
            {
                if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var served))
                    throw new IOException($"cannot tell which session serves \\\\.\\pipe\\{Name(account)} (error {Marshal.GetLastPInvokeError()})");
                if (served != (uint)expected)
                    throw new IOException($"\\\\.\\pipe\\{Name(account)} is served from session {served}, not {account}'s session {expected}: refusing it");
            }
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The connected client's user, from its identification token: impersonate it on this thread, open the thread's
    /// token as the launcher itself (an identification token cannot be used for the access check), revert.
    /// </summary>
    internal static unsafe SecurityIdentifier? ClientUser(NamedPipeServerStream server, out int error)
    {
        error = 0;
        if (!ImpersonateNamedPipeClient(server.SafePipeHandle)) { error = Marshal.GetLastPInvokeError(); return null; }
        IntPtr token;
        bool opened;
        try { opened = OpenThreadToken(GetCurrentThread(), 0x0008 /* TOKEN_QUERY */, true, out token); if (!opened) error = Marshal.GetLastPInvokeError(); }
        finally
        {
            // Never go on as the client: if reverting fails, the launcher cannot trust its own thread.
            if (!RevertToSelf()) System.Environment.FailFast("hpd-session-launcher: RevertToSelf failed");
        }
        if (!opened) return null;
        try
        {
            GetTokenInformation(token, 1 /* TokenUser */, IntPtr.Zero, 0, out var size);
            if (size <= 0) { error = Marshal.GetLastPInvokeError(); return null; }
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, 1, buffer, size, out _)) { error = Marshal.GetLastPInvokeError(); return null; }
                return new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(token); }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DisconnectNamedPipe(Microsoft.Win32.SafeHandles.SafePipeHandle pipe);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImpersonateNamedPipeClient(Microsoft.Win32.SafeHandles.SafePipeHandle pipe);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RevertToSelf();

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentThread();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out IntPtr token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(IntPtr token, int informationClass, IntPtr buffer, int size, out int returned);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint sessionId);
}
