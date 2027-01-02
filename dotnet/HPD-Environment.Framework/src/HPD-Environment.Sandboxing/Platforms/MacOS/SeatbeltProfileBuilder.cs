using System.Text;
using HPD.Environment.Sandboxing.Security;
using HPD.Environment.Contracts;

namespace HPD.Environment.Sandboxing.Platforms.MacOS;

/// <summary>
/// Fluent builder for macOS sandbox (Seatbelt) profiles.
/// </summary>
/// <remarks>
/// <para><b>Profile Structure:</b></para>
/// <code>
/// (version 1)
/// (deny default (with message "LogTag"))
///
/// ; Allow rules first
/// (allow process-exec)
/// (allow file-read*)
///
/// ; Then deny rules (more specific)
/// (deny file-write* (subpath "/protected"))
/// </code>
///
/// <para><b>Security Features:</b></para>
/// <list type="bullet">
/// <item>Move-blocking rules prevent bypass via mv/rename</item>
/// <item>Glob patterns converted to regex for flexible matching</item>
/// <item>Ancestor directory protection for complete coverage</item>
/// </list>
/// </remarks>
public sealed class SeatbeltProfileBuilder
{
    private static readonly string[] AllowedSysctlNames =
    [
        "hw.activecpu",
        "hw.busfrequency_compat",
        "hw.byteorder",
        "hw.cacheconfig",
        "hw.cachelinesize_compat",
        "hw.cpufamily",
        "hw.cpufrequency",
        "hw.cpufrequency_compat",
        "hw.cputype",
        "hw.l1dcachesize_compat",
        "hw.l1icachesize_compat",
        "hw.l2cachesize_compat",
        "hw.l3cachesize_compat",
        "hw.logicalcpu",
        "hw.logicalcpu_max",
        "hw.machine",
        "hw.memsize",
        "hw.ncpu",
        "hw.nperflevels",
        "hw.packages",
        "hw.pagesize_compat",
        "hw.pagesize",
        "hw.physicalcpu",
        "hw.physicalcpu_max",
        "hw.tbfrequency_compat",
        "hw.vectorunit",
        "kern.argmax",
        "kern.bootargs",
        "kern.hostname",
        "kern.maxfiles",
        "kern.maxfilesperproc",
        "kern.maxproc",
        "kern.ngroups",
        "kern.osproductversion",
        "kern.osrelease",
        "kern.ostype",
        "kern.osvariant_status",
        "kern.osversion",
        "kern.secure_kernel",
        "kern.tcsm_available",
        "kern.tcsm_enable",
        "kern.usrstack64",
        "kern.version",
        "kern.willshutdown",
        "machdep.cpu.brand_string",
        "machdep.ptrauth_enabled",
        "security.mac.lockdown_mode_state",
        "sysctl.proc_cputype",
        "vm.loadavg",

        // What a debugger asks about the processor and the system, and .NET about the memory.
        "hw.cpu64bit_capable",
        "hw.cpusubtype",
        "kern.iossupportversion",
        "kern.memorystatus_level",
        "machdep.virtual_address_size",
        "security.mac.amfi.developer_mode_status",
        "sysctl.proc_native",
        "sysctl.proc_translated",
        "vm.swapusage",
    ];

    private static readonly string[] AllowedSysctlPrefixes =
    [
        "hw.optional.arm",
        "hw.optional.arm.",
        "hw.optional.armv8_",
        "hw.perflevel",
        "kern.proc.all",
        "kern.proc.pgrp.",
        "kern.proc.pid.",
        "machdep.cpu.",
        "net.routetable.",
    ];

    private readonly StringBuilder _profile = new();
    private readonly string _logTag;
    private readonly HashSet<string> _allowedWritePaths = [];
    private readonly HashSet<string> _deniedWritePaths = [];
    private readonly HashSet<string> _deniedReadPaths = [];
    private readonly HashSet<string> _allowedReadPaths = [];
    private readonly HashSet<string> _allowedUnixSockets = [];
    private readonly HashSet<string> _allowedMachLookups = [];
    private readonly HashSet<string> _ownMachNames = [];
    private readonly HashSet<int> _ownPorts = [];
    private SandboxApps _apps;
    private string? _appFolder;
    private string? _socketFolder;
    private string? _unitFolder;
    private bool _networkAllowed = true;
    private int? _httpProxyPort;
    private int? _socksProxyPort;
    private bool _allowPty;
    private bool _allowLocalBinding;
    private bool _allowAllUnixSockets;
    private bool _allowTrustdLookup;
    private bool _allowGuiSession;

