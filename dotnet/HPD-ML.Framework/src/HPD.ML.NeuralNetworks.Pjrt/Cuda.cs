namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// The few calls of NVIDIA's runtime compiler (NVRTC) and driver that run a user's CUDA kernel on the stream that XLA
/// gives. Both libraries are loaded when a kernel is first run, so nothing needs them until then.
/// </summary>
internal static unsafe class Cuda
{
    /// <summary>The compiler's library, or a folder that has it.</summary>
    public const string CompilerPath = "HPD_ML_NVRTC";

    /// <summary>The name of the function in a user's source.</summary>
    public const string EntryPoint = "kernel";

    private static readonly Once<nint> Compiler = new();
    private static nint LoadCompiler() => Load(CompilerPath, ["libnvrtc.so.12", "libnvrtc.so.13", "libnvrtc.so"],
        "NVIDIA's runtime compiler. 'pip install jax[cuda12]' brings it");
    private static readonly Once<nint> Driver = new();
    private static nint LoadDriver() => Load(null, ["libcuda.so.1", "nvcuda.dll"], "NVIDIA's driver");

    /// <summary>Folders where the compiler is looked for, beside those the system looks in.</summary>
    public static readonly List<string> Folders = [];

    private static readonly ConcurrentDictionary<(string Source, int Arch), byte[]> Compiled = new();
    private static readonly ConcurrentDictionary<(nint Context, string Source), nint> Loaded = new();

