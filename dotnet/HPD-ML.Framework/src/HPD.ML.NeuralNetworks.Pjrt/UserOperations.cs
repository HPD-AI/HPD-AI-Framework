namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// How a program compiled by XLA calls the C# of a <see cref="TensorOperation"/>: one handler for all of them, registered
/// with the plugin, and each call of a program says which operation it is.
///
/// A program names an operation by a number of this process. A saved program is only taken for a step whose text is the
/// same, numbers included, so it calls what this run means by them.
///
/// Where several devices run a program, a failure is not told to XLA: the others would wait among devices for the one
/// that stopped, and XLA then ends the process. The program goes on instead, and what it gave is thrown away.
/// </summary>
internal static unsafe class UserOperations
{
    public const string Handler = "hpd_user";

    private static readonly ConcurrentDictionary<long, UserOperation> ById = new();
    private static readonly ConditionalWeakTable<UserOperation, StrongBox<long>> Ids = [];
    private static long _last;

    // Offsets in the structs of xla/ffi/api/c_api.h, in a 64-bit process. The C# conformance tests run through all of them.
    private const int FrameExtension = 8, FrameApi = 16, FrameStage = 32, FrameArguments = 40, FrameResults = 80, FrameAttributes = 120;
    private const int ExecuteStage = 3, MetadataExtension = 1, InvalidArgument = 3, Internal = 13, Float32 = 11;

    // Of the one program among devices that runs now: PjrtLibrary runs them one at a time.
    private static string? _refused;

    /// <summary>Why a call failed in the program among devices that ran last, or null; and forgets it.</summary>
    public static string? TakeRefusal() => Interlocked.Exchange(ref _refused, null);

    /// <summary>The number by which a program names this operation.</summary>
    public static long Id(UserOperation operation)
        => Ids.GetValue(operation, static made =>
        {
            long id = Interlocked.Increment(ref _last);
            ById[id] = made;
            return new(id);
        }).Value;

    public static nint OnProcessor => (nint)(delegate* unmanaged[Cdecl]<byte*, nint>)&CallProcessor;

    public static nint OnGpu => (nint)(delegate* unmanaged[Cdecl]<byte*, nint>)&CallGpu;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint CallProcessor(byte* frame) => Answer(frame, gpu: false);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint CallGpu(byte* frame) => Answer(frame, gpu: true);

    private static nint Answer(byte* frame, bool gpu)
    {
        // No exception may go out to the plugin.
        try
        {
            // XLA first asks the handler which version of the interface it was written for: that of the plugin will do.
            byte* extension = *(byte**)(frame + FrameExtension);
            if (extension != null && *(int*)(extension + 8) == MetadataExtension)
            {
                byte* metadata = *(byte**)(extension + 24), api = *(byte**)(frame + FrameApi);
                *(int*)(metadata + 24) = *(int*)(api + 32);
                *(int*)(metadata + 28) = *(int*)(api + 36);
                *(uint*)(metadata + 32) = 0;
                return 0;
            }
            if (*(int*)(frame + FrameStage) == ExecuteStage)
                Run(frame, gpu);
            return 0;
        }
        catch (ArgumentException refused)
        {
            return Error(frame, refused.Message, InvalidArgument);
        }
        catch (Exception unexpected)
        {
            return Error(frame, $"{unexpected.GetType().Name}: {unexpected.Message}", Internal);
        }
    }

