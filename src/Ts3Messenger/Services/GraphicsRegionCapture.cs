using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Ts3Messenger.Services;

/// <summary>
/// Reads a screen rectangle with Windows.Graphics.Capture.
/// ShareX hides its windows from the older screen copy, and that copy then fails.
/// Returns null so the caller can use the older copy when this path is unavailable.
/// </summary>
internal static class GraphicsRegionCapture
{
    private static readonly Guid GraphicsCaptureItemInteropIid = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid Direct3DSurfaceAccessIid = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid Texture2DIid = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid HideBorderIid = new("f2cdd966-22ae-5ea1-9596-3a289344c3be");

    public static Bitmap? TryCapture(int x, int y, int width, int height)
    {
        if (width < 2 || height < 2)
            return null;

        try
        {
            if (!GraphicsCaptureSession.IsSupported())
                return null;

            var region = new Rectangle(x, y, width, height);
            var screens = System.Windows.Forms.Screen.AllScreens
                .Where(screen => screen.Bounds.IntersectsWith(region))
                .ToArray();
            if (screens.Length == 0)
                return null;

            var result = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                using var graphics = Graphics.FromImage(result);
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                foreach (var screen in screens)
                {
                    using var shot = CaptureMonitor(screen);
                    if (shot == null)
                    {
                        result.Dispose();
                        return null;
                    }

                    var intersection = Rectangle.Intersect(screen.Bounds, region);
                    if (!TryMapSource(shot, screen.Bounds, intersection, out var source))
                    {
                        result.Dispose();
                        return null;
                    }

                    var destination = new Rectangle(
                        intersection.X - region.X,
                        intersection.Y - region.Y,
                        intersection.Width,
                        intersection.Height);
                    graphics.DrawImage(shot, destination, source, GraphicsUnit.Pixel);
                }

                return result;
            }
            catch
            {
                result.Dispose();
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool TryMapSource(Bitmap shot, Rectangle screenBounds, Rectangle intersection, out Rectangle source)
    {
        source = Rectangle.Empty;
        if (screenBounds.Width < 1 || screenBounds.Height < 1 || intersection.Width < 1 || intersection.Height < 1)
            return false;

        var scaleX = shot.Width / (double)screenBounds.Width;
        var scaleY = shot.Height / (double)screenBounds.Height;
        var mapped = new Rectangle(
            (int)Math.Round((intersection.X - screenBounds.X) * scaleX),
            (int)Math.Round((intersection.Y - screenBounds.Y) * scaleY),
            Math.Max(1, (int)Math.Round(intersection.Width * scaleX)),
            Math.Max(1, (int)Math.Round(intersection.Height * scaleY)));
        source = Rectangle.Intersect(mapped, new Rectangle(0, 0, shot.Width, shot.Height));
        return source.Width > 0 && source.Height > 0;
    }

    private static Bitmap? CaptureMonitor(System.Windows.Forms.Screen screen)
    {
        var handle = MonitorHandle(screen.Bounds);
        if (handle == IntPtr.Zero)
            return null;

        using var device = CaptureDevice.Create();
        if (device == null)
            return null;

        var item = CreateItemForMonitor(handle);
        if (item == null)
            return null;

        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            device.WinrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            item.Size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        TryHideBorder(session);

        var slot = new FrameSlot();
        using var arrived = new ManualResetEventSlim(false);
        TypedEventHandler<Direct3D11CaptureFramePool, object> onFrame = (sender, _) =>
        {
            try
            {
                var next = sender.TryGetNextFrame();
                if (next == null)
                    return;
                lock (slot)
                {
                    slot.Pending?.Dispose();
                    slot.Pending = next;
                }

                arrived.Set();
            }
            catch
            {
                arrived.Set();
            }
        };

        pool.FrameArrived += onFrame;
        try
        {
            session.StartCapture();
            var deadline = Environment.TickCount64 + 2000;
            while (Environment.TickCount64 < deadline)
            {
                var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
                if (!arrived.Wait(remaining))
                    break;
                arrived.Reset();
                Direct3D11CaptureFrame? frame;
                lock (slot)
                {
                    frame = slot.Pending;
                    slot.Pending = null;
                }

                if (frame == null)
                    continue;
                using (frame)
                {
                    if (frame.ContentSize.Width < 2 || frame.ContentSize.Height < 2)
                        continue;
                    return CopyFrame(device, frame);
                }
            }

            return null;
        }
        finally
        {
            pool.FrameArrived -= onFrame;
            lock (slot)
            {
                slot.Pending?.Dispose();
                slot.Pending = null;
            }
        }
    }

    private static Bitmap? CopyFrame(CaptureDevice device, Direct3D11CaptureFrame frame)
    {
        var texturePointer = TexturePointer(frame.Surface);
        if (texturePointer == IntPtr.Zero)
            return null;

        using var texture = new ID3D11Texture2D(texturePointer);
        var description = texture.Description;
        var width = Math.Min(frame.ContentSize.Width, (int)description.Width);
        var height = Math.Min(frame.ContentSize.Height, (int)description.Height);
        if (width < 2 || height < 2)
            return null;

        var stagingDescription = new Texture2DDescription
        {
            Width = description.Width,
            Height = description.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = description.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };
        using var staging = device.Device.CreateTexture2D(stagingDescription);
        device.Context.CopyResource(staging, texture);
        var mapped = device.Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var bits = bitmap.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                var rowBytes = width * 4;
                var row = new byte[rowBytes];
                for (var line = 0; line < height; line++)
                {
                    Marshal.Copy(IntPtr.Add(mapped.DataPointer, line * (int)mapped.RowPitch), row, 0, rowBytes);
                    Marshal.Copy(row, 0, IntPtr.Add(bits.Scan0, line * bits.Stride), rowBytes);
                }
            }
            finally
            {
                bitmap.UnlockBits(bits);
            }

            return bitmap;
        }
        finally
        {
            device.Context.Unmap(staging, 0);
        }
    }

