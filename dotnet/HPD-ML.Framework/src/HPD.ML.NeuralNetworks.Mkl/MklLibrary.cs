namespace HPD.ML.NeuralNetworks.Mkl;

using System.Reflection;
using System.Runtime.InteropServices;
using HPD.ML.NeuralNetworks.Mkl.Native;

/// <summary>Finds and loads Intel's library, once. It is not part of this package.</summary>
internal static class MklLibrary
{
    /// <summary>The folder of the library, or the library itself, when it is not where it is looked for.</summary>
    public const string Where = "HPD_ML_MKL";

    private static readonly Lock Loading = new();
    private static nint _library;
    private static volatile bool _loaded;

    public static void Load()
    {
        if (_loaded)
            return;
        lock (Loading)
        {
            if (_loaded)
                return;
            if (_library == 0)
            {
                _library = Find();
                NativeLibrary.SetDllImportResolver(typeof(MklLibrary).Assembly, Resolve);
            }
            Check();
            _loaded = true;
        }
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path) => name == "mkl_rt" ? _library : 0;

    private static nint Find()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()))
            throw new PlatformNotSupportedException(
                $"HPD-ML-NeuralNetworks-Mkl is installed, and Intel MKL only runs on x64 Linux and Windows, not on {RuntimeInformation.RuntimeIdentifier}. Remove the package here.");
        bool windows = OperatingSystem.IsWindows();
        string[] names = windows ? ["mkl_rt.3.dll", "mkl_rt.2.dll"] : ["libmkl_rt.so.3", "libmkl_rt.so.2", "libmkl_rt.so"];
        string threads = windows ? "libiomp5md.dll" : "libiomp5.so";

        // A folder that is named is the only place looked at: another library found instead would go unnoticed.
        if (Environment.GetEnvironmentVariable(Where) is { Length: > 0 } named)
        {
            foreach (var file in File.Exists(named) ? [named] : names.Select(n => Path.Combine(named, n)))
                if (TryLoad(file, threads) is var library && library != 0)
                    return library;
            throw new DllNotFoundException($"{Where} is '{named}', where no Intel MKL library ({string.Join(", ", names)}) can be loaded.");
        }
        foreach (var folder in Folders(windows))
        foreach (var name in names)
            if (File.Exists(Path.Combine(folder, name)) && TryLoad(Path.Combine(folder, name), threads) is var library && library != 0)
                return library;
        // Where the system itself looks.
        foreach (var name in names)
            if (TryLoad(name, threads) is var library && library != 0)
                return library;
        throw new DllNotFoundException(
            $"HPD-ML-NeuralNetworks-Mkl is installed, but Intel MKL ({names[0]}) was not found. " +
            (windows ? "It comes with the NuGet package intelmkl.redist.win-x64. " : "Install it, such as with 'pip install mkl'. ") +
            $"Or set {Where} to the folder that has it.");
    }

    private static IEnumerable<string> Folders(bool windows)
    {
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(AppContext.BaseDirectory, "runtimes", windows ? "win-x64" : "linux-x64", "native");
        // Where Intel's own install, pip and conda put it.
        foreach (var (variable, onWindows) in new[] { ("MKLROOT", "bin"), ("VIRTUAL_ENV", "Library/bin"), ("CONDA_PREFIX", "Library/bin") })
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } root)
                yield return Path.Combine(root, windows ? onWindows : "lib");
        if (!windows)
            yield return "/opt/intel/oneapi/mkl/latest/lib";
    }

    private static nint TryLoad(string file, string threads)
    {
        // MKL's own threads are in a second library, which it asks for by name. Beside it, or wherever the system looks.
        string? folder = Path.GetDirectoryName(file);
        if (string.IsNullOrEmpty(folder) || !NativeLibrary.TryLoad(Path.Combine(folder, threads), out _))
            NativeLibrary.TryLoad(threads, out _);
        return NativeLibrary.TryLoad(file, out var library) ? library : 0;
    }

    private static unsafe void Check()
    {
        MKLVersion version;
        MklMethods.MKL_Get_Version(&version);
        var needed = Version.Parse(MklHeader.LibraryVersion);
        if (new Version(version.MajorVersion, version.UpdateVersion) < needed)
            throw new NotSupportedException(
                $"Intel MKL {version.MajorVersion}.{version.UpdateVersion} was found, and HPD-ML-NeuralNetworks-Mkl needs {needed} or newer.");
    }
}