    /// <summary>
    /// Creates a new profile builder with the specified log tag.
    /// </summary>
    /// <param name="logTag">Unique identifier for this sandbox session (for violation tracking)</param>
    public SeatbeltProfileBuilder(string logTag)
    {
        _logTag = logTag;
    }

    /// <summary>
    /// Allows write access to a path.
    /// </summary>
    public SeatbeltProfileBuilder AllowWrite(string path)
    {
        _allowedWritePaths.Add(path);
        return this;
    }

    /// <summary>
    /// Allows write access to multiple paths.
    /// </summary>
    public SeatbeltProfileBuilder AllowWrite(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            _allowedWritePaths.Add(path);
        return this;
    }

    /// <summary>
    /// Denies write access to a path.
    /// </summary>
    public SeatbeltProfileBuilder DenyWrite(string path)
    {
        _deniedWritePaths.Add(path);
        return this;
    }

    /// <summary>
    /// Denies write access to multiple paths.
    /// </summary>
    public SeatbeltProfileBuilder DenyWrite(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            _deniedWritePaths.Add(path);
        return this;
    }

    /// <summary>
    /// Denies read access to a path.
    /// </summary>
    public SeatbeltProfileBuilder DenyRead(string path)
    {
        _deniedReadPaths.Add(path);
        return this;
    }

    /// <summary>
    /// Denies read access to multiple paths.
    /// </summary>
    public SeatbeltProfileBuilder DenyRead(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            _deniedReadPaths.Add(path);
        return this;
    }

    /// <summary>
    /// Allows read access to a path inside a denied read region.
    /// </summary>
    public SeatbeltProfileBuilder AllowRead(string path)
    {
        _allowedReadPaths.Add(path);
        return this;
    }

    /// <summary>
    /// Allows read access to multiple paths inside denied read regions.
    /// </summary>
    public SeatbeltProfileBuilder AllowRead(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            _allowedReadPaths.Add(path);
        return this;
    }

    internal SeatbeltProfileBuilder WithFilesystemPlan(
        SandboxFilesystemIsolationPlan filesystem,
        IEnumerable<string> mandatoryDenyWritePaths)
    {
        AllowWrite(filesystem.AllowWritePaths());
        DenyRead(filesystem.DenyReadPaths());
        AllowRead(filesystem.AllowReadPaths());
        DenyWrite(mandatoryDenyWritePaths.Concat(filesystem.DenyWritePaths()));
        return this;
    }

    /// <summary>
    /// Configures network access.
    /// </summary>
    /// <param name="allowed">Whether network is allowed</param>
    /// <param name="httpProxyPort">HTTP proxy port (if filtered)</param>
    /// <param name="socksProxyPort">SOCKS proxy port (if filtered)</param>
    public SeatbeltProfileBuilder WithNetwork(bool allowed, int? httpProxyPort = null, int? socksProxyPort = null)
    {
        _networkAllowed = allowed;
        _httpProxyPort = httpProxyPort;
        _socksProxyPort = socksProxyPort;
        return this;
    }

    /// <summary>
    /// Allows pseudo-terminal (pty) operations.
    /// </summary>
    public SeatbeltProfileBuilder AllowPty()
    {
        _allowPty = true;
        return this;
    }

    /// <summary>
    /// Allows binding to local ports.
    /// </summary>
    public SeatbeltProfileBuilder AllowLocalBinding()
    {
        _allowLocalBinding = true;
        return this;
    }

    /// <summary>
    /// Allows macOS trustd lookup for compatibility with TLS stacks that require it.
    /// </summary>
    public SeatbeltProfileBuilder AllowTrustdLookup()
    {
        _allowTrustdLookup = true;
        return this;
    }

