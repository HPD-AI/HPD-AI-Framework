namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Runtime.InteropServices;
using System.Text;
using HPD.ML.NeuralNetworks.Pjrt.Native;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// A PJRT plugin, its client and every device of it. The plugin is not part of this package. A plugin is loaded once
/// for a program and never unloaded.
/// </summary>
internal sealed unsafe class PjrtLibrary
{
    /// <summary>The plugin file, or a folder that has it.</summary>
    public const string Where = "HPD_ML_PJRT";

    /// <summary>
    /// The oldest version of the PJRT interface that is taken: the oldest one that was tried. Only functions that it
    /// already had are called here.
    /// </summary>
    public const int OldestMinor = 81;

    private static readonly Lock Loading = new();
    private static readonly Lock AmongDevices = new();
    private static readonly Dictionary<string, PjrtLibrary> Loaded = [];

    private readonly PJRT_Api* _api;
    private readonly PJRT_Client* _client;
    private readonly nint[] _devices;
    private readonly int[] _ids; // of the devices, as a compile's settings name them
    // Of each device, the memory of each kind: 0 where it has none. Indexed by Memory.
    private readonly nint[][] _memories = [];

    /// <summary>How many devices of this machine the plugin offers.</summary>
    public int Devices => _devices.Length;

    // What a compiled program could depend on beside its text and settings: of the plugin, and of each device.
    private readonly string _plugin;
    private readonly string[] _descriptions;
    private readonly string? _flags; // XLA reads them once, when it starts

    /// <summary>Everything about the plugin and the devices that a program compiled for them could depend on.</summary>
    /// <param name="devices">The devices it runs on, in their order.</param>
    public string Identity(ReadOnlySpan<int> devices)
    {
        var described = new string[devices.Length];
        for (int i = 0; i < described.Length; i++)
            described[i] = _descriptions[devices[i]];
        return Identify(_plugin, Processor.Description, _flags, described);
    }

    internal static string Identify(string plugin, string processor, string? flags, IReadOnlyList<string> devices)
        => string.Join('\n', [plugin, processor, $"XLA_FLAGS={flags}", .. devices]);

    /// <summary>What the plugin calls its platform, such as "cpu" or "cuda".</summary>
    public string Platform { get; }

    /// <summary>The most devices of this machine that are used.</summary>
    public const int MostDevices = 127;

    // The settings of a compiled program, as a CompileOptionsProto: so many replicas, one for each device, one partition,
    // which devices the replicas are, and, for a step that must be repeatable, XLA's xla_gpu_deterministic_ops set to true.
    // Without it a GPU may give other last bits from one run to the next.
    public byte[] CompileOptions(ReadOnlySpan<int> devices, bool repeatable)
    {
        // Whole numbers as protobuf writes them: 7 bits in each byte, the lowest first.
        static void Number(List<byte> into, uint number)
        {
            for (; number >= 128; number >>= 7)
                into.Add((byte)(number | 128));
            into.Add((byte)number);
        }

        // A field that holds bytes: its tag, how many there are, and they.
        static List<byte> Field(List<byte> into, byte tag, List<byte> holds)
        {
            into.Add(tag);
            Number(into, (uint)holds.Count);
            into.AddRange(holds);
            return into;
        }

        var ids = new List<byte>();
        foreach (int device in devices)
            Number(ids, (uint)_ids[device]);
        // A DeviceAssignmentProto: so many replicas of one computation, and the device of each.
        List<byte> assignment = [0x08];
        Number(assignment, (uint)devices.Length);
        assignment.AddRange([0x10, 0x01]);
        Field(assignment, 0x1A, Field([], 0x0A, ids));
        // An ExecutableBuildOptionsProto.
        List<byte> build = [0x20];
        Number(build, (uint)devices.Length);
        build.AddRange([0x28, 0x01]);
        Field(build, 0x4A, assignment);
        List<byte> options = Field([], 0x1A, build);
        if (repeatable)
            options.AddRange([0x3A, 0x1F, 0x0A, 0x19, .. "xla_gpu_deterministic_ops"u8, 0x12, 0x02, 0x10, 0x01]);
        return [.. options];
    }

    /// <summary>The plugin at this file, or the one that is found. Fails, naming what is missing, if there is none.</summary>
    public static PjrtLibrary Load(string? file = null)
    {
        lock (Loading)
        {
            file ??= Find();
            if (!Loaded.TryGetValue(file, out var library))
                Loaded[file] = library = new(file);
            return library;
        }
    }

