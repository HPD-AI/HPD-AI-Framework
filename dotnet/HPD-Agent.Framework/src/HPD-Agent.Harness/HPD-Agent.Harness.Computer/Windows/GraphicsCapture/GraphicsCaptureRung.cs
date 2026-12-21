using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.System.WinRT.Direct3D11;
using Win32Inspectable = Windows.Win32.System.WinRT.IInspectable;
using Windows.Win32.System.WinRT.Graphics.Capture;
using WinRT;

namespace HPD.Agent.ToolHarness.Computer.Windows.GraphicsCapture;

/// <summary>
/// Windows.Graphics.Capture (spec route <c>win_wgc</c>): a window's own pixels, covered or not, through a one-frame
/// capture session on a D3D11 device; the frame is copied to a CPU-readable texture. Gated on
/// GraphicsCaptureSession.IsSupported, never on the OS build (spec win_wgc notes, AD A22-1). A window's pixels cover
/// its DWM extended frame, not GetWindowRect (which includes the invisible resize borders).
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class GraphicsCaptureRung : IWindowsCaptureRung
{
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");      // IGraphicsCaptureItemInterop
    private static readonly Guid IidDxgiAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");   // IDirect3DDxgiInterfaceAccess
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _winrtDevice;

    public string RouteId => "win_wgc";

    public bool Available { get; } = Supported();

    private static bool Supported()
    {
        try { return GraphicsCaptureSession.IsSupported(); }
        catch (Exception e) when (e is COMException or TypeLoadException or PlatformNotSupportedException) { return false; }
    }

    public Evidence<(RawFrame Frame, Rect Bounds)> Grab(nint hwnd, Rect region)
    {
        if (hwnd == 0) return Evidence<(RawFrame, Rect)>.Absent("win_wgc captures windows here; displays use the GDI rung");
        lock (_gate)
        {
            try
            {
                EnsureDevice();
                var item = ItemForWindow(new HWND(hwnd));
                var bounds = FrameBounds(new HWND(hwnd));
                using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
                using var session = pool.CreateCaptureSession(item);
                session.IsCursorCaptureEnabled = false;
                session.StartCapture();
                var until = DateTime.UtcNow + FrameTimeout;
                Direct3D11CaptureFrame? frame = null;
                while (frame is null && DateTime.UtcNow < until)
                {
                    frame = pool.TryGetNextFrame();
                    if (frame is null) System.Threading.Thread.Sleep(10);
                }
                if (frame is null) return Evidence<(RawFrame, Rect)>.Unknown("no frame within 2 s");
                using (frame)
                {
                    var pixels = Read(frame);
                    // Pixels cover the item's content size; the extended frame bounds are the matching native rectangle.
                    var native = bounds ?? region;
                    return Evidence<(RawFrame, Rect)>.Known((pixels, new Rect(native.X, native.Y, pixels.Width, pixels.Height)));
                }
            }
            catch (COMException e)
            {
                return Evidence<(RawFrame, Rect)>.Unknown($"win_wgc: HRESULT 0x{e.HResult:X8}");
            }
            catch (ArgumentException e)
            {
                // E_INVALIDARG from CreateForWindow: the window is not one WGC can capture, such as one on a desktop
                // that is never shown. The next rung (PrintWindow) may still read it.
                return Evidence<(RawFrame, Rect)>.Unknown($"win_wgc: the window cannot be captured here (HRESULT 0x{e.HResult:X8})");
            }
        }
    }

    private unsafe void EnsureDevice()
    {
        if (_winrtDevice is not null) return;
        // Hardware first, then WARP (CI runners have no GPU); BGRA support is what the capture surfaces use.
        HRESULT hr = default;
        foreach (var driver in new[] { D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP })
        {
            hr = PInvoke.D3D11CreateDevice(null, driver, default, D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT, default, PInvoke.D3D11_SDK_VERSION, out _device, out _context);
            if (hr.Succeeded) break;
        }
        hr.ThrowOnFailure();
        var dxgi = (IDXGIDevice)_device!;
        PInvoke.CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var inspectable).ThrowOnFailure();
        var ptr = ComInterfaceMarshaller<Win32Inspectable>.ConvertToUnmanaged(inspectable);
        try { _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi((nint)ptr); }
        finally { Marshal.Release((nint)ptr); }
    }

    private static unsafe GraphicsCaptureItem ItemForWindow(HWND hwnd)
    {
        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var iid = IidInterop;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory.ThisPtr, in iid, out var interopPtr));
        try
        {
            var interop = ComInterfaceMarshaller<IGraphicsCaptureItemInterop>.ConvertToManaged((void*)interopPtr)!;
            var itemIid = IidGraphicsCaptureItem;
            interop.CreateForWindow(hwnd, &itemIid, out var result);
            try { return GraphicsCaptureItem.FromAbi((nint)result); }
            finally { Marshal.Release((nint)result); }
        }
        finally { Marshal.Release(interopPtr); }
    }

    /// <summary>DWMWA_EXTENDED_FRAME_BOUNDS: the window's visible frame on screen.</summary>
    private static unsafe Rect? FrameBounds(HWND hwnd)
    {
        RECT r;
        var hr = PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &r, (uint)sizeof(RECT));
        return hr.Succeeded ? new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top) : null;
    }

    private unsafe RawFrame Read(Direct3D11CaptureFrame frame)
    {
        var surface = MarshalInterface<IDirect3DSurface>.FromManaged(frame.Surface);
        try
        {
            var iid = IidDxgiAccess;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surface, in iid, out var accessPtr));
            try
            {
                var access = ComInterfaceMarshaller<IDirect3DDxgiInterfaceAccess>.ConvertToManaged((void*)accessPtr)!;
                access.GetInterface<ID3D11Texture2D>(out var texture);
                texture.GetDesc(out var desc);
                var staging = desc with
                {
                    Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                    BindFlags = 0,
                    CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
                    MiscFlags = 0,
                    MipLevels = 1,
                    ArraySize = 1,
                };
                _device!.CreateTexture2D(in staging, null, out var copy);
                _context!.CopyResource(copy, texture);
                D3D11_MAPPED_SUBRESOURCE mapped;
                _context.Map(copy, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped);
                try
                {
                    int w = (int)desc.Width, h = (int)desc.Height;
                    var bgra = new byte[w * h * 4];
                    for (var y = 0; y < h; y++)
                        new ReadOnlySpan<byte>((byte*)mapped.pData + y * mapped.RowPitch, w * 4).CopyTo(bgra.AsSpan(y * w * 4));
                    for (var i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
                    return new RawFrame(w, h, bgra);
                }
                finally { _context.Unmap(copy, 0); }
            }
            finally { Marshal.Release(accessPtr); }
        }
        finally { Marshal.Release(surface); }
    }
}