    /// <summary>
    /// Lets a GUI (AppKit) application run: it reaches the window server and the system services AppKit looks up
    /// (any Mach service), opens the GPU and other IOKit devices, registers its own ports, writes its preferences
    /// and posts distributed notifications. This opens IPC, not files: the file and network rules of the profile
    /// still hold for the process itself. A service it reaches runs outside the sandbox, with that service's own
    /// rights, which is why Apple Events (asking another app to act) stay denied.
    /// </summary>
    public SeatbeltProfileBuilder AllowGuiSession()
    {
        _allowGuiSession = true;
        return this;
    }

    /// <summary>
    /// Allows all Unix socket operations.
    /// </summary>
    /// <remarks>
    /// <para>Warning: This allows access to all Unix sockets on the system.</para>
    /// <para>Prefer AllowUnixSockets(paths) for specific socket access.</para>
    /// </remarks>
    public SeatbeltProfileBuilder AllowAllUnixSockets()
    {
        _allowAllUnixSockets = true;
        return this;
    }

    /// <summary>
    /// Allows access to specific Unix socket paths.
    /// </summary>
    /// <param name="socketPaths">Paths to Unix sockets (e.g., /var/run/docker.sock)</param>
    public SeatbeltProfileBuilder AllowUnixSockets(IEnumerable<string> socketPaths)
    {
        foreach (var path in socketPaths)
            _allowedUnixSockets.Add(path);
        return this;
    }

    /// <summary>
    /// Allows access to a specific Unix socket path.
    /// </summary>
    /// <param name="socketPath">Path to Unix socket (e.g., /var/run/docker.sock)</param>
    public SeatbeltProfileBuilder AllowUnixSocket(string socketPath)
    {
        _allowedUnixSockets.Add(socketPath);
        return this;
    }

    /// <summary>
    /// Allows Unix sockets directly in this folder, which is the sandbox's own, and not in the folders in it. So programs of the sandbox reach each
    /// other, and nobody else: a socket of somebody else cannot be moved there either.
    /// </summary>
    /// <param name="folder">A folder that is there.</param>
    public SeatbeltProfileBuilder AllowUnixSocketsIn(string folder)
    {
        _socketFolder = RealPath(folder);
        return this;
    }

    /// <summary>
    /// Closes the temporary folders of other units, which are beside this one: a sandbox may write in the folder that holds them all.
    /// </summary>
    /// <param name="folder">This unit's own folder, which is there (<see cref="SandboxPrivateTemp"/>).</param>
    internal SeatbeltProfileBuilder KeepOutOfOtherUnits(string folder)
    {
        _unitFolder = PathNormalizer.Normalize(folder);
        return this;
    }

    /// <summary>
    /// Allows additional Mach lookup services.
    /// </summary>
    public SeatbeltProfileBuilder AllowMachLookup(IEnumerable<string> patterns)
    {
        foreach (var pattern in patterns)
            _allowedMachLookups.Add(pattern);
        return this;
    }

    /// <summary>
    /// Allows an additional Mach lookup service.
    /// </summary>
    public SeatbeltProfileBuilder AllowMachLookup(string pattern)
    {
        _allowedMachLookups.Add(pattern);
        return this;
    }

    /// <summary>
    /// Allows programs of the sandbox to register these names and to look them up, which is how they reach each other. A name that ends in
    /// <c>.*</c> stands for all that start so.
    /// </summary>
    public SeatbeltProfileBuilder AllowMachNames(IEnumerable<string> names)
    {
        foreach (var name in names)
            _ownMachNames.Add(name);
        return this;
    }

    /// <summary>
    /// Lets programs that are apps run, with as little as they end without: the service every app registers with, and with windows the window
    /// server and the graphics devices. Far less than <see cref="AllowGuiSession"/>, which is for a session that is not the user's.
    /// Starting other apps stays denied (<c>lsopen</c>), and the system itself guards the screen and the keys.
    /// </summary>
    /// <param name="folder">
    /// The sandbox's own folder, the only place where they may have Unix sockets, at any depth (<see cref="AllowUnixSocketsIn"/>): others lead to what
    /// runs outside. Folders elsewhere can then not be moved or deleted.
    /// </param>
    public SeatbeltProfileBuilder AllowApps(SandboxApps apps, string? folder)
    {
        (_apps, _appFolder) = (apps, folder);
        return this;
    }

