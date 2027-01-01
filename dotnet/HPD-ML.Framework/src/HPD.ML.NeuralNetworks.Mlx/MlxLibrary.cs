namespace HPD.ML.NeuralNetworks.Mlx;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using HPD.ML.NeuralNetworks.Mlx.Native;
using static HPD.ML.NeuralNetworks.Mlx.Native.MlxMethods;

/// <summary>Work that is done on the thread of MLX.</summary>
internal interface IMlxJob
{
    void Do();
}

/// <summary>
/// MLX as this process has it: the library, the device, and the one thread that calls into it. MLX's streams and its
/// compiled programs belong to the thread that made them, so every call goes through <see cref="Run(IMlxJob)"/>, and
/// callers take turns.
/// </summary>
internal sealed unsafe class MlxLibrary
{
    /// <summary>Names the C interface of MLX (libmlxc), or its folder. Without it, the one in this package is used.</summary>
    public const string Where = "HPD_ML_MLX";

    private static readonly Lock Loading = new();
    private static MlxLibrary? _loaded;
    private static nint _handle;

    [ThreadStatic] private static string? _error;

    private readonly Lock _turn = new();
    private readonly AutoResetEvent _go = new(false), _done = new(false);
    private readonly ConcurrentQueue<(nint Handle, bool Closure)> _unused = new();
    private readonly Thread _thread;
    private IMlxJob? _job;
    private ExceptionDispatchInfo? _failed;

    /// <summary>Where operations run.</summary>
    public mlx_stream_ Stream;

    /// <summary>A stream of the CPU, for what a graphics processor does in no fixed order.</summary>
    public mlx_stream_ Cpu;

    public bool Gpu { get; private set; }

    public string Version { get; private set; } = "";

    private MlxLibrary()
    {
        _thread = new Thread(Work) { IsBackground = true, Name = "HPD ML MLX" };
        _thread.Start();
    }

    /// <param name="named">The library or its folder, or null for what <see cref="Where"/> or the package gives.</param>
    public static MlxLibrary Load(string? named = null)
    {
        named ??= Environment.GetEnvironmentVariable(Where) is { Length: > 0 } set ? set : null;
        lock (Loading)
        {
            if (_loaded is not null && named is null)
                return _loaded;
            nint handle = Open(named);
            // A process has one MLX.
            if (_loaded is not null)
                return handle == _handle
                    ? _loaded
                    : throw new InvalidOperationException($"MLX is loaded already, and cannot be taken from {named} as well.");
            if (_handle == 0)
            {
                _handle = handle;
                NativeLibrary.SetDllImportResolver(typeof(MlxLibrary).Assembly, (name, _, _) => name == "mlxc" ? _handle : 0);
            }
            var library = new MlxLibrary();
            library.Run(() => library.Start(named is not null));
            return _loaded = library;
        }
    }

    private static nint Open(string? named)
    {
        string file = OperatingSystem.IsMacOS() ? "libmlxc.dylib" : "libmlxc.so";
        if (named is not null)
        {
            string path = Directory.Exists(named) ? Path.Combine(named, file) : named;
            if (!File.Exists(path))
                throw new DllNotFoundException($"MLX cannot be loaded: there is no {path}, which {Where} or the caller names.");
            return NativeLibrary.Load(path);
        }
        return NativeLibrary.TryLoad(file, typeof(MlxLibrary).Assembly, null, out nint handle)
            ? handle
            : throw new DllNotFoundException(
                $"MLX cannot be loaded: {file} is not there. The package HPD-ML-NeuralNetworks-Mlx has it for Apple silicon " +
                $"(osx-arm64, macOS 14 or newer) only. Elsewhere, {Where} must name one.");
    }