    /// <summary>
    /// The file that is named, or the plugin for NVIDIA GPUs where it is looked for. A plugin that runs on the CPU is only
    /// taken when it is named: nobody should train on a CPU for hours without knowing.
    /// </summary>
    private static string Find()
    {
        string[] names = ["pjrt_c_api_gpu_plugin.so", "xla_cuda_plugin.so"];
        // A file or folder that is named is the only one looked at: another plugin found instead would go unnoticed.
        if (Environment.GetEnvironmentVariable(Where) is { Length: > 0 } named)
        {
            if (File.Exists(named))
                return Path.GetFullPath(named);
            foreach (var name in names)
                if (File.Exists(Path.Combine(named, name)))
                    return Path.GetFullPath(Path.Combine(named, name));
            throw new DllNotFoundException($"{Where} is '{named}', where there is no PJRT plugin.");
        }
        if (OperatingSystem.IsLinux())
            foreach (var folder in Folders())
            foreach (var name in names)
                if (File.Exists(Path.Combine(folder, name)))
                    return Path.GetFullPath(Path.Combine(folder, name));
        throw new DllNotFoundException(
            "HPD-ML-NeuralNetworks-Pjrt is installed, but no PJRT plugin for NVIDIA GPUs was found. " +
            $"On Linux, 'pip install jax[cuda12]' in an active virtual environment brings one. Or set {Where} to the plugin file.");
    }

