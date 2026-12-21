using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HPD.Agent.ToolHarness.Computer.MacOS.Native;

// A minimal Objective-C bridge (objc/message.h, Block ABI from clang's Block-ABI-Apple): typed objc_msgSend
// function pointers and global blocks whose invoke is [UnmanagedCallersOnly]. Enough for ScreenCaptureKit's
// completion-handler APIs without a binding library; blittable throughout, so Native AOT needs nothing at run time.
[SupportedOSPlatform("macos")]
internal static unsafe class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";

    private static readonly nint Libobjc = NativeLibrary.Load(Lib);
    public static readonly nint MsgSend = NativeLibrary.GetExport(Libobjc, "objc_msgSend");

    [DllImport(Lib, EntryPoint = "objc_getClass")] private static extern nint GetClassRaw(byte* name);
    [DllImport(Lib, EntryPoint = "sel_registerName")] private static extern nint SelRaw(byte* name);

    private static readonly ConcurrentDictionary<string, nint> Sels = new(StringComparer.Ordinal);

    public static nint Class(string name)
    {
        var b = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = b) return GetClassRaw(p);
    }

    public static nint Sel(string name) => Sels.GetOrAdd(name, static n =>
    {
        var b = System.Text.Encoding.UTF8.GetBytes(n + "\0");
        fixed (byte* p = b) return SelRaw(p);
    });

    // Typed sends (arm64 and x86_64 return integers/pointers in registers; no struct returns are used).
    public static nint Send(nint self, string sel) => ((delegate* unmanaged<nint, nint, nint>)MsgSend)(self, Sel(sel));
    public static nint Send(nint self, string sel, nint a) => ((delegate* unmanaged<nint, nint, nint, nint>)MsgSend)(self, Sel(sel), a);
    public static nint Send(nint self, string sel, nint a, nint b) => ((delegate* unmanaged<nint, nint, nint, nint, nint>)MsgSend)(self, Sel(sel), a, b);
    public static nint Send(nint self, string sel, nint a, nint b, nint c) => ((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)MsgSend)(self, Sel(sel), a, b, c);
    public static void SendNUInt(nint self, string sel, nuint value) => ((delegate* unmanaged<nint, nint, nuint, void>)MsgSend)(self, Sel(sel), value);
    public static void SendBool(nint self, string sel, bool value) => ((delegate* unmanaged<nint, nint, byte, void>)MsgSend)(self, Sel(sel), value ? (byte)1 : (byte)0);
    public static uint SendUInt32(nint self, string sel) => ((delegate* unmanaged<nint, nint, uint>)MsgSend)(self, Sel(sel));
    public static nuint SendNUIntResult(nint self, string sel) => ((delegate* unmanaged<nint, nint, nuint>)MsgSend)(self, Sel(sel));

    [DllImport(Lib, EntryPoint = "objc_autoreleasePoolPush")] public static extern nint PoolPush();
    [DllImport(Lib, EntryPoint = "objc_autoreleasePoolPop")] public static extern void PoolPop(nint pool);

    public static nint Retain(nint o) => o == 0 ? 0 : Send(o, "retain");
    public static void Release(nint o) { if (o != 0) Send(o, "release"); }

    // ---------------------------------------------------------------- blocks

    private const int BlockIsGlobal = 1 << 28;

    [StructLayout(LayoutKind.Sequential)]
    private struct Descriptor { public nuint Reserved, Size; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Block { public nint Isa; public int Flags; public int Reserved; public nint Invoke; public Descriptor* Desc; public nint Context; }

    private static readonly nint GlobalBlockIsa = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock");
    private static readonly Descriptor* SharedDescriptor = CreateDescriptor();

    private static Descriptor* CreateDescriptor()
    {
        var d = (Descriptor*)NativeMemory.AllocZeroed((nuint)sizeof(Descriptor));
        d->Size = (nuint)sizeof(Block);
        return d;
    }

    /// <summary>The two-object result of a completion handler (an object and an NSError), both retained.</summary>
    /// <remarks>
    /// A handler can arrive after the caller gave up waiting: then it releases what it was given and does nothing else.
    /// The wait handle is never disposed, so a late handler cannot touch a disposed object.
    /// </remarks>
    public sealed class Completion : IDisposable
    {
        private readonly ManualResetEventSlim _done = new();
        private readonly object _gate = new();
        private bool _abandoned;
        public nint Result { get; private set; }
        public nint Error { get; private set; }

        internal void Set(nint result, nint error)
        {
            lock (_gate)
            {
                if (_abandoned) return; // the caller left: nothing was retained, nothing to keep
                Result = result == 0 ? 0 : CF.CFRetain(result);
                Error = error == 0 ? 0 : CF.CFRetain(error);
                _done.Set();
            }
        }

        public bool Wait(TimeSpan timeout) => _done.Wait(timeout);

        public void Dispose()
        {
            lock (_gate)
            {
                _abandoned = true;
                if (Result != 0) CF.CFRelease(Result);
                if (Error != 0) CF.CFRelease(Error);
                Result = Error = 0;
            }
        }
    }

    /// <summary>
    /// A global block for <c>^(id result, NSError *error)</c> (also a CGImageRef result: CF objects are retained the same
    /// way). The block memory is never freed: the framework may still read it after the handler returned (Block_release
    /// reads its flags), so freeing it in the handler crashed the process (CI run). 48 bytes per capture call.
    /// </summary>
    public static nint ObjectErrorBlock(Completion completion)
    {
        var b = (Block*)NativeMemory.AllocZeroed((nuint)sizeof(Block));
        b->Isa = GlobalBlockIsa;
        b->Flags = BlockIsGlobal;
        b->Invoke = (nint)(delegate* unmanaged<Block*, nint, nint, void>)&InvokeObjectError;
        b->Desc = SharedDescriptor;
        b->Context = GCHandle.ToIntPtr(GCHandle.Alloc(completion));
        return (nint)b;
    }

    [UnmanagedCallersOnly]
    private static void InvokeObjectError(Block* block, nint result, nint error)
    {
        // Nothing may escape an [UnmanagedCallersOnly] callback: an exception here ends the process.
        try
        {
            var context = Interlocked.Exchange(ref block->Context, 0);
            if (context == 0) return; // a second call: the handler already ran
            var handle = GCHandle.FromIntPtr(context);
            try { (handle.Target as Completion)?.Set(result, error); }
            finally { handle.Free(); }
        }
        catch (Exception)
        {
            // Swallowed by design: the waiting caller times out and reports Unknown.
        }
    }

    /// <summary>The localized description of an NSError, for evidence reasons.</summary>
    public static string Describe(nint error) => error == 0 ? "" : CF.ToStr(Send(error, "localizedDescription")) ?? "NSError";
}