    /// <summary>Allows listening at these ports of 127.0.0.1 and connecting to them.</summary>
    public SeatbeltProfileBuilder AllowOwnPorts(IEnumerable<int> ports)
    {
        _ownPorts.UnionWith(ports);
        return this;
    }

    /// <summary>
    /// Builds the complete sandbox profile.
    /// </summary>
    public string Build()
    {
        _profile.Clear();

        // Header
        _profile.AppendLine("(version 1)");
        _profile.AppendLine($"(deny default (with message \"{_logTag}\"))");
        _profile.AppendLine();
        _profile.AppendLine($"; LogTag: {_logTag}");
        _profile.AppendLine();

        // Essential permissions
        AddEssentialPermissions();

        // Network rules
        AddNetworkRules();

        // File read rules
        AddReadRules();

        // File write rules
        AddWriteRules();

        // PTY support
        if (_allowPty)
            AddPtySupport();

        // Unix socket rules
        AddUnixSocketRules();

        // Additional Mach lookup rules
        AddConfiguredMachLookupRules();

        if (_ownMachNames.Count > 0)
        {
            _profile.AppendLine();
            _profile.AppendLine("; Names of its own");
            AddMachNames("(allow mach-register mach-lookup", _ownMachNames);
        }

        AddAppRules();

        if (_allowGuiSession)
            AddGuiSessionRules();

        return _profile.ToString().ReplaceLineEndings("\n");
    }

    private void AddEssentialPermissions()
    {
        _profile.AppendLine("; Essential permissions");
        _profile.AppendLine("; Process permissions");
        _profile.AppendLine("(allow process-exec)");
        _profile.AppendLine("(allow process-fork)");
        _profile.AppendLine("(allow process-info* (target same-sandbox))");
        _profile.AppendLine("(allow signal (target same-sandbox))");
        _profile.AppendLine("(allow mach-priv-task-port (target same-sandbox))");
        // A debugger may debug what it started, and nothing that runs outside or in another sandbox.
        _profile.AppendLine("(allow system-debug (target same-sandbox))");
        _profile.AppendLine();
        _profile.AppendLine("; User preferences");
        _profile.AppendLine("(allow user-preference-read)");
        _profile.AppendLine();
        _profile.AppendLine("; Mach IPC - specific services");
        _profile.AppendLine("(allow mach-lookup");
        _profile.AppendLine("  (global-name \"com.apple.FontObjectsServer\")");
        _profile.AppendLine("  (global-name \"com.apple.fonts\")");
        _profile.AppendLine("  (global-name \"com.apple.logd\")");
        _profile.AppendLine("  (global-name \"com.apple.system.logger\")");
        _profile.AppendLine("  (global-name \"com.apple.SecurityServer\")");
        if (_allowTrustdLookup)
            _profile.AppendLine("  (global-name \"com.apple.trustd.agent\")");
        _profile.AppendLine(")");
        _profile.AppendLine();
        _profile.AppendLine("; POSIX IPC");
        _profile.AppendLine("(allow ipc-posix-shm)");
        _profile.AppendLine("(allow ipc-posix-sem)");
        _profile.AppendLine();
        _profile.AppendLine("; IOKit");
        _profile.AppendLine("(allow iokit-get-properties)");
        _profile.AppendLine();
        AddSysctlRules();
        _profile.AppendLine("; Device I/O");
        _profile.AppendLine("(allow file-ioctl (literal \"/dev/null\"))");
        _profile.AppendLine("(allow file-ioctl (literal \"/dev/tty\"))");
        _profile.AppendLine();
    }

    private void AddSysctlRules()
    {
        _profile.AppendLine("; Sysctl - specific sysctls only");
        _profile.AppendLine("(allow sysctl-read");
        foreach (var name in AllowedSysctlNames)
            _profile.AppendLine($"  (sysctl-name \"{name}\")");
        foreach (var prefix in AllowedSysctlPrefixes)
            _profile.AppendLine($"  (sysctl-name-prefix \"{prefix}\")");
        _profile.AppendLine(")");
        _profile.AppendLine();
        _profile.AppendLine("; V8 thread calculations");
        _profile.AppendLine("(allow sysctl-write");
        _profile.AppendLine("  (sysctl-name \"kern.tcsm_enable\")");
        _profile.AppendLine(")");
        _profile.AppendLine();
    }

