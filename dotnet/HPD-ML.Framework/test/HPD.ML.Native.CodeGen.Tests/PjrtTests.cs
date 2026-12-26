using System.Reflection;
using System.Runtime.InteropServices;
using HPD.ML.NeuralNetworks.Pjrt.Native;

namespace HPD.ML.Native.CodeGen.Tests;

/// <summary>Runs only with a PJRT plugin: HPD_ML_PJRT_PLUGIN is its path. Skipped, never passed, without one.</summary>
public sealed class PluginFactAttribute : FactAttribute
{
    public PluginFactAttribute()
    {
        if (!File.Exists(Environment.GetEnvironmentVariable("HPD_ML_PJRT_PLUGIN")))
            Skip = "HPD_ML_PJRT_PLUGIN does not name a PJRT plugin file.";
    }
}

public class PjrtTests
{
    [Fact]
    public void HeaderVersion_IsTheOneOfTheHeader() =>
        Assert.Equal(PjrtHeader.LibraryVersion, $"{PjrtMethods.PJRT_API_MAJOR}.{PjrtMethods.PJRT_API_MINOR}");

    [Fact]
    public void StructSizes_FitTheDeclaredStructs()
    {
        var sizes = typeof(PjrtStructSizes).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotEmpty(sizes);
        foreach (var field in sizes)
        {
            var type = typeof(PjrtStructSizes).Assembly.GetType($"{typeof(PjrtStructSizes).Namespace}.{field.Name}", true)!;
            var declared = (int)typeof(PjrtTests).GetMethod(nameof(SizeOf), BindingFlags.Static | BindingFlags.NonPublic)!
                                                 .MakeGenericMethod(type).Invoke(null, null)!;
            // A STRUCT_SIZE ends at the last field; the struct may only add padding up to the next multiple of 8.
            Assert.True(declared == ((int)field.GetRawConstantValue()! + 7) / 8 * 8,
                        $"{field.Name}: STRUCT_SIZE {field.GetRawConstantValue()}, sizeof {declared}");
        }
    }

    private static unsafe int SizeOf<T>() where T : unmanaged => sizeof(T);

    [PluginFact]
    public unsafe void Plugin_AnswersThroughTheDeclarations()
    {
        var library = NativeLibrary.Load(Environment.GetEnvironmentVariable("HPD_ML_PJRT_PLUGIN")!);
        var get = (delegate* unmanaged[Cdecl]<PJRT_Api*>)NativeLibrary.GetExport(library, "GetPjrtApi");
        var api = get();

        Assert.Equal(PjrtMethods.PJRT_API_MAJOR, api->pjrt_api_version.major_version);
        Assert.InRange(api->pjrt_api_version.minor_version, 1, 10_000);

        var args = new PJRT_Plugin_Attributes_Args { struct_size = PjrtStructSizes.PJRT_Plugin_Attributes_Args };
        Assert.True(api->PJRT_Plugin_Attributes(&args) is null);
        Assert.True(args.num_attributes > 0);
    }
}
