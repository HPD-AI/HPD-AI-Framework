using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// A child started with posix_spawn (macOS and Linux): its own process group, default signal handling, standard
/// streams on pipes, and on macOS its TCC responsibility disclaimed, so the system charges a permission request to
/// the child's own binary and not to the launcher that started it (a helper with an Accessibility grant is
/// trusted; an app the launcher starts for it is not).
/// </summary>
internal sealed unsafe class PosixChild : ISessionChild
{
    public int Pid { get; }
    public Stream? StandardInput { get; private set; }
    public Stream StandardOutput { get; }
    public Stream? StandardError { get; }

    private PosixChild(int pid, Stream? stdin, Stream stdout, Stream? stderr)
    {
        Pid = pid;
        StandardInput = stdin;
        StandardOutput = stdout;
        StandardError = stderr;
    }

    public static PosixChild Spawn(SessionStart start, IReadOnlyDictionary<string, string> environment)
    {
        var lib = Libc.Instance;
        int[] stdin = [-1, -1], stdout = [-1, -1], stderr = [-1, -1];
        var actions = NativeMemory.AllocZeroed(512);
        var attributes = NativeMemory.AllocZeroed(512);
        var sigdefault = NativeMemory.AllocZeroed(256);
        var sigmask = NativeMemory.AllocZeroed(256);
        var argv = new List<nint>();
        var envp = new List<nint>();
        try
        {
            Pipe(stdout);
            if (start.RedirectStandardInput) Pipe(stdin);
            if (!start.MergeStandardError) Pipe(stderr);

            Check(lib.FileActionsInit(actions), "posix_spawn_file_actions_init");
            Check(lib.AttrInit(attributes), "posix_spawnattr_init");
            if (start.RedirectStandardInput)
            {
                Check(lib.AddDup2(actions, stdin[0], 0), "dup2 stdin");
            }
            else
            {
                var devnull = Utf8("/dev/null");
                argv.Add(devnull); // freed with the arguments, after the spawn has used it
                Check(lib.AddOpen(actions, 0, (byte*)devnull, 0 /* O_RDONLY */, 0), "open /dev/null");
            }
            Check(lib.AddDup2(actions, stdout[1], 1), "dup2 stdout");
            Check(lib.AddDup2(actions, start.MergeStandardError ? stdout[1] : stderr[1], 2), "dup2 stderr");
            foreach (var fd in stdin.Concat(stdout).Concat(stderr).Where(fd => fd > 2).Distinct())
                Check(lib.AddClose(actions, fd), "close");
            if (start.WorkingDirectory is { } cwd)
            {
                if (lib.AddChdir is null) throw new PlatformNotSupportedException("posix_spawn_file_actions_addchdir_np is not available");
                var path = Utf8(cwd);
                argv.Add(path);
                Check(lib.AddChdir(actions, (byte*)path), "chdir");
            }

            // Default dispositions for every catchable signal, nothing blocked: the runtime's own handlers and mask
            // are not the child's business.
            lib.SigEmptySet(sigdefault);
            for (var sig = 1; sig < 32; sig++)
                if (sig != 9 && sig != Libc.SigStop) lib.SigAddSet(sigdefault, sig);
            lib.SigEmptySet(sigmask);
            Check(lib.AttrSetSigDefault(attributes, sigdefault), "setsigdefault");
            Check(lib.AttrSetSigMask(attributes, sigmask), "setsigmask");
            Check(lib.AttrSetPgroup(attributes, 0), "setpgroup");
            short flags = 0x02 /* SETPGROUP */ | 0x04 /* SETSIGDEF */ | 0x08 /* SETSIGMASK */;
            if (OperatingSystem.IsMacOS()) flags |= 0x4000; // POSIX_SPAWN_CLOEXEC_DEFAULT: nothing else is inherited
            Check(lib.AttrSetFlags(attributes, flags), "setflags");
            if (lib.Disclaim is not null) Check(lib.Disclaim(attributes, 1), "responsibility_spawnattrs_setdisclaim");

            var arguments = start.Arguments.Select(Utf8).Append(0).ToArray();
            argv.AddRange(arguments);
            var variables = environment.Select(e => Utf8($"{e.Key}={e.Value}")).Append(0).ToArray();
            envp.AddRange(variables);

            int pid;
            var file = arguments[0];
            fixed (nint* av = arguments)
            fixed (nint* ev = variables)
                Check(lib.Spawnp(&pid, (byte*)file, actions, attributes, (byte**)av, (byte**)ev), $"posix_spawnp {start.Arguments[0]}");

            CloseChild(stdin[0]); CloseChild(stdout[1]); CloseChild(stderr[1]);
            stdin[0] = stdout[1] = stderr[1] = -1;
            return new PosixChild(pid,
                start.RedirectStandardInput ? Wrap(stdin[1], FileAccess.Write) : null,
                Wrap(stdout[0], FileAccess.Read),
                start.MergeStandardError ? null : Wrap(stderr[0], FileAccess.Read));
        }
        catch
        {
            foreach (var fd in stdin.Concat(stdout).Concat(stderr)) CloseChild(fd);
            throw;
        }
        finally
        {
            lib.FileActionsDestroy(actions);
            lib.AttrDestroy(attributes);
            NativeMemory.Free(actions); NativeMemory.Free(attributes); NativeMemory.Free(sigdefault); NativeMemory.Free(sigmask);
            foreach (var p in argv.Concat(envp)) if (p != 0) Marshal.FreeCoTaskMem(p);
        }
    }