    private void AddNetworkRules()
    {
        _profile.AppendLine("; Network");

        var hasProxyPorts = _httpProxyPort.HasValue || _socksProxyPort.HasValue;

        if (!_networkAllowed && !hasProxyPorts)
        {
            _profile.AppendLine("(deny network*)");
        }
        else if (_networkAllowed && !hasProxyPorts)
        {
            _profile.AppendLine("(allow network*)");

            // The internet, and not the programs of the user: their sockets are files, and one of them, that of a container engine, does
            // whatever it is asked outside of the sandbox. An agent's own account has none of the user's.
            if (!_allowAllUnixSockets && !_allowGuiSession)
            {
                _profile.AppendLine("(deny network-bind (local unix-socket))");
                _profile.AppendLine("(deny network-outbound (remote unix-socket))");
                // Who a name on the internet is, macOS tells through this one.
                _profile.AppendLine("(allow network-outbound (literal \"/private/var/run/mDNSResponder\"))");
            }

            if (_allowLocalBinding)
                AddLocalBindingRules();
        }
        else
        {
            if (_allowLocalBinding)
                AddLocalBindingRules();

            if (_httpProxyPort.HasValue)
            {
                _profile.AppendLine($"(allow network-bind (local ip \"localhost:{_httpProxyPort}\"))");
                _profile.AppendLine($"(allow network-inbound (local ip \"localhost:{_httpProxyPort}\"))");
                _profile.AppendLine($"(allow network-outbound (remote ip \"localhost:{_httpProxyPort}\"))");
            }
            if (_socksProxyPort.HasValue)
            {
                _profile.AppendLine($"(allow network-bind (local ip \"localhost:{_socksProxyPort}\"))");
                _profile.AppendLine($"(allow network-inbound (local ip \"localhost:{_socksProxyPort}\"))");
                _profile.AppendLine($"(allow network-outbound (remote ip \"localhost:{_socksProxyPort}\"))");
            }
        }

        _profile.AppendLine();
    }

    private void AddLocalBindingRules()
    {
        // Use *:* for local endpoints because dual-stack runtimes may represent
        // 127.0.0.1 binds as IPv4-mapped IPv6 (::ffff:127.0.0.1).
        _profile.AppendLine("(allow network-bind (local ip \"*:*\"))");
        _profile.AppendLine("(allow network-inbound (local ip \"*:*\"))");
        _profile.AppendLine("(allow network-outbound (local ip \"*:*\"))");
    }

    private void AddReadRules()
    {
        _profile.AppendLine("; File read");
        _profile.AppendLine("(allow file-read*)");

        foreach (var path in _deniedReadPaths)
        {
            var normalized = PathNormalizer.Normalize(path);
            AddDenyRule("file-read*", normalized);
        }

        foreach (var path in _allowedReadPaths)
        {
            var normalized = PathNormalizer.Normalize(path);
            AddAllowRule("file-read*", normalized);
        }

        _profile.AppendLine();
    }

    private void AddWriteRules()
    {
        _profile.AppendLine("; File write");

        // First, allow writes to specific paths
        foreach (var path in _allowedWritePaths)
        {
            var normalized = PathNormalizer.Normalize(path);
            AddAllowRule("file-write*", normalized);
        }

        // Always allow /tmp
        _profile.AppendLine("(allow file-write* (subpath \"/tmp\"))");
        _profile.AppendLine("(allow file-write* (subpath \"/private/tmp\"))");

        // Handle macOS TMPDIR pattern
        var tmpdir = System.Environment.GetEnvironmentVariable("TMPDIR");
        if (!string.IsNullOrEmpty(tmpdir) && tmpdir.Contains("/var/folders/"))
        {
            var normalizedTmp = Path.GetFullPath(tmpdir).TrimEnd('/');
            _profile.AppendLine($"(allow file-write* (subpath \"{normalizedTmp}\"))");

            // macOS exposes /var as a symlink to /private/var. Seatbelt reports and
            // evaluates CLR diagnostic/debug pipe creation against the resolved path.
            if (normalizedTmp.StartsWith("/var/", StringComparison.Ordinal))
                _profile.AppendLine($"(allow file-write* (subpath \"/private{normalizedTmp}\"))");
        }

        _profile.AppendLine();

        // Then deny specific paths (takes precedence)
        _profile.AppendLine("; Denied write paths");
        foreach (var path in _deniedWritePaths)
        {
            var normalized = PathNormalizer.Normalize(path);
            AddDenyRule("file-write*", normalized);
        }

        _profile.AppendLine();

        // Add move-blocking rules
        _profile.AppendLine("; Move-blocking rules (prevent bypass via mv/rename)");
        AddMoveBlockingRules();

        if (_unitFolder is not null)
            AddOtherUnitsRules(_unitFolder);

        _profile.AppendLine();
    }