    private static IEnumerable<string> Folders()
    {
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(AppContext.BaseDirectory, "runtimes", $"linux-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}", "native");
        // Where pip puts JAX's plugin.
        foreach (var variable in new[] { "VIRTUAL_ENV", "CONDA_PREFIX" })
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } root && Directory.Exists(Path.Combine(root, "lib")))
                foreach (var python in Directory.GetDirectories(Path.Combine(root, "lib"), "python3*"))
                    yield return Path.Combine(python, "site-packages", "jax_plugins", "xla_cuda12");
    }

    private readonly string _file;

    private PjrtLibrary(string file)
    {
        _file = file;
        if (!NativeLibrary.TryLoad(file, out var handle) || !NativeLibrary.TryGetExport(handle, "GetPjrtApi", out var export))
            throw new DllNotFoundException($"The PJRT plugin '{file}' cannot be loaded, or is not one. What it needs beside it may be missing.");
        _api = ((delegate* unmanaged[Cdecl]<PJRT_Api*>)export)();

        var version = _api->pjrt_api_version;
        // Every function called here comes before this one, so a table that has it has them all.
        if (version.major_version != 0 || version.minor_version < OldestMinor
            || _api->struct_size < (nuint)((byte*)&_api->PJRT_Buffer_CopyToMemory - (byte*)_api + sizeof(nint)))
            throw new NotSupportedException(
                $"The PJRT plugin '{file}' speaks version {version.major_version}.{version.minor_version}, " +
                $"and HPD-ML-NeuralNetworks-Pjrt needs 0.{OldestMinor} or a newer 0.x.");

        var initialize = new PJRT_Plugin_Initialize_Args { struct_size = (nuint)PjrtStructSizes.PJRT_Plugin_Initialize_Args };
        Check(_api->PJRT_Plugin_Initialize(&initialize), "start the plugin");

        var create = new PJRT_Client_Create_Args { struct_size = (nuint)PjrtStructSizes.PJRT_Client_Create_Args };
        Check(_api->PJRT_Client_Create(&create), $"make a client of '{file}'. It may find no device it can use");
        _client = create.client;

        var devices = new PJRT_Client_AddressableDevices_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_Client_AddressableDevices_Args, client = _client
        };
        Check(_api->PJRT_Client_AddressableDevices(&devices), "list the devices");
        if (devices.num_addressable_devices == 0)
            throw new NotSupportedException($"The PJRT plugin '{file}' finds no device.");
        _devices = new nint[Math.Min((int)devices.num_addressable_devices, MostDevices)];
        for (int i = 0; i < _devices.Length; i++)
            _devices[i] = (nint)devices.addressable_devices[i];

        _ids = new int[_devices.Length];
        _descriptions = new string[_devices.Length];
        _flags = Environment.GetEnvironmentVariable("XLA_FLAGS");
        _memories = [new nint[_devices.Length], new nint[_devices.Length]];
        for (int i = 0; i < _devices.Length; i++)
        {
            var about = new PJRT_Device_GetDescription_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Device_GetDescription_Args, device = (PJRT_Device*)_devices[i]
            };
            Check(_api->PJRT_Device_GetDescription(&about), "describe a device");
            var debug = new PJRT_DeviceDescription_DebugString_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_DeviceDescription_DebugString_Args, device_description = about.device_description
            };
            Check(_api->PJRT_DeviceDescription_DebugString(&debug), "describe a device");
            _descriptions[i] = Text(debug.debug_string, debug.debug_string_size);
            var number = new PJRT_DeviceDescription_Id_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_DeviceDescription_Id_Args, device_description = about.device_description
            };
            Check(_api->PJRT_DeviceDescription_Id(&number), "number a device");
            _ids[i] = number.id;

            var usual = new PJRT_Device_DefaultMemory_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Device_DefaultMemory_Args, device = (PJRT_Device*)_devices[i]
            };
            Check(_api->PJRT_Device_DefaultMemory(&usual), "find a device's memory");
            _memories[(int)Memory.Device][i] = (nint)usual.memory;

            var all = new PJRT_Device_AddressableMemories_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Device_AddressableMemories_Args, device = (PJRT_Device*)_devices[i]
            };
            Check(_api->PJRT_Device_AddressableMemories(&all), "list a device's memories");
            for (int m = 0; m < (int)all.num_memories; m++)
            {
                var kind = new PJRT_Memory_Kind_Args
                {
                    struct_size = (nuint)PjrtStructSizes.PJRT_Memory_Kind_Args, memory = all.memories[m]
                };
                Check(_api->PJRT_Memory_Kind(&kind), "name a memory");
                if (Text(kind.kind, kind.kind_size) == HostKind)
                    _memories[(int)Memory.Host][i] = (nint)all.memories[m];
            }
        }

        var name = new PJRT_Client_PlatformName_Args { struct_size = (nuint)PjrtStructSizes.PJRT_Client_PlatformName_Args, client = _client };
        Check(_api->PJRT_Client_PlatformName(&name), "name the platform");
        Platform = Text(name.platform_name, name.platform_name_size);
        var build = new PJRT_Client_PlatformVersion_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_Client_PlatformVersion_Args, client = _client
        };
        Check(_api->PJRT_Client_PlatformVersion(&build), "give the platform's version");

        // The plugin file too: two builds of a plugin may give the same versions.
        var info = new FileInfo(file);
        _plugin = string.Join('\n',
            $"{version.major_version}.{version.minor_version}", Platform, Text(build.platform_version, build.platform_version_size),
            _devices.Length, info.Length, info.LastWriteTimeUtc.Ticks, RuntimeInformation.ProcessArchitecture);
    }

    /// <summary>What the plugins call the computer's memory that the device can reach fast.</summary>
    private const string HostKind = "pinned_host";

    /// <summary>How many bytes a device has for numbers, or null if the plugin does not say, as that for the CPU.</summary>
    public long? MemoryLimit(int device)
    {
        var args = new PJRT_Device_MemoryStats_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_Device_MemoryStats_Args, device = (PJRT_Device*)_devices[device]
        };
        var error = _api->PJRT_Device_MemoryStats(&args);
        if (error == null)
            return args.bytes_limit_is_set ? args.bytes_limit : null;
        var destroy = new PJRT_Error_Destroy_Args { struct_size = (nuint)PjrtStructSizes.PJRT_Error_Destroy_Args, error = error };
        _api->PJRT_Error_Destroy(&destroy);
        return null;
    }

    private PJRT_Memory* At(int device, Memory memory)
        => _memories[(int)memory][device] is var at && at != 0
            ? (PJRT_Memory*)at
            : throw new NotSupportedException($"The PJRT plugin '{_file}' has no {HostKind} memory to keep numbers in.");

    private static string Text(sbyte* text, nuint length) => Encoding.UTF8.GetString((byte*)text, checked((int)length));

    /// <summary>Throws what the error says, and frees it.</summary>
    private void Check(PJRT_Error* error, string doing)
    {
        if (error == null)
            return;
        var message = new PJRT_Error_Message_Args { struct_size = (nuint)PjrtStructSizes.PJRT_Error_Message_Args, error = error };
        _api->PJRT_Error_Message(&message);
        string said = Text(message.message, message.message_size);
        var destroy = new PJRT_Error_Destroy_Args { struct_size = (nuint)PjrtStructSizes.PJRT_Error_Destroy_Args, error = error };
        _api->PJRT_Error_Destroy(&destroy);
        throw new PjrtException($"PJRT could not {doing}: {said}");
    }

    private void Await(PJRT_Event* happening, string doing)
    {
        var await = new PJRT_Event_Await_Args { struct_size = (nuint)PjrtStructSizes.PJRT_Event_Await_Args, @event = happening };
        var error = _api->PJRT_Event_Await(&await);
        var destroy = new PJRT_Event_Destroy_Args { struct_size = (nuint)PjrtStructSizes.PJRT_Event_Destroy_Args, @event = happening };
        var other = _api->PJRT_Event_Destroy(&destroy);
        Check(error, doing);
        Check(other, doing);
    }

    // A user's operations.

    private bool _takesOperations;

    /// <summary>
    /// Sees that this plugin can run the operation, and gives it, once, the handler that runs users' operations: on the
    /// processor their C#, on an NVIDIA GPU their CUDA code.
    /// </summary>
    public void TakeUserOperation(UserOperation operation)
    {
        bool cuda = Platform == "cuda";
        if (cuda ? operation.Cuda is null : Platform != "cpu")
            throw new NotSupportedException(cuda
                ? $"{operation.Name} has no CUDA code, which it needs to run on an NVIDIA GPU."
                : $"{operation.Name} cannot run on the platform '{Platform}': an operation of your own runs on the processor and on NVIDIA GPUs.");
        lock (Loading)
        {
            if (_takesOperations)
                return;
            // The two ways to register are in the chain of what the plugin offers beside its main table.
            const int gpuCalls = 0, ffi = 5;
            byte* extension = (byte*)_api->extension_start;
            while (extension != null && *(int*)(extension + 8) != (cuda ? gpuCalls : ffi))
                extension = *(byte**)(extension + 16);
            int registerAt = cuda ? 24 : 40;
            if (extension == null || *(nuint*)extension < (nuint)(registerAt + sizeof(nint)))
                throw new NotSupportedException($"This PJRT plugin cannot call a handler of ours, which {operation.Name} needs.");
            var register = (delegate* unmanaged[Cdecl]<byte*, PJRT_Error*>)*(nint*)(extension + registerAt);

            byte* arguments = stackalloc byte[80];
            new Span<byte>(arguments, 80).Clear();
            fixed (byte* handler = "hpd_user"u8, host = "host"u8)
            {
                *(byte**)(arguments + 8) = handler;
                *(nuint*)(arguments + 16) = (nuint)UserOperations.Handler.Length;
                if (cuda)
                {
                    // PJRT_Gpu_Register_Custom_Call_Args: a typed handler, called to run it only.
                    *(nuint*)arguments = 80;
                    *(int*)(arguments + 24) = 1;
                    *(nint*)(arguments + 56) = UserOperations.OnGpu;
                    // Where NVIDIA's packages of Python put their compiler, beside the plugin.
                    Cuda.Folders.Add(Path.Combine(Path.GetDirectoryName(_file)!, "..", "..", "nvidia", "cuda_nvrtc", "lib"));
                }
                else
                {
                    // PJRT_FFI_Register_Handler_Args.
                    *(nuint*)arguments = 52;
                    *(nint*)(arguments + 24) = UserOperations.OnProcessor;
                    *(byte**)(arguments + 32) = host;
                    *(nuint*)(arguments + 40) = 4;
                }
                Check(register(arguments), $"register what runs {operation.Name}");
            }
            _takesOperations = true;
        }
    }

    // Buffers.

    /// <summary>What is counted of the buffers in the devices' memory, for tests; null to count nothing.</summary>
    internal Meter? Metered;

    /// <summary>
    /// The bytes of the buffers in the devices' memory, and the most there have been at once: what a run is given, what
    /// it gives and what is carried between its programs, not what a program makes and frees inside itself.
    /// </summary>
    internal sealed class Meter
    {
        private readonly Dictionary<nint, long> _live = [];
        private long _bytes;

        public long Most { get; private set; }

        /// <summary>The bytes of the buffers that are there now, of those made since counting began.</summary>
        public long Live
        {
            get
            {
                lock (_live)
                    return _bytes;
            }
        }

        public void Restart()
        {
            lock (_live)
                Most = _bytes;
        }

        internal void Add(nint buffer, long bytes)
        {
            lock (_live)
            {
                _live[buffer] = bytes;
                Most = Math.Max(Most, _bytes += bytes);
            }
        }

        internal void Remove(nint buffer)
        {
            lock (_live)
                if (_live.Remove(buffer, out long bytes))
                    _bytes -= bytes;
        }
    }

    private void Count(PJRT_Buffer* buffer)
    {
        var args = new PJRT_Buffer_OnDeviceSizeInBytes_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_Buffer_OnDeviceSizeInBytes_Args, buffer = buffer
        };
        Check(_api->PJRT_Buffer_OnDeviceSizeInBytes(&args), "measure a buffer");
        Metered!.Add((nint)buffer, (long)args.on_device_size_in_bytes);
    }

    /// <summary>
    /// A copy of these numbers on a device, or in the computer's memory for it, which the caller frees with
    /// <see cref="Destroy(nint)"/>.
    /// </summary>
    public nint Send(ReadOnlySpan<float> numbers, ReadOnlySpan<int> sizes, int device = 0, Memory memory = Memory.Device)
    {
        long* dims = stackalloc long[Math.Max(sizes.Length, 1)];
        for (int i = 0; i < sizes.Length; i++)
            dims[i] = sizes[i];
        fixed (float* data = numbers)
        {
            var args = new PJRT_Client_BufferFromHostBuffer_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Client_BufferFromHostBuffer_Args, client = _client, data = data,
                type = PJRT_Buffer_Type.PJRT_Buffer_Type_F32, dims = dims, num_dims = (nuint)sizes.Length,
                // One of the two says where.
                device = memory == Memory.Device ? (PJRT_Device*)_devices[device] : null,
                memory = memory == Memory.Device ? null : At(device, memory),
                host_buffer_semantics = PJRT_HostBufferSemantics.PJRT_HostBufferSemantics_kImmutableOnlyDuringCall
            };
            Check(_api->PJRT_Client_BufferFromHostBuffer(&args), "put numbers on the device");
            try
            {
                // The numbers must stay where they are until this.
                Await(args.done_with_host_buffer, "put numbers on the device");
            }
            catch
            {
                Destroy((nint)args.buffer);
                throw;
            }
            if (Metered is not null && memory == Memory.Device)
                Count(args.buffer);
            return (nint)args.buffer;
        }
    }

    /// <summary>A copy that lasts.</summary>
    public PjrtBuffer Buffer(ReadOnlySpan<float> numbers, ReadOnlySpan<int> sizes, int device = 0, Memory memory = Memory.Device)
        => new(this, Send(numbers, sizes, device, memory), (long)numbers.Length * sizeof(float));

    /// <summary>Copies what a buffer of 4-byte numbers holds into this memory, which has to be as large.</summary>
    public void Read<T>(nint buffer, Span<T> into) where T : unmanaged
    {
        fixed (T* data = into)
        {
            var args = new PJRT_Buffer_ToHostBuffer_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Buffer_ToHostBuffer_Args, src = (PJRT_Buffer*)buffer, dst = data,
                dst_size = (nuint)into.Length * (nuint)sizeof(T)
            };
            Check(_api->PJRT_Buffer_ToHostBuffer(&args), "read numbers from the device");
            Await(args.@event, "read numbers from the device");
        }
    }

    /// <summary>
    /// A copy of a buffer in a device's memory, or in the computer's for it. It does not wait: what reads the copy does.
    /// </summary>
    public nint Copy(nint buffer, int device, Memory to)
    {
        var args = new PJRT_Buffer_CopyToMemory_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_Buffer_CopyToMemory_Args, buffer = (PJRT_Buffer*)buffer,
            dst_memory = At(device, to)
        };
        Check(_api->PJRT_Buffer_CopyToMemory(&args), "move numbers between memories");
        if (Metered is not null && to == Memory.Device)
            Count(args.dst_buffer);
        return (nint)args.dst_buffer;
    }

    /// <summary>Waits until a buffer holds its numbers: until the program that makes them, or the copy, is done.</summary>
    public void Ready(nint buffer)
    {
        var args = new PJRT_Buffer_ReadyEvent_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_Buffer_ReadyEvent_Args, buffer = (PJRT_Buffer*)buffer
        };
        Check(_api->PJRT_Buffer_ReadyEvent(&args), "follow a program");
        Await(args.@event, "run a program");
    }

    /// <summary>A copy of a buffer on another device. It does not wait: what reads the copy does.</summary>
    public nint CopyToDevice(nint buffer, int device)
    {
        var args = new PJRT_Buffer_CopyToDevice_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_Buffer_CopyToDevice_Args, buffer = (PJRT_Buffer*)buffer,
            dst_device = (PJRT_Device*)_devices[device]
        };
        Check(_api->PJRT_Buffer_CopyToDevice(&args), "copy numbers to another device");
        if (Metered is not null)
            Count(args.dst_buffer);
        return (nint)args.dst_buffer;
    }

    public void Destroy(nint buffer)
    {
        Metered?.Remove(buffer);
        var args = new PJRT_Buffer_Destroy_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_Buffer_Destroy_Args, buffer = (PJRT_Buffer*)buffer
        };
        Check(_api->PJRT_Buffer_Destroy(&args), "free a buffer");
    }

    // Programs.

    public PjrtExecutable Compile(string module, ReadOnlySpan<int> devices, bool repeatable = true)
    {
        byte[] settings = CompileOptions(devices, repeatable);
        byte[] code = Encoding.UTF8.GetBytes(module);
        var format = "mlir"u8;
        fixed (byte* text = code, kind = format, options = settings)
        {
            var program = new PJRT_Program
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Program, code = (sbyte*)text, code_size = (nuint)code.Length,
                format = (sbyte*)kind, format_size = (nuint)format.Length
            };
            var args = new PJRT_Client_Compile_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Client_Compile_Args, client = _client, program = &program,
                compile_options = (sbyte*)options, compile_options_size = (nuint)settings.Length
            };
            Check(_api->PJRT_Client_Compile(&args), "compile a step");
            return new(this, args.executable);
        }
    }

    /// <summary>A compiled program in the plugin's own form, to be loaded by a later run.</summary>
    public byte[] Serialize(PjrtExecutable executable)
    {
        var get = new PJRT_LoadedExecutable_GetExecutable_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_LoadedExecutable_GetExecutable_Args, loaded_executable = executable.Pointer
        };
        Check(_api->PJRT_LoadedExecutable_GetExecutable(&get), "take a compiled step");
        try
        {
            var args = new PJRT_Executable_Serialize_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Executable_Serialize_Args, executable = get.executable
            };
            Check(_api->PJRT_Executable_Serialize(&args), "serialize a compiled step");
            var bytes = new ReadOnlySpan<byte>(args.serialized_bytes, checked((int)args.serialized_bytes_size)).ToArray();
            args.serialized_executable_deleter(args.serialized_executable);
            return bytes;
        }
        finally
        {
            var destroy = new PJRT_Executable_Destroy_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Executable_Destroy_Args, executable = get.executable
            };
            Check(_api->PJRT_Executable_Destroy(&destroy), "free a compiled step");
            GC.KeepAlive(executable);
        }
    }

    public long TemporaryBytes(PjrtExecutable executable) => MemoryStats(executable).temp_size_in_bytes;

    /// <summary>How many bytes of what a run of the program gives are in the memory of what it was given.</summary>
    public long AliasBytes(PjrtExecutable executable) => MemoryStats(executable).alias_size_in_bytes;

    public PJRT_Executable_GetCompiledMemoryStats_Args MemoryStats(PjrtExecutable executable)
    {
        var get = new PJRT_LoadedExecutable_GetExecutable_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_LoadedExecutable_GetExecutable_Args, loaded_executable = executable.Pointer
        };
        Check(_api->PJRT_LoadedExecutable_GetExecutable(&get), "take a compiled step");
        try
        {
            var args = new PJRT_Executable_GetCompiledMemoryStats_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Executable_GetCompiledMemoryStats_Args, executable = get.executable
            };
            Check(_api->PJRT_Executable_GetCompiledMemoryStats(&args), "ask what a compiled step takes");
            return args;
        }
        finally
        {
            var destroy = new PJRT_Executable_Destroy_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Executable_Destroy_Args, executable = get.executable
            };
            Check(_api->PJRT_Executable_Destroy(&destroy), "free a compiled step");
            GC.KeepAlive(executable);
        }
    }

    public PjrtExecutable Deserialize(ReadOnlySpan<byte> serialized)
    {
        fixed (byte* bytes = serialized)
        {
            var args = new PJRT_Executable_DeserializeAndLoad_Args
            {
                struct_size = (nuint)PjrtStructSizes.PJRT_Executable_DeserializeAndLoad_Args, client = _client,
                serialized_executable = (sbyte*)bytes, serialized_executable_size = (nuint)serialized.Length
            };
            Check(_api->PJRT_Executable_DeserializeAndLoad(&args), "load a compiled step");
            return new(this, args.loaded_executable);
        }
    }

    /// <summary>
    /// Runs a program on the devices it was compiled for, in their order, and waits for all of them. The caller owns
    /// what is put into the results.
    /// </summary>
    /// <param name="arguments">For each device one after the other, <paramref name="count"/> buffers on it.</param>
    /// <param name="results">For each device one after the other, room for <paramref name="made"/> buffers.</param>
    public void Execute(PjrtExecutable executable, int devices, nint* arguments, int count, nint* results, int made)
    {
        PJRT_Buffer*** lists = stackalloc PJRT_Buffer**[devices];
        PJRT_Buffer*** outputs = stackalloc PJRT_Buffer**[devices];
        PJRT_Event** done = stackalloc PJRT_Event*[devices];
        for (int d = 0; d < devices; d++)
        {
            lists[d] = (PJRT_Buffer**)(arguments + (long)d * count);
            outputs[d] = (PJRT_Buffer**)(results + (long)d * made);
            done[d] = null;
        }

        var options = new PJRT_ExecuteOptions { struct_size = (nuint)PjrtStructSizes.PJRT_ExecuteOptions };
        var args = new PJRT_LoadedExecutable_Execute_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_LoadedExecutable_Execute_Args, executable = executable.Pointer,
            options = &options, argument_lists = lists, num_devices = (nuint)devices, num_args = (nuint)count,
            output_lists = outputs, device_complete_events = done
        };
        // Programs that move numbers between devices are started and finished one at a time: two that start at once may
        // reach the devices in different orders, and then each waits for the other for ever.
        using var turn = devices > 1 ? AmongDevices.EnterScope() : default;
        if (devices > 1)
            UserOperations.TakeRefusal();
        Check(_api->PJRT_LoadedExecutable_Execute(&args), "run a step");
        // Every one is waited for, so that none goes on after a buffer of this run is freed.
        Exception? failed = null;
        for (int d = 0; d < devices; d++)
            try
            {
                Await(done[d], "run a step");
            }
            catch (PjrtException error)
            {
                failed ??= error;
            }
        GC.KeepAlive(executable);
        if (devices > 1 && UserOperations.TakeRefusal() is { } refused)
            failed = new PjrtException($"PJRT could not run a step: {refused}");
        if (failed is not null)
            throw failed;
        if (Metered is not null)
            for (long i = 0; i < (long)devices * made; i++)
                Count((PJRT_Buffer*)results[i]);
    }

    public void Destroy(PJRT_LoadedExecutable* executable)
    {
        var args = new PJRT_LoadedExecutable_Destroy_Args
        {
            struct_size = (nuint)PjrtStructSizes.PJRT_LoadedExecutable_Destroy_Args, executable = executable
        };
        Check(_api->PJRT_LoadedExecutable_Destroy(&args), "free a compiled step");
    }
}