    private void Start(bool named)
    {
        mlx_set_error_handler(&Keep, null, null);
        var text = mlx_string_new();
        Check(mlx_version(&text), "read the version");
        Version = Marshal.PtrToStringUTF8((nint)mlx_string_data(text)) ?? "";
        mlx_string_free(text);
        if (!System.Version.TryParse(Version.Split('-', '+', ' ')[0].Split(".dev")[0], out var version)
            || version < System.Version.Parse(MlxHeader.LibraryVersion))
            throw new NotSupportedException(
                $"This MLX is version {Version}, but {MlxHeader.LibraryVersion} or newer is needed.");

        bool metal = false;
        Check(mlx_metal_is_available(&metal), "look for a graphics processor");
        // The CPU is only used by a library that was named: nobody should train on a CPU without knowing.
        if (!metal && !named)
            throw new InvalidOperationException(
                "MLX finds no graphics processor (Metal). The package HPD-ML-NeuralNetworks-Mlx runs on one only. " +
                "Remove it to use the built-in engine.");
        Gpu = metal;
        var device = mlx_device_new_type(metal ? mlx_device_type_.MLX_GPU : mlx_device_type_.MLX_CPU, 0);
        var cpu = mlx_device_new_type(mlx_device_type_.MLX_CPU, 0);
        Check(mlx_set_default_device(device), "choose the device");
        Stream = mlx_stream_new_device(device);
        Cpu = mlx_stream_new_device(cpu);
        mlx_device_free(device);
        mlx_device_free(cpu);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Keep(sbyte* message, void* data) => _error ??= Marshal.PtrToStringUTF8((nint)message);

    /// <summary>
    /// The most bytes that MLX's arrays have taken at once since the last time this was asked to start again, for the tests.
    /// </summary>
    internal static unsafe long PeakMemory(bool restart = false)
    {
        nuint peak;
        Check(mlx_get_peak_memory(&peak), "read the memory");
        if (restart)
            Check(mlx_reset_peak_memory(), "count memory");
        return (long)peak;
    }

    /// <summary>
    /// The bytes of arrays above which MLX waits for what runs, and lets go of what that held, before it goes on; for the
    /// tests. Gives the limit from before.
    /// </summary>
    internal static unsafe long MemoryLimit(long bytes)
    {
        nuint before;
        Check(mlx_set_memory_limit(&before, (nuint)bytes), "limit the memory");
        return (long)Math.Min((ulong)before, long.MaxValue);
    }

    /// <summary>Throws what MLX said, if a call did not succeed.</summary>
    public static void Check(int status, string what)
    {
        if (status == 0)
            return;
        string message = _error ?? "no reason given";
        _error = null;
        throw new InvalidOperationException($"MLX could not {what}: {message}");
    }

    public void Run(IMlxJob job)
    {
        if (Thread.CurrentThread == _thread)
        {
            job.Do();
            return;
        }
        lock (_turn)
        {
            _job = job;
            _go.Set();
            _done.WaitOne();
            var failed = _failed;
            (_job, _failed) = (null, null);
            failed?.Throw();
        }
    }

    public void Run(Action action) => Run(new Once(action));

    private sealed class Once(Action action) : IMlxJob
    {
        public void Do() => action();
    }

    private void Work()
    {
        while (true)
        {
            _go.WaitOne();
            try
            {
                while (_unused.TryDequeue(out var unused))
                    if (unused.Closure)
                        mlx_closure_free(new mlx_closure_ { ctx = (void*)unused.Handle });
                    else
                        mlx_array_free(new mlx_array_ { ctx = (void*)unused.Handle });
                _error = null;
                _job!.Do();
            }
            catch (Exception error)
            {
                _failed = ExceptionDispatchInfo.Capture(error);
            }
            _done.Set();
        }
    }

    // What a finalizer or another thread lets go of is freed before the next job.
    public void Discard(mlx_array_ array)
    {
        if (array.ctx != null)
            _unused.Enqueue(((nint)array.ctx, false));
    }

    public void Discard(mlx_closure_ closure) => _unused.Enqueue(((nint)closure.ctx, true));
}