    // Last, as what opens the folder that holds them all would open them again. That folder stays where it is too: under another name it would
    // not be known. And so does this unit's own, which nobody may exchange for a link, as it is deleted from outside.
    private void AddOtherUnitsRules(string folder)
    {
        string parent = Path.GetDirectoryName(folder)!;
        string units = System.Text.RegularExpressions.Regex.Escape(Path.Combine(parent, SandboxPrivateTemp.Prefix));
        _profile.AppendLine();
        _profile.AppendLine("; Temporary folders of other units");
        _profile.AppendLine($"(deny file-read-data file-write* (require-all (regex #\"^{units}\") (require-not (subpath {EscapePath(folder)}))))");
        _profile.AppendLine("(deny file-write-create file-write-unlink");
        for (string? place = folder; place is not null && place != "/"; place = Path.GetDirectoryName(place))
            _profile.AppendLine($"  (literal {EscapePath(place)})");
        _profile.AppendLine(")");
    }

    private void AddMoveBlockingRules()
    {
        // Combine denied read and write paths for move protection. Read-deny
        // regions need create/unlink protection too, otherwise a process can
        // move a replacement path into a denied location.
        var protectedPaths = _deniedWritePaths
            .Concat(_deniedReadPaths)
            .Distinct();

        foreach (var path in protectedPaths)
        {
            var normalized = PathNormalizer.Normalize(path);

            AddMoveBlockingDenyRule(normalized, "file-write-unlink");
            AddMoveBlockingDenyRule(normalized, "file-write-create");

            // Block moving ancestor directories
            foreach (var ancestor in PathNormalizer.GetAncestors(normalized))
            {
                AddMoveBlockingDenyRule(ancestor, "file-write-unlink", literal: true);
                AddMoveBlockingDenyRule(ancestor, "file-write-create", literal: true);
            }
        }

        // Re-allow create/unlink for explicit write roots. This matches the
        // reference ordering nuance: broad read-deny move blocking should not
        // accidentally make an explicitly writable subtree unusable.
        foreach (var path in _allowedWritePaths)
        {
            var normalized = PathNormalizer.Normalize(path);
            AddMoveBlockingAllowRule(normalized, "file-write-unlink");
            AddMoveBlockingAllowRule(normalized, "file-write-create");
        }

        // Then re-deny explicit write-deny paths so deny-within-allow remains
        // stronger than the allow-back above.
        foreach (var path in _deniedWritePaths)
        {
            var normalized = PathNormalizer.Normalize(path);
            AddMoveBlockingDenyRule(normalized, "file-write-unlink");
            AddMoveBlockingDenyRule(normalized, "file-write-create");
        }
    }

    private void AddMoveBlockingDenyRule(string path, string operation, bool literal = false)
    {
        AddMoveBlockingRule("deny", operation, path, literal);
    }

    private void AddMoveBlockingAllowRule(string path, string operation)
    {
        AddMoveBlockingRule("allow", operation, path, literal: false);
    }

    private void AddMoveBlockingRule(string action, string operation, string path, bool literal)
    {
        if (!literal && GlobToRegex.ContainsGlobChars(path))
        {
            var regex = GlobToRegex.ConvertAndEscape(path);
            _profile.AppendLine($"({action} {operation}");
            _profile.AppendLine($"  (regex #\"{regex}\")");
            _profile.AppendLine($"  (with message \"{_logTag}\"))");
        }
        else
        {
            var pathKind = literal ? "literal" : "subpath";
            _profile.AppendLine($"({action} {operation}");
            _profile.AppendLine($"  ({pathKind} {EscapePath(path)})");
            _profile.AppendLine($"  (with message \"{_logTag}\"))");
        }
    }

