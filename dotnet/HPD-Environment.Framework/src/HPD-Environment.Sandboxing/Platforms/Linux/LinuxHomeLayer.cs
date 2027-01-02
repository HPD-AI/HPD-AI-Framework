using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using HPD.Environment.Sandboxing.Security;
using Microsoft.Extensions.Logging;

namespace HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>
/// The home folder of one sandbox: what it reads is the user's, and what it writes is its own and goes with it. <c>hpd-sandbox-init</c> keeps
/// the layer mounted that does this, in a mount namespace which each command of the sandbox enters.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class LinuxHomeLayer
{
    private const string FolderPrefix = "hpd-home-";
    private const string LockName = "lock";

    // On the disk, where /tmp is often memory, and caches are large. No sandbox sees this folder, because each has one of its own.
    private const string Storage = "/var/tmp";

    // Where a layer cannot be kept there, as on a disk that is itself a layer. Every sandbox has its own of this too.
    private const string OtherStorage = "/tmp";
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EndLimit = TimeSpan.FromSeconds(2);

    private static readonly ConcurrentDictionary<string, Lazy<Task<LinuxHomeLayer?>>> Layers = new(StringComparer.Ordinal);

    private readonly Process _holder;
    private readonly FileStream _lock;
    private readonly string _folder, _process, _device;

    private LinuxHomeLayer(Process holder, FileStream @lock, string folder, string home, string process, string device)
    {
        (_holder, _lock, _folder, _process, _device) = (holder, @lock, folder, process, device);
        Home = home;
    }

    /// <summary>The home folder, without links in its path.</summary>
    public string Home { get; }

    /// <summary>Where the layer is for a command that entered its namespace (<see cref="Enter"/>).</summary>
    public string Layer => LayerIn(_folder);

    /// <summary>
    /// The layer of the sandbox that owns these temporary files, made when it is first asked for. Null where there can be none; the home folder
    /// then can only be read.
    /// </summary>
    public static async Task<LinuxHomeLayer?> OfAsync(
        string owner, LinuxSandboxHost host, string init, ILogger? logger, CancellationToken cancellationToken) =>
        await Layers.GetOrAdd(owner, _ => new(() => StartAsync(host, init, logger))).Value.WaitAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Deletes what the sandbox wrote. None of its commands may run any more.</summary>
    public static void Delete(string owner)
    {
        if (!Layers.TryRemove(owner, out var layer) || !layer.IsValueCreated)
            return;
        // It ends by itself after StartLimit at the latest.
        layer.Value.GetAwaiter().GetResult()?.Close();
    }

    /// <summary>The mounts inside the home folder, which a layer does not show. The outermost ones, because they bring the others.</summary>
    public IReadOnlyList<string> MountsInside() => MountsIn(Home, File.ReadLines("/proc/self/mountinfo"));

    internal static IReadOnlyList<string> MountsIn(string folder, IEnumerable<string> mounts)
    {
        var inside = new List<string>();
        foreach (string path in mounts
            .Select(static line => line.Split(' '))
            .Where(static fields => fields.Length > 4)
            .Select(static fields => Unescape(fields[4]))
            .Where(path => path.StartsWith(folder + "/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal))
        {
            if (!inside.Any(outer => path == outer || path.StartsWith(outer + "/", StringComparison.Ordinal)))
                inside.Add(path);
        }
        return inside;
    }

    /// <summary>The command, started where the layer is.</summary>
    public PreparedSandboxCommand Enter(PreparedSandboxCommand command, string init) =>
        command with { FileName = init, ArgumentList = ["--with-home", _process, _device, Layer, command.FileName, .. command.ArgumentList] };

    /// <summary>The folder without links in its path, or null when it is none that a sandbox can use.</summary>
    internal static string? FindHome(string? home)
    {
        if (string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home) || !Directory.Exists(home))
            return null;
        string path = PathNormalizer.Normalize(home, resolveSymlinks: true).TrimEnd('/');
        // A sandbox has its own /tmp and /var/tmp, and can write there.
        return path.Length == 0 || new[] { Storage, OtherStorage }.Any(own => path == own || path.StartsWith(own + "/", StringComparison.Ordinal)) ? null : path;
    }

    private static async Task<LinuxHomeLayer?> StartAsync(LinuxSandboxHost host, string init, ILogger? logger)
    {
        if (FindHome(host.Home) is not { } home)
            return null;
        _ = Task.Run(DeleteAbandoned);
        var reasons = new List<string>();
        foreach (string storage in new[] { Storage, OtherStorage })
        {
            // Ubuntu from 26.04 lets bubblewrap mount, and nothing it starts. An older bubblewrap (before 0.11) cannot make a layer.
            foreach (bool byBubblewrap in new[] { true, false })
            {
                try
                {
                    return await StartAsync(host, init, home, storage, byBubblewrap).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or System.ComponentModel.Win32Exception)
                {
                    reasons.Add($"{storage}: {error.Message}");
                }
            }
        }

        // Root on an ordinary host may do it. For anyone else the kernel does not let a mount be taken away from what is under it.
        if (MountsIn(home, File.ReadLines("/proc/self/mountinfo")) is [_, ..] mounts)
            reasons.Insert(0, $"Something else is mounted inside it, which Linux does not allow here: {string.Join(", ", mounts)}");
        logger?.LogWarning(
            "The home folder {Home} can only be read in this sandbox, because no layer could be made over it. {Reasons}", home, string.Join("; ", reasons));
        return null;
    }

    private static async Task<LinuxHomeLayer> StartAsync(LinuxSandboxHost host, string init, string home, string storage, bool byBubblewrap)
    {
        var (folder, @lock) = CreateFolder(home, storage);
        Process? holder = null;
        try
        {
            holder = Process.Start(Holder(host, init, home, folder, byBubblewrap))!;
            var errors = holder.StandardError.ReadToEndAsync();
            string? answer = await holder.StandardOutput.ReadLineAsync().WaitAsync(StartLimit).ConfigureAwait(false);
            if (answer?.Split(' ') is [var process, var device])
                return new LinuxHomeLayer(holder, @lock, folder, home, process, device);
            throw new IOException((await errors.WaitAsync(StartLimit).ConfigureAwait(false)).Trim());
        }
        catch
        {
            End(holder);
            DeleteFolder(folder);
            @lock.Dispose();
            throw;
        }
    }

    private static ProcessStartInfo Holder(LinuxSandboxHost host, string init, string home, string folder, bool byBubblewrap)
    {
        // Root needs no user namespace, and in one it would lose its rights to the files of others. In a container it has no other way.
        string[] user = host.InContainer || !System.Environment.IsPrivilegedProcess ? ["--unshare-user"] : [];
        var start = host.StartBubblewrap(
        [
            // Not ended with the thread that starts it, which is anyone's, but with its input.
            .. user, "--new-session", "--cap-drop", "ALL", "--dev-bind", "/", "/", "--chdir", "/",
            .. byBubblewrap
                ? (string[])["--overlay-src", home, "--overlay", ChangesIn(folder), WorkIn(folder), LayerIn(folder), "--", init, "--hold-home", LayerIn(folder)]
                : ["--cap-add", "CAP_SYS_ADMIN", "--cap-add", "CAP_DAC_OVERRIDE", "--",
                    init, "--hold-home", home, ChangesIn(folder), WorkIn(folder), LayerIn(folder)],
        ], forOwner: false);
        return new ProcessStartInfo(start.FileName, start.ArgumentList)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
        };
    }

    private static string ChangesIn(string folder) => Path.Combine(folder, "changes");

    private static string WorkIn(string folder) => Path.Combine(folder, "work");

    private static string LayerIn(string folder) => Path.Combine(folder, "layer");

    private static (string Folder, FileStream Lock) CreateFolder(string home, string storage)
    {
        const UnixFileMode Own = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        string folder = Path.Combine(storage, FolderPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder, Own);
        try
        {
            var @lock = new FileStream(Path.Combine(folder, LockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            foreach (string path in new[] { ChangesIn(folder), WorkIn(folder), LayerIn(folder) })
                Directory.CreateDirectory(path, Own);
            // The layer has the rights of this one.
            File.SetUnixFileMode(ChangesIn(folder), File.GetUnixFileMode(home) | Own);
            return (folder, @lock);
        }
        catch
        {
            DeleteFolder(folder);
            throw;
        }
    }

    /// <summary>Deletes what applications left that were ended before they could. Nobody holds the lock of those.</summary>
    private static void DeleteAbandoned()
    {
        foreach (string storage in new[] { Storage, OtherStorage })
        {
            string[] folders;
            try { folders = Directory.GetDirectories(storage, FolderPrefix + "*"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (string folder in folders)
            {
                try
                {
                    using (new FileStream(Path.Combine(folder, LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        DeleteFolder(folder);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // In use, another user's, or just being made.
                }
            }
        }
    }

    private void Close()
    {
        End(_holder);
        DeleteFolder(_folder);
        _lock.Dispose();
    }

    private static void End(Process? holder)
    {
        if (holder is null)
            return;
        using (holder)
        {
            try { holder.StandardInput.Close(); }
            catch (IOException) { }
            // Its output ends with it. The helper in a container does not hear of its children's ends, so the process cannot be waited for.
            if (Task.WhenAny(holder.StandardOutput.ReadToEndAsync(), Task.Delay(EndLimit)).GetAwaiter().GetResult() is not Task<string>)
                holder.Kill(entireProcessTree: true);
        }
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            MakeDeletable(new DirectoryInfo(folder));
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Programs make folders that nobody may write to, as Go does with what it downloads, and the kernel one that nobody may open.</summary>
    private static void MakeDeletable(DirectoryInfo folder)
    {
        const UnixFileMode Needed = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if ((folder.UnixFileMode & Needed) != Needed)
            folder.UnixFileMode |= Needed;
        foreach (var inside in folder.EnumerateDirectories().Where(static inside => inside.LinkTarget is null))
            MakeDeletable(inside);
    }

    /// <summary>The kernel writes a space, a tab, a line end and a backslash in a path as three octal digits.</summary>
    private static string Unescape(string path)
    {
        if (!path.Contains('\\', StringComparison.Ordinal))
            return path;
        byte[] bytes = Encoding.UTF8.GetBytes(path);
        var plain = new List<byte>(bytes.Length);
        for (int at = 0; at < bytes.Length; at++)
        {
            bool escaped = bytes[at] == '\\' && at + 3 < bytes.Length;
            plain.Add(escaped ? (byte)((bytes[at + 1] - '0') * 64 + (bytes[at + 2] - '0') * 8 + bytes[at + 3] - '0') : bytes[at]);
            at += escaped ? 3 : 0;
        }
        return Encoding.UTF8.GetString([.. plain]);
    }
}
