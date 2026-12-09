using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace CaptureTranslator
{
    internal static class WindowFrame
    {
        [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICaptureItemInterop
        {
            [PreserveSig] int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr item);
        }

        [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISurfaceInterop
        {
            [PreserveSig] int GetInterface(ref Guid iid, out IntPtr resource);
        }

        [DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr direct3DDevice);

        public static Bitmap Snapshot(IntPtr window, VrGraphics graphics)
        {
            if (!GraphicsCaptureSession.IsSupported()) return null;
            var factory = (ICaptureItemInterop)WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem));
            var itemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            Marshal.ThrowExceptionForHR(factory.CreateForWindow(window, ref itemIid, out IntPtr itemPointer));
            GraphicsCaptureItem item;
            try { item = (GraphicsCaptureItem)Marshal.GetObjectForIUnknown(itemPointer); }
            finally { Marshal.Release(itemPointer); }

            graphics.EnableMultithreadProtection();
            var dxgiIid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(graphics.Device, ref dxgiIid, out IntPtr dxgiDevice));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out IntPtr devicePointer));
                IDirect3DDevice device;
                try { device = (IDirect3DDevice)Marshal.GetObjectForIUnknown(devicePointer); }
                finally { Marshal.Release(devicePointer); }

                using (device)
                using (var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size))
                using (var session = pool.CreateCaptureSession(item))
                {
                    session.StartCapture();
                    var elapsed = Stopwatch.StartNew();
                    while (elapsed.ElapsedMilliseconds < 400)
                    {
                        using (var frame = pool.TryGetNextFrame())
                        {
                            if (frame != null)
                            {
                                var size = frame.ContentSize;
                                using (var surface = frame.Surface)
                                {
                                    var access = (ISurfaceInterop)surface;
                                    var textureIid = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
                                    Marshal.ThrowExceptionForHR(access.GetInterface(ref textureIid, out IntPtr texture));
                                    try
                                    {
                                        var snapshot = graphics.ReadTexture(texture, size.Width, size.Height);
                                        if (snapshot != null) return snapshot;
                                    }
                                    finally { Marshal.Release(texture); }
                                }
                            }
                        }
                        Thread.Sleep(8);
                    }
                    return null;
                }
            }
            finally { Marshal.Release(dxgiDevice); }
        }
    }
}