    private void AddPtySupport()
    {
        _profile.AppendLine("; Pseudo-terminal (pty) support");
        _profile.AppendLine("(allow pseudo-tty)");
        _profile.AppendLine("(allow file-ioctl");
        _profile.AppendLine("  (literal \"/dev/ptmx\")");
        _profile.AppendLine("  (regex #\"^/dev/ttys\")");
        _profile.AppendLine(")");
        _profile.AppendLine("(allow file-read* file-write*");
        _profile.AppendLine("  (literal \"/dev/ptmx\")");
        _profile.AppendLine("  (regex #\"^/dev/ttys\")");
        _profile.AppendLine(")");
    }

    private void AddUnixSocketRules()
    {
        if (_socketFolder is not null && !_allowAllUnixSockets)
            AddSocketFolderRules(_socketFolder);

        if (!_allowAllUnixSockets && _allowedUnixSockets.Count == 0)
            return;

        _profile.AppendLine();
        _profile.AppendLine("; Unix socket rules");

        if (_allowAllUnixSockets)
        {
            _profile.AppendLine("(allow system-socket (socket-domain AF_UNIX))");
            _profile.AppendLine("(allow network-bind (local unix-socket \"*\"))");
            _profile.AppendLine("(allow network-outbound (remote unix-socket \"*\"))");
        }
        else
        {
            // Allow only specific socket paths
            // Note: don't resolve symlinks for socket paths - keep them as specified
            _profile.AppendLine("(allow system-socket (socket-domain AF_UNIX))");
            foreach (var socketPath in _allowedUnixSockets)
            {
                var normalized = PathNormalizer.Normalize(socketPath, resolveSymlinks: false);

                // Allow read/write access to the socket file
                _profile.AppendLine($"(allow file-read* file-write* (literal {EscapePath(normalized)}))");

                // Allow network operations on the socket
                _profile.AppendLine($"(allow network-bind (local unix-socket {EscapePath(normalized)}))");
                _profile.AppendLine($"(allow network-outbound (remote unix-socket {EscapePath(normalized)}))");
            }
        }
    }

    // The rules go by where a socket is when it is used, and the sandbox may write where others have theirs, such as /tmp. So no socket may be moved
    // there, alone or with its folder: one that arrives in a folder is not directly in this one, and cannot be moved up. And neither this folder nor
    // one above it may be exchanged for another. Nor may one of its own be moved out, where a program could take it for the one of somebody else.
    // A hard link to a socket is refused by macOS itself: these rules would let one in, as its name is inside.
    // An app makes folders for its sockets in there, as Chromium does, and nobody can tell it not to. It may, and then no folder at all may leave its
    // place elsewhere: one that arrived here could hold a socket.
    private void AddSocketFolderRules(string folder)
    {
        bool apps = _apps != SandboxApps.None && _appFolder is not null;
        string inside = apps ? $"(subpath {EscapePath(RealPath(_appFolder!))})" : $"(regex #\"^{System.Text.RegularExpressions.Regex.Escape(folder)}/[^/]+$\")";
        _profile.AppendLine();
        _profile.AppendLine("; Unix sockets of its own");
        _profile.AppendLine("(allow system-socket (socket-domain AF_UNIX))");
        _profile.AppendLine($"(allow network-bind network-inbound (local unix-socket {inside}))");
        _profile.AppendLine($"(allow network-outbound (remote unix-socket {inside}))");
        _profile.AppendLine($"(deny file-write-create file-write-unlink (require-all (vnode-type SOCKET) (require-not {inside})))");
        if (apps)
            _profile.AppendLine($"(deny file-write-unlink (require-all (vnode-type DIRECTORY) (require-not {inside})))");
        _profile.AppendLine("(deny file-write-create file-write-unlink");
        for (string? place = folder; place is not null && place != "/"; place = Path.GetDirectoryName(place))
            _profile.AppendLine($"  (literal {EscapePath(place)})");
        _profile.AppendLine(")");
    }