    /// <summary>Waits (blocking) for the child; the exit code, or the signal that ended it.</summary>
    public (int? Code, int? Signal) WaitForExit()
    {
        int status;
        while (true)
        {
            var r = Libc.Instance.WaitPid(Pid, &status, 0);
            if (r == Pid) break;
            if (Marshal.GetLastSystemError() != 4 /* EINTR */) return (null, null);
        }
        var term = status & 0x7f;
        return term == 0 ? ((status >> 8) & 0xff, null) : (null, term);
    }

    /// <summary>Signals the child's whole process group (it leads its own).</summary>
    public bool SignalGroup(int signal) => Libc.Instance.Kill(-Pid, signal) == 0 || Libc.Instance.Kill(Pid, signal) == 0;

    public void CloseStandardInput()
    {
        StandardInput?.Dispose();
        StandardInput = null;
    }

    public void Dispose()
    {
        StandardInput?.Dispose();
        StandardOutput.Dispose();
        StandardError?.Dispose();
    }

    private static void Pipe(int[] fds)
    {
        fixed (int* p = fds)
            if (Libc.Instance.Pipe(p) != 0) throw new IOException($"pipe failed (errno {Marshal.GetLastSystemError()})");
    }

    private static void CloseChild(int fd)
    {
        if (fd >= 0) Libc.Instance.Close(fd);
    }

    private static Stream Wrap(int fd, FileAccess access) =>
        new FileStream(new SafeFileHandle(fd, ownsHandle: true), access, bufferSize: 0);

    private static nint Utf8(string s) => Marshal.StringToCoTaskMemUTF8(s);

    private static void Check(int result, string what)
    {
        if (result != 0) throw new IOException($"{what} failed (error {result})");
    }
}

/// <summary>The libc entry points the launcher needs, resolved at run time on macOS (libSystem) and Linux (libc).</summary>
internal sealed unsafe class Libc
{
    public static readonly Libc Instance = new();
    public static readonly int SigStop = OperatingSystem.IsMacOS() ? 17 : 19;

    public readonly delegate* unmanaged<void*, int> FileActionsInit, FileActionsDestroy, AttrInit, AttrDestroy;
    public readonly delegate* unmanaged<void*, int, int, int> AddDup2;
    public readonly delegate* unmanaged<void*, int, int> AddClose;
    public readonly delegate* unmanaged<void*, int, byte*, int, int, int> AddOpen;
    public readonly delegate* unmanaged<void*, byte*, int> AddChdir;
    public readonly delegate* unmanaged<void*, short, int> AttrSetFlags;
    public readonly delegate* unmanaged<void*, void*, int> AttrSetSigDefault, AttrSetSigMask;
    public readonly delegate* unmanaged<void*, int, int> AttrSetPgroup, Disclaim;
    public readonly delegate* unmanaged<int*, byte*, void*, void*, byte**, byte**, int> Spawnp;
    public readonly delegate* unmanaged<void*, int> SigEmptySet;
    public readonly delegate* unmanaged<void*, int, int> SigAddSet;
    public readonly delegate* unmanaged<int*, int> Pipe;
    public readonly delegate* unmanaged<int, int> Close;
    public readonly delegate* unmanaged<int, int*, int, int> WaitPid;
    public readonly delegate* unmanaged<int, int, int> Kill;
    public readonly delegate* unmanaged<int, int, int> Dup2;
    public readonly delegate* unmanaged<byte*, int, int, int> Open;
    public readonly delegate* unmanaged<int, uint*, uint*, int> GetPeerEid;
    public readonly delegate* unmanaged<int, int, int, void*, uint*, int> GetSockOpt;
    public readonly delegate* unmanaged<byte*, void*> GetPwNam;
    private readonly delegate* unmanaged<uint> _getUid;