    private static IntPtr TexturePointer(IDirect3DSurface surface)
    {
        var native = NativePointer(surface);
        if (native == IntPtr.Zero)
            return IntPtr.Zero;

        var accessIid = Direct3DSurfaceAccessIid;
        var hr = Marshal.QueryInterface(native, ref accessIid, out var access);
        if (hr < 0 || access == IntPtr.Zero)
            return IntPtr.Zero;

        try
        {
            var table = Marshal.ReadIntPtr(access);
            var method = Marshal.ReadIntPtr(table, 3 * IntPtr.Size);
            var getInterface = Marshal.GetDelegateForFunctionPointer<GetInterfaceDelegate>(method);
            var textureIid = Texture2DIid;
            hr = getInterface(access, ref textureIid, out var texture);
            return hr < 0 ? IntPtr.Zero : texture;
        }
        finally
        {
            Marshal.Release(access);
        }
    }

    private static GraphicsCaptureItem? CreateItemForMonitor(IntPtr monitor)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        var hr = WindowsCreateString(className, className.Length, out var classId);
        if (hr < 0)
            return null;

        try
        {
            var interopIid = GraphicsCaptureItemInteropIid;
            hr = RoGetActivationFactory(classId, ref interopIid, out var factory);
            if (hr < 0 || factory == IntPtr.Zero)
                return null;

            try
            {
                var table = Marshal.ReadIntPtr(factory);
                var method = Marshal.ReadIntPtr(table, 4 * IntPtr.Size);
                var create = Marshal.GetDelegateForFunctionPointer<CreateForMonitorDelegate>(method);
                var itemIid = GraphicsCaptureItemIid;
                hr = create(factory, monitor, ref itemIid, out var itemPointer);
                if (hr < 0 || itemPointer == IntPtr.Zero)
                    return null;

                return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPointer);
            }
            finally
            {
                Marshal.Release(factory);
            }
        }
        finally
        {
            WindowsDeleteString(classId);
        }
    }

    private static void TryHideBorder(GraphicsCaptureSession session)
    {
        var session3 = IntPtr.Zero;
        try
        {
            var native = NativePointer(session);
            if (native == IntPtr.Zero)
                return;
            var iid = HideBorderIid;
            if (Marshal.QueryInterface(native, ref iid, out session3) < 0 || session3 == IntPtr.Zero)
                return;
            var table = Marshal.ReadIntPtr(session3);
            var method = Marshal.ReadIntPtr(table, 7 * IntPtr.Size);
            var put = Marshal.GetDelegateForFunctionPointer<PutByteDelegate>(method);
            put(session3, 0);
        }
        catch
        {
            // Windows 10 2004 has no border switch. The capture still proceeds.
        }
        finally
        {
            if (session3 != IntPtr.Zero)
                Marshal.Release(session3);
        }
    }

    private static IntPtr NativePointer(object value)
    {
        if (value is IWinRTObject winrt)
            return winrt.NativeObject.ThisPtr;
        return IntPtr.Zero;
    }

    private static IntPtr MonitorHandle(Rectangle bounds)
    {
        var point = new POINT
        {
            X = bounds.X + Math.Max(0, bounds.Width / 2),
            Y = bounds.Y + Math.Max(0, bounds.Height / 2),
        };
        return MonitorFromPoint(point, 2);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string source, int length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateForMonitorDelegate(IntPtr self, IntPtr monitor, ref Guid iid, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInterfaceDelegate(IntPtr self, ref Guid iid, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutByteDelegate(IntPtr self, byte value);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private sealed class FrameSlot
    {
        public Direct3D11CaptureFrame? Pending;
    }

    private sealed class CaptureDevice : IDisposable
    {
        private CaptureDevice(ID3D11Device device, ID3D11DeviceContext context, IDirect3DDevice winrtDevice)
        {
            Device = device;
            Context = context;
            WinrtDevice = winrtDevice;
        }

        public ID3D11Device Device { get; }
        public ID3D11DeviceContext Context { get; }
        public IDirect3DDevice WinrtDevice { get; }

        public static CaptureDevice? Create()
        {
            if (!TryCreate(DriverType.Hardware, out var device, out var context)
                && !TryCreate(DriverType.Warp, out device, out context))
            {
                return null;
            }

            if (device == null || context == null)
                return null;

            try
            {
                using var dxgi = device.QueryInterface<IDXGIDevice>();
                var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var inspectable);
                Marshal.ThrowExceptionForHR(hr);
                var winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
                return new CaptureDevice(device, context, winrtDevice);
            }
            catch
            {
                device.Dispose();
                context.Dispose();
                return null;
            }
        }

        public void Dispose()
        {
            WinrtDevice.Dispose();
            Context.Dispose();
            Device.Dispose();
        }

        private static bool TryCreate(DriverType driver, out ID3D11Device? device, out ID3D11DeviceContext? context)
        {
            var result = D3D11.D3D11CreateDevice(
                null,
                driver,
                DeviceCreationFlags.BgraSupport,
                Array.Empty<FeatureLevel>(),
                out device,
                out context);
            if (result.Failure || device == null || context == null)
            {
                device?.Dispose();
                context?.Dispose();
                device = null;
                context = null;
                return false;
            }

            return true;
        }

        [DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
    }
}