    /// <summary>The path without links, as the system has it when it asks the profile: on macOS /var and /tmp are links.</summary>
    private static string RealPath(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(path) is not { } parent)
            return path;
        path = Path.Combine(RealPath(parent), Path.GetFileName(path));
        return Directory.ResolveLinkTarget(path, returnFinalTarget: true) is { } target ? RealPath(target.FullName) : path;
    }

    private void AddGuiSessionRules()
    {
        _profile.AppendLine();
        _profile.AppendLine("; GUI session (AppKit): window server, system services, GPU; files stay confined above");
        _profile.AppendLine("(allow mach-lookup)");
        _profile.AppendLine("(allow mach-register)");
        _profile.AppendLine("(allow iokit-open)");
        _profile.AppendLine("(allow file-ioctl)");
        _profile.AppendLine("(allow user-preference-write)");
        _profile.AppendLine("(allow distributed-notification-post)");
        _profile.AppendLine("(allow process-info*)");
        _profile.AppendLine("(allow sysctl-read)");
        _profile.AppendLine("(deny appleevent-send)");
    }

    private void AddConfiguredMachLookupRules()
    {
        if (_allowedMachLookups.Count == 0)
            return;

        _profile.AppendLine();
        _profile.AppendLine("; Configured Mach lookup rules");

        if (_allowedMachLookups.Contains("*"))
        {
            _profile.AppendLine("(allow mach-lookup)");
            return;
        }

        AddMachNames("(allow mach-lookup", _allowedMachLookups);
    }

    private void AddAppRules()
    {
        if (_ownPorts.Count > 0)
        {
            _profile.AppendLine();
            _profile.AppendLine("; Ports of its own");
            foreach (int port in _ownPorts.Order())
            {
                _profile.AppendLine($"(allow network-bind network-inbound (local ip \"localhost:{port}\"))");
                _profile.AppendLine($"(allow network-outbound (remote ip \"localhost:{port}\"))");
            }
        }

        if (_apps == SandboxApps.None)
            return;
        _profile.AppendLine();
        _profile.AppendLine("; Apps");
        _profile.AppendLine("(allow mach-lookup (global-name \"com.apple.coreservices.launchservicesd\"))");
        // How the machine is connected; asked again every second while it is refused. Changing it needs an administrator.
        _profile.AppendLine("(allow mach-lookup (global-name \"com.apple.SystemConfiguration.configd\"))");
        _profile.AppendLine("(allow sysctl-read)");
        if (_apps != SandboxApps.WithWindows)
            return;
        _profile.AppendLine("(allow mach-lookup (global-name \"com.apple.windowserver.active\"))");
        _profile.AppendLine("(allow iokit-open)");
    }

    private void AddMachNames(string rule, IEnumerable<string> names)
    {
        _profile.AppendLine(rule);
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            _profile.AppendLine(name.EndsWith(".*", StringComparison.Ordinal)
                ? $"  (global-name-prefix \"{name[..^1]}\")"
                : $"  (global-name \"{name}\")");
        }
        _profile.AppendLine(")");
    }

    private void AddAllowRule(string operation, string path)
    {
        if (GlobToRegex.ContainsGlobChars(path))
        {
            var regex = GlobToRegex.ConvertAndEscape(path);
            _profile.AppendLine($"(allow {operation}");
            _profile.AppendLine($"  (regex #\"{regex}\")");
            _profile.AppendLine($"  (with message \"{_logTag}\"))");
        }
        else
        {
            _profile.AppendLine($"(allow {operation}");
            _profile.AppendLine($"  (subpath {EscapePath(path)})");
            _profile.AppendLine($"  (with message \"{_logTag}\"))");
        }
    }

    private void AddDenyRule(string operation, string path)
    {
        if (GlobToRegex.ContainsGlobChars(path))
        {
            var regex = GlobToRegex.ConvertAndEscape(path);
            _profile.AppendLine($"(deny {operation}");
            _profile.AppendLine($"  (regex #\"{regex}\")");
            _profile.AppendLine($"  (with message \"{_logTag}\"))");
        }
        else
        {
            _profile.AppendLine($"(deny {operation}");
            _profile.AppendLine($"  (subpath {EscapePath(path)})");
            _profile.AppendLine($"  (with message \"{_logTag}\"))");
        }
    }

    private static string EscapePath(string path)
    {
        // Seatbelt string literals use the same escaping needed for JSON strings.
        return $"\"{System.Text.Json.JsonEncodedText.Encode(path)}\"";
    }
}
