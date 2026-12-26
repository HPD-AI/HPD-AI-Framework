using System.Runtime.InteropServices;
using HPD.ML.NeuralNetworks.Pjrt.Native;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: HPD.ML.Native.AotSmoke <PJRT plugin file>");
    return 2;
}

unsafe
{
    var library = NativeLibrary.Load(Path.GetFullPath(args[0]));
    var get = (delegate* unmanaged[Cdecl]<PJRT_Api*>)NativeLibrary.GetExport(library, "GetPjrtApi");
    var api = get();
    var version = api->pjrt_api_version;
    Console.WriteLine($"PJRT API {version.major_version}.{version.minor_version}, header {PjrtHeader.LibraryVersion}");

    var attributes = new PJRT_Plugin_Attributes_Args { struct_size = PjrtStructSizes.PJRT_Plugin_Attributes_Args };
    var error = api->PJRT_Plugin_Attributes(&attributes);
    if (error is not null || attributes.num_attributes == 0 || version.major_version != PjrtMethods.PJRT_API_MAJOR)
    {
        Console.Error.WriteLine("The plugin did not answer as the header says it would.");
        return 1;
    }

    for (nuint i = 0; i < attributes.num_attributes; i++)
    {
        var value = attributes.attributes[i];
        Console.WriteLine($"  {Marshal.PtrToStringUTF8((nint)value.name, (int)value.name_size)}");
    }
}
return 0;