    public uint GetUid() => _getUid();

    private Libc()
    {
        var handle = NativeLibrary.Load(OperatingSystem.IsMacOS() ? "/usr/lib/libSystem.B.dylib" : "libc.so.6");
        nint Get(string name) => NativeLibrary.GetExport(handle, name);
        nint Try(string name) => NativeLibrary.TryGetExport(handle, name, out var p) ? p : 0;
        FileActionsInit = (delegate* unmanaged<void*, int>)Get("posix_spawn_file_actions_init");
        FileActionsDestroy = (delegate* unmanaged<void*, int>)Get("posix_spawn_file_actions_destroy");
        AttrInit = (delegate* unmanaged<void*, int>)Get("posix_spawnattr_init");
        AttrDestroy = (delegate* unmanaged<void*, int>)Get("posix_spawnattr_destroy");
        AddDup2 = (delegate* unmanaged<void*, int, int, int>)Get("posix_spawn_file_actions_adddup2");
        AddClose = (delegate* unmanaged<void*, int, int>)Get("posix_spawn_file_actions_addclose");
        AddOpen = (delegate* unmanaged<void*, int, byte*, int, int, int>)Get("posix_spawn_file_actions_addopen");
        AddChdir = (delegate* unmanaged<void*, byte*, int>)Try("posix_spawn_file_actions_addchdir_np");
        AttrSetFlags = (delegate* unmanaged<void*, short, int>)Get("posix_spawnattr_setflags");
        AttrSetSigDefault = (delegate* unmanaged<void*, void*, int>)Get("posix_spawnattr_setsigdefault");
        AttrSetSigMask = (delegate* unmanaged<void*, void*, int>)Get("posix_spawnattr_setsigmask");
        AttrSetPgroup = (delegate* unmanaged<void*, int, int>)Get("posix_spawnattr_setpgroup");
        Disclaim = (delegate* unmanaged<void*, int, int>)Try("responsibility_spawnattrs_setdisclaim");
        Spawnp = (delegate* unmanaged<int*, byte*, void*, void*, byte**, byte**, int>)Get("posix_spawnp");
        SigEmptySet = (delegate* unmanaged<void*, int>)Get("sigemptyset");
        SigAddSet = (delegate* unmanaged<void*, int, int>)Get("sigaddset");
        Pipe = (delegate* unmanaged<int*, int>)Get("pipe");
        Close = (delegate* unmanaged<int, int>)Get("close");
        WaitPid = (delegate* unmanaged<int, int*, int, int>)Get("waitpid");
        Kill = (delegate* unmanaged<int, int, int>)Get("kill");
        Dup2 = (delegate* unmanaged<int, int, int>)Get("dup2");
        Open = (delegate* unmanaged<byte*, int, int, int>)Get("open");
        GetPeerEid = (delegate* unmanaged<int, uint*, uint*, int>)Try("getpeereid");
        GetSockOpt = (delegate* unmanaged<int, int, int, void*, uint*, int>)Get("getsockopt");
        GetPwNam = (delegate* unmanaged<byte*, void*>)Get("getpwnam");
        _getUid = (delegate* unmanaged<uint>)Get("getuid");
    }

    /// <summary>A local account's home directory (getpwnam), or null when there is no such account.</summary>
    public string? HomeOf(string account)
    {
        var name = Marshal.StringToCoTaskMemUTF8(account);
        try
        {
            var entry = GetPwNam((byte*)name);
            if (entry is null) return null;
            // struct passwd: pw_dir follows name, passwd, uid, gid and (macOS) pw_change, pw_class, pw_gecos; (Linux) pw_gecos.
            var dir = *(nint*)((byte*)entry + (OperatingSystem.IsMacOS() ? 48 : 32));
            return Marshal.PtrToStringUTF8(dir);
        }
        finally { Marshal.FreeCoTaskMem(name); }
    }

    /// <summary>The user id at the other end of a connected Unix socket, or null when it cannot be read.</summary>
    public uint? PeerUid(int fd)
    {
        if (GetPeerEid is not null)
        {
            uint uid, gid;
            return GetPeerEid(fd, &uid, &gid) == 0 ? uid : null;
        }
        // Linux: SO_PEERCRED gives struct ucred { pid_t pid; uid_t uid; gid_t gid; }.
        var cred = stackalloc int[3];
        uint length = 12;
        return GetSockOpt(fd, 1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, cred, &length) == 0 ? (uint)cred[1] : null;
    }
}