/// <summary>What the plugin refused to do, in its words.</summary>
internal sealed class PjrtException(string message, Exception? cause = null) : InvalidOperationException(message, cause);

/// <summary>A frozen weight on the device. Freed when .NET finds that nothing uses it any more.</summary>
internal sealed class PjrtBuffer : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly PjrtLibrary _library;
    private readonly long _bytes;

    public PjrtBuffer(PjrtLibrary library, nint buffer, long bytes) : base(ownsHandle: true)
    {
        _library = library;
        _bytes = bytes;
        SetHandle(buffer);
        GC.AddMemoryPressure(bytes);
    }

    protected override bool ReleaseHandle()
    {
        GC.RemoveMemoryPressure(_bytes);
        _library.Destroy(handle);
        return true;
    }
}

/// <summary>A compiled program on the device.</summary>
internal sealed unsafe class PjrtExecutable : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly PjrtLibrary _library;

    public PjrtExecutable(PjrtLibrary library, PJRT_LoadedExecutable* executable) : base(ownsHandle: true)
    {
        _library = library;
        SetHandle((nint)executable);
    }

    public PJRT_LoadedExecutable* Pointer => (PJRT_LoadedExecutable*)handle;

    protected override bool ReleaseHandle()
    {
        _library.Destroy((PJRT_LoadedExecutable*)handle);
        return true;
    }
}
