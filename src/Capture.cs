using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Valve.VR;

namespace CaptureTranslator
{
    internal static class Capture
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct WindowRect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr window, out WindowRect rect);
        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr window, ref Point point);

        public static Bitmap ScreenRegion(Rectangle bounds)
        {
            var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            try
            {
                using (var g = Graphics.FromImage(bitmap))
                    g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                return bitmap;
            }
            catch { bitmap.Dispose(); throw; }
        }

        public static IntPtr FindVrChatWindow()
        {
            var processes = Process.GetProcessesByName("VRChat");
            try
            {
                foreach (var process in processes)
                {
                    var window = process.MainWindowHandle;
                    if (window == IntPtr.Zero || IsIconic(window) || !GetClientRect(window, out var area)) continue;
                    if (area.Right >= 200 && area.Bottom >= 100) return window;
                }
                return IntPtr.Zero;
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        public static Bitmap VisibleWindow(IntPtr window)
        {
            var origin = Point.Empty;
            if (window == IntPtr.Zero || IsIconic(window) || !GetClientRect(window, out var area) || !ClientToScreen(window, ref origin)) return null;
            var visible = Rectangle.Intersect(new Rectangle(origin.X, origin.Y, area.Right, area.Bottom), SystemInformation.VirtualScreen);
            return visible.Width >= 200 && visible.Height >= 100 ? ScreenRegion(visible) : null;
        }

        public static Rectangle Between(Point a, Point b) => Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    }

    internal sealed class VrGraphics : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct TextureDesc
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MappedResource { public IntPtr Data; public uint RowPitch, DepthPitch; }

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags, IntPtr levels, uint levelCount, uint sdk, out IntPtr device, out uint featureLevel, out IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumAdapters(IntPtr self, uint index, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetResource(IntPtr self, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetDescription(IntPtr self, out TextureDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTexture(IntPtr self, ref TextureDesc desc, IntPtr initial, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResource(IntPtr self, IntPtr target, IntPtr source);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Map(IntPtr self, IntPtr resource, uint subresource, uint mapType, uint flags, out MappedResource output);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void Unmap(IntPtr self, IntPtr resource, uint subresource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetSharedHandle(IntPtr self, out IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UpdateSubresource(IntPtr self, IntPtr target, uint subresource, IntPtr box, IntPtr data, uint pitch, uint depthPitch);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void Flush(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateQuery(IntPtr self, ref QueryDescription description, out IntPtr query);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void EndQuery(IntPtr self, IntPtr query);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryStatus(IntPtr self, IntPtr query, IntPtr data, uint size, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetMultithreadProtected(IntPtr self, int enabled);

        [StructLayout(LayoutKind.Sequential)]
        private struct QueryDescription { public uint Query, MiscFlags; }

        private IntPtr device, context, surface, upload, completionQuery;
        private CopyResource copyResource;
        private UpdateSubresource updateSubresource;
        private Flush flush;
        private EndQuery endQuery;
        private QueryStatus queryStatus;
        public IntPtr Surface => surface;
        public Size SurfaceSize { get; private set; }
        public IntPtr SharedHandle { get; private set; }
        internal IntPtr Device => device;

        private static T Method<T>(IntPtr instance, int index) where T : Delegate
        {
            IntPtr table = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, index * IntPtr.Size));
        }

        internal void EnableMultithreadProtection()
        {
            var iid = new Guid("9b7e4e00-342c-4106-a19f-4f2704f689f0");
            if (Marshal.QueryInterface(context, ref iid, out var multithread) < 0) return;
            try { Method<SetMultithreadProtected>(multithread, 5)(multithread, 1); }
            finally { Marshal.Release(multithread); }
        }

        public VrGraphics(int adapterIndex)
        {
            IntPtr adapter = IntPtr.Zero, factory = IntPtr.Zero;
            try
            {
                var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
                if (adapterIndex >= 0 && CreateDXGIFactory1(ref iid, out factory) >= 0)
                    Method<EnumAdapters>(factory, 12)(factory, (uint)adapterIndex, out adapter);
                int hr = D3D11CreateDevice(adapter, adapter == IntPtr.Zero ? 1u : 0u, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out device, out _, out context);
                Marshal.ThrowExceptionForHR(hr);
                copyResource = Method<CopyResource>(context, 47);
                updateSubresource = Method<UpdateSubresource>(context, 48);
                flush = Method<Flush>(context, 111);
                endQuery = Method<EndQuery>(context, 28);
                queryStatus = Method<QueryStatus>(context, 29);
            }
            catch { Dispose(); throw; }
            finally
            {
                if (adapter != IntPtr.Zero) Marshal.Release(adapter);
                if (factory != IntPtr.Zero) Marshal.Release(factory);
            }
        }

        public void CreateSurface(Size size)
        {
            if (surface != IntPtr.Zero && SurfaceSize == size) return;
            ReleaseSurface();
            var description = new TextureDesc
            {
                Width = (uint)size.Width, Height = (uint)size.Height, MipLevels = 1, ArraySize = 1,
                Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM matches the canvas pixels.
                SampleCount = 1, BindFlags = 0x28, MiscFlags = 2 // SHADER_RESOURCE | RENDER_TARGET, shared legacy handle.
            };
            var create = Method<CreateTexture>(device, 5);
            if (create(device, ref description, IntPtr.Zero, out surface) >= 0)
            {
                var resourceType = new Guid("035f3ab4-482e-4e50-b41f-8a7f8bd8960b"); // IDXGIResource
                if (Marshal.QueryInterface(surface, ref resourceType, out var resource) >= 0)
                {
                    try { if (Method<GetSharedHandle>(resource, 8)(resource, out var handle) >= 0) SharedHandle = handle; }
                    finally { Marshal.Release(resource); }
                }
            }
            description.MiscFlags = 0;
            if (surface == IntPtr.Zero)
                Marshal.ThrowExceptionForHR(create(device, ref description, IntPtr.Zero, out surface));
            SurfaceSize = size;

            // Stage a complete frame before copying it onto the texture SteamVR reads.
            if (SharedHandle != IntPtr.Zero)
            {
                create(device, ref description, IntPtr.Zero, out upload);
                var query = new QueryDescription(); // D3D11_QUERY_EVENT
                Method<CreateQuery>(device, 24)(device, ref query, out completionQuery);
            }
        }

        public void WriteSurface(Bitmap bitmap)
        {
            var source = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                updateSubresource(context, upload == IntPtr.Zero ? surface : upload, 0, IntPtr.Zero, source.Scan0, (uint)source.Stride, 0);
                if (upload != IntPtr.Zero) copyResource(context, surface, upload);
            }
            finally { bitmap.UnlockBits(source); }

            if (completionQuery != IntPtr.Zero) endQuery(context, completionQuery);
            flush(context);
            if (completionQuery == IntPtr.Zero) return;

            // Avoid blocking headset input indefinitely on a busy or resetting GPU.
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 100;
            var pause = new SpinWait();
            while (queryStatus(context, completionQuery, IntPtr.Zero, 0, 1) == 1 && Stopwatch.GetTimestamp() < deadline)
                pause.SpinOnce();
        }

        public void FlushSurface() => flush(context);

        public Bitmap Snapshot(CVRCompositor compositor, EVREye eye)
        {
            IntPtr view = IntPtr.Zero, resource = IntPtr.Zero, texture = IntPtr.Zero;
            try
            {
                if (compositor.GetMirrorTextureD3D11(eye, device, ref view) != EVRCompositorError.None || view == IntPtr.Zero) return null;
                Method<GetResource>(view, 7)(view, out resource);
                if (resource == IntPtr.Zero) return null;
                var iid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                if (Marshal.QueryInterface(resource, ref iid, out texture) < 0) return null;
                return ReadTexture(texture);
            }
            finally
            {
                if (texture != IntPtr.Zero) Marshal.Release(texture);
                if (resource != IntPtr.Zero) Marshal.Release(resource);
                if (view != IntPtr.Zero) compositor.ReleaseMirrorTextureD3D11(view);
            }
        }

        internal Bitmap ReadTexture(IntPtr texture, int contentWidth = 0, int contentHeight = 0)
        {
            Method<GetDescription>(texture, 10)(texture, out var desc);
            bool rgba = desc.Format == 27 || desc.Format == 28 || desc.Format == 29;
            bool bgra = desc.Format == 87 || desc.Format == 88 || (desc.Format >= 90 && desc.Format <= 93);
            if ((!rgba && !bgra) || desc.SampleCount != 1 || desc.Width < 100 || desc.Height < 100 || desc.Width > 8192 || desc.Height > 8192) return null;
            desc.Usage = 3;
            desc.BindFlags = 0;
            desc.CpuAccessFlags = 0x20000;
            desc.MiscFlags = 0;
            if (Method<CreateTexture>(device, 5)(device, ref desc, IntPtr.Zero, out var staging) < 0) return null;
            try
            {
                copyResource(context, staging, texture);
                if (Method<Map>(context, 14)(context, staging, 0, 1, 0, out var mapped) < 0) return null;
                int width = contentWidth > 0 ? Math.Min(contentWidth, (int)desc.Width) : (int)desc.Width;
                int height = contentHeight > 0 ? Math.Min(contentHeight, (int)desc.Height) : (int)desc.Height;
                try { return ReadBitmap(mapped, width, height, rgba); }
                finally { Method<Unmap>(context, 15)(context, staging, 0); }
            }
            finally { Marshal.Release(staging); }
        }

        private static Bitmap ReadBitmap(MappedResource mapped, int width, int height, bool rgba)
        {
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            var row = new byte[width * 4];
            bool visible = false;
            try
            {
                var target = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    for (int y = 0; y < height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(mapped.Data, y * (int)mapped.RowPitch), row, 0, row.Length);
                        if (rgba)
                        {
                            for (int x = 0; x < row.Length; x += 4)
                            {
                                byte red = row[x]; row[x] = row[x + 2]; row[x + 2] = red;
                            }
                        }
                        for (int x = 0; !visible && x < row.Length; x += 4)
                        {
                            visible = (row[x] | row[x + 1] | row[x + 2]) > 12;
                        }
                        Marshal.Copy(row, 0, IntPtr.Add(target.Scan0, y * target.Stride), row.Length);
                    }
                }
                finally { bitmap.UnlockBits(target); }
                if (visible) return bitmap;
                bitmap.Dispose();
                return null;
            }
            catch { bitmap.Dispose(); throw; }
        }

        private void ReleaseSurface()
        {
            SharedHandle = IntPtr.Zero;
            SurfaceSize = Size.Empty;
            if (completionQuery != IntPtr.Zero) { Marshal.Release(completionQuery); completionQuery = IntPtr.Zero; }
            if (upload != IntPtr.Zero) { Marshal.Release(upload); upload = IntPtr.Zero; }
            if (surface != IntPtr.Zero) { Marshal.Release(surface); surface = IntPtr.Zero; }
        }

        public void Dispose()
        {
            ReleaseSurface();
            if (context != IntPtr.Zero) { Marshal.Release(context); context = IntPtr.Zero; }
            if (device != IntPtr.Zero) { Marshal.Release(device); device = IntPtr.Zero; }
        }
    }
}