    private static nint Load(string? variable, string[] names, string what)
    {
        nint handle;
        if (variable is not null && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } named)
        {
            foreach (var path in names.Select(n => Path.Combine(named, n)).Prepend(named))
                if (NativeLibrary.TryLoad(path, out handle))
                    return handle;
            throw new DllNotFoundException($"{variable} is '{named}', where there is none of {string.Join(", ", names)}.");
        }
        foreach (var path in Folders.SelectMany(f => names.Select(n => Path.Combine(f, n))).Concat(names))
            if (NativeLibrary.TryLoad(path, out handle))
                return handle;
        throw new DllNotFoundException($"An operation with CUDA code needs {what}, which was not found ({string.Join(", ", names)}).");
    }

    private static nint Export(nint library, string name) => NativeLibrary.GetExport(library, name);

    /// <summary>The PTX of a source for a GPU of this compute capability, such as 75 for 7.5, or 0 for any.</summary>
    public static byte[] Compile(string name, string source, int arch)
        => Compiled.GetOrAdd((source, arch), key =>
        {
            var create = (delegate* unmanaged[Cdecl]<nint*, byte*, byte*, int, byte**, byte**, int>)Export(Compiler.Get(LoadCompiler), "nvrtcCreateProgram");
            var compile = (delegate* unmanaged[Cdecl]<nint, int, byte**, int>)Export(Compiler.Get(LoadCompiler), "nvrtcCompileProgram");
            var logSize = (delegate* unmanaged[Cdecl]<nint, nuint*, int>)Export(Compiler.Get(LoadCompiler), "nvrtcGetProgramLogSize");
            var log = (delegate* unmanaged[Cdecl]<nint, byte*, int>)Export(Compiler.Get(LoadCompiler), "nvrtcGetProgramLog");
            var ptxSize = (delegate* unmanaged[Cdecl]<nint, nuint*, int>)Export(Compiler.Get(LoadCompiler), "nvrtcGetPTXSize");
            var ptx = (delegate* unmanaged[Cdecl]<nint, byte*, int>)Export(Compiler.Get(LoadCompiler), "nvrtcGetPTX");
            var destroy = (delegate* unmanaged[Cdecl]<nint*, int>)Export(Compiler.Get(LoadCompiler), "nvrtcDestroyProgram");

            nint program;
            fixed (byte* text = Utf8(key.Source), file = "kernel.cu"u8, standard = "-std=c++17"u8,
                target = Utf8($"--gpu-architecture=compute_{key.Arch}"))
            {
                Ok(create(&program, text, file, 0, null, null), "start the compiler");
                try
                {
                    byte** options = stackalloc byte*[2] { standard, target };
                    int result = compile(program, key.Arch == 0 ? 1 : 2, options);
                    if (result != 0)
                    {
                        nuint length;
                        logSize(program, &length);
                        var said = new byte[(int)length + 1];
                        fixed (byte* into = said)
                            log(program, into);
                        throw new ArgumentException($"The CUDA code of {name} does not compile:\n{Encoding.UTF8.GetString(said).TrimEnd('\0', '\n')}");
                    }
                    nuint size;
                    Ok(ptxSize(program, &size), "read what was compiled");
                    var made = new byte[(int)size];
                    fixed (byte* into = made)
                        Ok(ptx(program, into), "read what was compiled");
                    return made;
                }
                finally
                {
                    Ok(destroy(&program), "end the compiler");
                }
            }
        });

    /// <summary>Puts one launch of a kernel on a stream. It does not wait: XLA goes on on the same stream after it.</summary>
    /// <param name="arguments">The address of each argument's value, in the order of the kernel's parameters.</param>
    public static void Launch(string name, string source, nint stream, uint blocks, uint threadsPerBlock, void** arguments)
    {
        // The handler may be on a thread that has no context yet: the stream says which is meant.
        var contextOf = (delegate* unmanaged[Cdecl]<nint, nint*, int>)Export(Driver.Get(LoadDriver), "cuStreamGetCtx");
        var makeCurrent = (delegate* unmanaged[Cdecl]<nint, int>)Export(Driver.Get(LoadDriver), "cuCtxSetCurrent");
        nint context;
        Ok(contextOf(stream, &context), "find the GPU's context");
        Ok(makeCurrent(context), "use the GPU's context");

        nint function = Loaded.GetOrAdd((context, source), _ =>
        {
            var deviceOf = (delegate* unmanaged[Cdecl]<int*, int>)Export(Driver.Get(LoadDriver), "cuCtxGetDevice");
            var attribute = (delegate* unmanaged[Cdecl]<int*, int, int, int>)Export(Driver.Get(LoadDriver), "cuDeviceGetAttribute");
            var loadData = (delegate* unmanaged[Cdecl]<nint*, byte*, int>)Export(Driver.Get(LoadDriver), "cuModuleLoadData");
            var getFunction = (delegate* unmanaged[Cdecl]<nint*, nint, byte*, int>)Export(Driver.Get(LoadDriver), "cuModuleGetFunction");
            const int major = 75, minor = 76;
            int device, high, low;
            Ok(deviceOf(&device), "find the GPU");
            Ok(attribute(&high, major, device), "ask what the GPU can do");
            Ok(attribute(&low, minor, device), "ask what the GPU can do");

            nint module, found;
            fixed (byte* code = Compile(name, source, high * 10 + low), entry = "kernel"u8)
            {
                Ok(loadData(&module, code), $"load the CUDA code of {name}");
                if (getFunction(&found, module, entry) != 0)
                    throw new ArgumentException(
                        $"The CUDA code of {name} has no function '{EntryPoint}'. Declare it as 'extern \"C\" __global__ void {EntryPoint}(...)'.");
            }
            return found;
        });

        var launch = (delegate* unmanaged[Cdecl]<nint, uint, uint, uint, uint, uint, uint, uint, nint, void**, void**, int>)
            Export(Driver.Get(LoadDriver), "cuLaunchKernel");
        Ok(launch(function, blocks, 1, 1, threadsPerBlock, 1, 1, 0, stream, arguments, null), $"run the CUDA code of {name}");
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

    private static void Ok(int code, string doing)
    {
        if (code != 0)
            throw new InvalidOperationException($"CUDA could not {doing}: error {code}.");
    }
}