    /// <summary>The operation that a call is for, the memory of its values and the size of each named axis.</summary>
    private static void Run(byte* frame, bool gpu)
    {
        // One setting, the number of the operation.
        byte* setting = **(byte***)(frame + FrameAttributes + 40);
        long named = **(long**)(setting + 8), id = Math.Abs(named);
        bool among = named < 0;
        if (!ById.TryGetValue(id, out var operation))
            throw new InvalidOperationException($"There is no operation with the number {id} in this process.");

        var shape = operation.Shape;
        byte** arguments = *(byte***)(frame + FrameArguments + 32);
        byte* result = **(byte***)(frame + FrameResults + 32);
        Span<int> sizes = stackalloc int[shape.Names.Length];
        nint* data = stackalloc nint[4];
        int* lengths = stackalloc int[4];
        for (int i = 0; i < 4; i++)
            (data[i], lengths[i]) = (0, 0);
        for (int i = 0; i < shape.Inputs.Length; i++)
        {
            byte* buffer = arguments[i];
            if (*(int*)(buffer + 16) != Float32 || *(long*)(buffer + 32) != shape.Inputs[i].Length)
                throw new ArgumentException($"{operation.Name} was given a value that is not as its shape says.");
            long* dims = *(long**)(buffer + 40);
            long length = 1;
            for (int d = 0; d < shape.Inputs[i].Length; d++)
            {
                sizes[shape.Names.IndexOf(shape.Inputs[i][d])] = checked((int)dims[d]);
                length *= dims[d];
            }
            (data[i], lengths[i]) = (*(nint*)(buffer + 24), checked((int)length));
        }
        nint made = *(nint*)(result + 24);

        int count = 1;
        foreach (char axis in shape.Result)
            count = checked(count * sizes[shape.Names.IndexOf(axis)]);
        try
        {
            if (gpu)
                Launch(frame, operation, data, made, sizes);
            else
                operation.Cpu(new OperationCall(
                    new((float*)data[0], lengths[0]), new((float*)data[1], lengths[1]),
                    new((float*)data[2], lengths[2]), new((float*)data[3], lengths[3]),
                    new((float*)made, count), shape.Names, sizes));
        }
        catch (Exception failed) when (among)
        {
            Interlocked.CompareExchange(
                ref _refused, failed is ArgumentException ? failed.Message : $"{failed.GetType().Name}: {failed.Message}", null);
            if (!gpu)
                new Span<float>((float*)made, count).Clear();
        }
    }

    private static void Launch(byte* frame, UserOperation operation, nint* inputs, nint output, ReadOnlySpan<int> sizes)
    {
        var code = operation.Cuda!;
        var shape = operation.Shape;

        // XLA_FFI_Stream_Get: the CUDA stream that this program runs on.
        byte* api = *(byte**)(frame + FrameApi);
        var get = (delegate* unmanaged[Cdecl]<byte*, nint>)*(nint*)(api + 80);
        byte* asked = stackalloc byte[32];
        new Span<byte>(asked, 32).Clear();
        *(nuint*)asked = 32;
        *(nint*)(asked + 16) = *(nint*)(frame + 24);
        if (get(asked) != 0)
            throw new InvalidOperationException("XLA gave no CUDA stream.");
        nint stream = *(nint*)(asked + 24);

        // The addresses of the values: each input, the output, then each size.
        int values = shape.Inputs.Length + 1;
        nint* pointers = stackalloc nint[values];
        for (int i = 0; i < shape.Inputs.Length; i++)
            pointers[i] = inputs[i];
        pointers[values - 1] = output;
        int* numbers = stackalloc int[sizes.Length];
        void** parameters = stackalloc void*[values + sizes.Length];
        for (int i = 0; i < values; i++)
            parameters[i] = pointers + i;
        for (int i = 0; i < sizes.Length; i++)
        {
            numbers[i] = sizes[i];
            parameters[values + i] = numbers + i;
        }

        long threads = 1;
        foreach (char axis in code.Threads)
            threads = checked(threads * sizes[shape.Names.IndexOf(axis)]);
        Cuda.Launch(operation.Name, code.Source, stream, checked((uint)((threads + code.Group - 1) / code.Group)), (uint)code.Group, parameters);
    }

    private static nint Error(byte* frame, string message, int code)
    {
        byte* api = *(byte**)(frame + FrameApi);
        var create = (delegate* unmanaged[Cdecl]<byte*, nint>)*(nint*)(api + 48);
        nint text = Marshal.StringToCoTaskMemUTF8(message);
        byte* arguments = stackalloc byte[32];
        new Span<byte>(arguments, 32).Clear();
        *(nuint*)arguments = 28;
        *(nint*)(arguments + 16) = text;
        *(int*)(arguments + 24) = code;
        nint error = create(arguments); // which copies the message
        Marshal.FreeCoTaskMem(text);
        return error;
    }
}
