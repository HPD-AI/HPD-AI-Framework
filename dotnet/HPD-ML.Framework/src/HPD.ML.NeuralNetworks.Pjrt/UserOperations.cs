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

    /// <summary>The number by which a program names this operation.</summary>
    public static long Id(UserOperation operation)
        => Ids.GetValue(operation, static made =>
        {
            long id = Interlocked.Increment(ref _last);
            ById[id] = made;
            return new(id);
        }).Value;

    public static nint Address => (nint)(delegate* unmanaged[Cdecl]<byte*, nint>)&Call;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Call(byte* frame)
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
                Run(frame);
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

    private static void Run(byte* frame)
    {
        // One setting, the number of the operation.
        byte* setting = **(byte***)(frame + FrameAttributes + 40);
        long id = **(long**)(setting + 8);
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
        int made = 1;
        foreach (char axis in shape.Result)
            made = checked(made * sizes[shape.Names.IndexOf(axis)]);

        operation.Cpu(new OperationCall(
            new((float*)data[0], lengths[0]), new((float*)data[1], lengths[1]), new((float*)data[2], lengths[2]), new((float*)data[3], lengths[3]),
            new(*(float**)(result + 24), made), shape.Names, sizes));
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
