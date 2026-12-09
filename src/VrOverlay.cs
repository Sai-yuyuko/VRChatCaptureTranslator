using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using Valve.VR;

namespace CaptureTranslator
{
    internal enum VrSource { LeftEye, RightEye, VrChatWindow }
    internal enum VrViewSize { Large, ExtraLarge, Compact }

    internal sealed class DoublePress
    {
        private long last = -1000;
        private bool down;

        public bool Update(bool pressed, long now)
        {
            bool rising = pressed && !down;
            down = pressed;
            if (!rising) return false;
            if (now - last >= 65 && now - last <= 410)
            {
                last = -1000;
                return true;
            }
            if (now - last >= 65) last = now;
            return false;
        }

        public void Reset() { down = false; last = -1000; }
    }

    internal sealed class VrOverlay : IDisposable
    {
        private enum RenderMode { Auto, SharedSurface, DirectTexture, Raw }
        private const string Key = "vrchat.capture.translator.zh";
        private const string WaitingForSteamVr = "Waiting for SteamVR";
        private const string WaitingForBinding = "SteamVR connected · Waiting for Quest X binding";
        private const float DistanceMeters = 1.50f;
        private const ETrackingUniverseOrigin Origin = ETrackingUniverseOrigin.TrackingUniverseStanding;
        private static readonly uint ActiveSize = (uint)Marshal.SizeOf<VRActiveActionSet_t>();
        private static readonly uint DigitalSize = (uint)Marshal.SizeOf<InputDigitalActionData_t>();
        private static readonly uint PoseSize = (uint)Marshal.SizeOf<InputPoseActionData_t>();
        private static readonly uint StateSize = (uint)Marshal.SizeOf<VRControllerState_t>();
        private static readonly uint EventSize = (uint)Marshal.SizeOf<VREvent_t>();
        private static readonly Size MessageSize = new Size(960, 480);
        private readonly TrackedDevicePose_t[] poses = new TrackedDevicePose_t[64];
        private readonly DoublePress shortcut = new DoublePress();
        private readonly InlineLayer captions = new InlineLayer();
        private readonly Font header = new Font("Segoe UI", 23, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font label = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font body = new Font("Microsoft YaHei UI", 22, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font title = new Font("Segoe UI", 28, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly string files;
        private CVRSystem system;
        private CVROverlay overlay;
        private CVRInput input;
        private VrGraphics graphics;
        private RenderMode renderMode;
        private ulong handle, toggle, select, aim;
        private IntPtr library;
        private bool initialized, visible, choosing, triggerWasDown, triggerReady, redraw;
        private bool working;
        private VRActiveActionSet_t[] idleSets, selectionSets;
        private Bitmap capture, canvas, selectionBackground;
        private byte[] raw;
        private Rectangle imageBounds;
        private Rectangle pendingBox;
        private string sourceLabel;
        private string captureNotice;
        private float panelWidth;
        private Point? cursor, start, end;
        private HmdMatrix34_t transform;
        private long lastDraw;

        public event Action TogglePressed;
        public event Action<Bitmap, Rectangle> Selected;
        public bool IsConnected => system != null;
        public bool IsVisible => visible;
        public bool ShowInPlace { get; private set; }
        public int CaptureId { get; private set; }
        public bool BindingsActive { get; private set; }
        public string Status { get; private set; } = WaitingForSteamVr;
        public string RendererStatus
        {
            get
            {
                switch (renderMode)
                {
                    case RenderMode.SharedSurface: return " · Shared texture";
                    case RenderMode.DirectTexture: return " · Direct3D fallback";
                    case RenderMode.Raw: return " · Bitmap fallback";
                    default: return "";
                }
            }
        }

        public VrOverlay(string appHome) { files = Path.Combine(appHome, "openvr-2.12.14"); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string path, IntPtr reserved, uint flags);

        public static bool ServerRunning()
        {
            var processes = Process.GetProcessesByName("vrserver");
            foreach (var process in processes) process.Dispose();
            return processes.Length != 0;
        }

        private void ExtractAsset(string filename)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(filename))
            using (var target = File.Create(Path.Combine(files, filename))) stream.CopyTo(target);
        }

        public void Connect()
        {
            if (IsConnected) return;
            if (!ServerRunning()) { Status = WaitingForSteamVr; return; }
            try
            {
                if (library == IntPtr.Zero)
                {
                    Directory.CreateDirectory(files);
                    foreach (string file in new[] { "openvr_api.dll", "OpenVR-LICENSE.txt", "actions.json", "quest-touch.json" }) ExtractAsset(file);
                    library = LoadLibraryExW(Path.Combine(files, "openvr_api.dll"), IntPtr.Zero, 0x1100);
                    if (library == IntPtr.Zero) throw new InvalidOperationException("Could not load the OpenVR runtime.");
                }
                EVRInitError error = EVRInitError.None;
                system = OpenVR.Init(ref error, EVRApplicationType.VRApplication_Overlay);
                if (system == null) throw new InvalidOperationException(error.ToString());
                initialized = true;
                overlay = OpenVR.Overlay ?? throw new InvalidOperationException("SteamVR overlay API is unavailable.");
                Check(overlay.CreateOverlay(Key, Program.ProductName, ref handle));
                Check(overlay.SetOverlayTextureColorSpace(handle, EColorSpace.Gamma));
                Check(overlay.SetOverlayFlag(handle, VROverlayFlags.IgnoreTextureAlpha, true));
                try { ConfigureInput(); }
                catch (Exception ex) { input = null; Status = "SteamVR connected · Controller binding failed (" + ex.Message + ")"; return; }
                Status = WaitingForBinding;
            }
            catch (Exception ex) { Disconnect(); Status = "SteamVR connection failed (" + ex.Message + ")"; }
        }

        private void ConfigureInput()
        {
            string manifestFile = Path.Combine(files, "translator.vrmanifest");
            var manifest = new
            {
                source = "builtin", applications = new[] { new
                {
                    app_key = Key, launch_type = "binary", is_dashboard_overlay = true,
                    binary_path_windows = Assembly.GetExecutingAssembly().Location,
                    action_manifest_path = "actions.json",
                    strings = new { en_us = new { name = Program.ProductName, description = "Select and translate text in the SteamVR view" } }
                } }
            };
            File.WriteAllText(manifestFile, new JavaScriptSerializer().Serialize(manifest), new UTF8Encoding(false));
            var apps = OpenVR.Applications;
            if (apps != null)
            {
                var error = apps.AddApplicationManifest(manifestFile, true);
                if (error != EVRApplicationError.None) throw new InvalidOperationException(error.ToString());
                using (var process = Process.GetCurrentProcess())
                {
                    error = apps.IdentifyApplication((uint)process.Id, Key);
                    if (error != EVRApplicationError.None) throw new InvalidOperationException(error.ToString());
                }
            }
            input = OpenVR.Input ?? throw new InvalidOperationException("SteamVR controller input API is unavailable.");
            Check(input.SetActionManifestPath(Path.Combine(files, "actions.json")));
            ulong shortcutSet = 0, selectionSet = 0;
            Check(input.GetActionSetHandle("/actions/shortcut", ref shortcutSet));
            Check(input.GetActionSetHandle("/actions/selection", ref selectionSet));
            Check(input.GetActionHandle("/actions/shortcut/in/toggle", ref toggle));
            Check(input.GetActionHandle("/actions/selection/in/select", ref select));
            Check(input.GetActionHandle("/actions/selection/in/aim", ref aim));
            idleSets = new[] { new VRActiveActionSet_t { ulActionSet = shortcutSet } };
            var settingsError = EVRSettingsError.None;
            bool canOverride = OpenVR.Settings != null && OpenVR.Settings.GetBool(OpenVR.k_pch_SteamVR_Section, OpenVR.k_pch_SteamVR_AllowGlobalActionSetPriority, ref settingsError);
            selectionSets = new[] { idleSets[0], new VRActiveActionSet_t { ulActionSet = selectionSet, nPriority = canOverride ? OpenVR.k_nActionSetOverlayGlobalPriorityMin : 0 } };
        }

        private static void Check(EVROverlayError error) { if (error != EVROverlayError.None) throw new InvalidOperationException(error.ToString()); }
        private static void Check(EVRInputError error) { if (error != EVRInputError.None) throw new InvalidOperationException(error.ToString()); }

        public void Tick(long now)
        {
            if (!IsConnected) return;
            var vrEvent = new VREvent_t();
            while (system.PollNextEvent(ref vrEvent, EventSize))
            {
                if (vrEvent.eventType != (uint)EVREventType.VREvent_Quit) continue;
                system.AcknowledgeQuit_Exiting();
                Disconnect();
                return;
            }
            if (overlay.IsDashboardVisible()) { shortcut.Reset(); triggerReady = false; return; }
            if (input != null) input.UpdateActionState(choosing ? selectionSets : idleSets, ActiveSize);
            bool pressed = Button(toggle, ETrackedControllerRole.LeftHand, EVRButtonId.k_EButton_A, out bool bound);
            if (bound != BindingsActive || Status == WaitingForBinding)
            {
                BindingsActive = bound;
                if (input != null) Status = bound ? "SteamVR connected · Quest X binding active" : WaitingForBinding;
            }
            if (shortcut.Update(pressed, now)) TogglePressed?.Invoke();
            if (!choosing) return;

            bool trigger = Button(select, ETrackedControllerRole.RightHand, EVRButtonId.k_EButton_SteamVR_Trigger, out _);
            Point? hit = PointAtPanel();
            Point? oldStart = start, oldEnd = end;
            if (!trigger) triggerReady = true;
            if (!working && triggerReady && trigger && !triggerWasDown && hit.HasValue && imageBounds.Contains(hit.Value))
            {
                start = end = hit;
            }
            if (start.HasValue && hit.HasValue) end = ClampToImage(hit.Value);
            if (!trigger && triggerWasDown && start.HasValue && end.HasValue)
            {
                var box = Capture.Between(start.Value, end.Value);
                start = end = null;
                if (box.Width >= 5 && box.Height >= 5)
                {
                    Rectangle region = SourceRegion(box, imageBounds, capture.Size);
                    Bitmap crop = capture.Clone(region, PixelFormat.Format32bppArgb);
                    triggerWasDown = false;
                    try
                    {
                        if (ShowInPlace)
                        {
                            working = true;
                            pendingBox = box;
                            captureNotice = "Recognizing and translating text…";
                            DrawSelection();
                        }
                        else ShowResult("Recognizing and translating text…", "");
                        if (Selected == null) crop.Dispose();
                        else Selected(crop, region);
                    }
                    catch { crop.Dispose(); throw; }
                    return;
                }
            }
            Point? visibleHit = hit.HasValue && imageBounds.Contains(hit.Value) ? hit : null;
            redraw |= cursor != visibleHit || oldStart != start || oldEnd != end;
            cursor = visibleHit;
            triggerWasDown = trigger;
            if (redraw && now - lastDraw >= (renderMode == RenderMode.Raw ? 120 : 33))
            {
                DrawSelection();
                lastDraw = now;
                redraw = false;
            }
        }

        private bool Button(ulong action, ETrackedControllerRole role, EVRButtonId button, out bool isBound)
        {
            var data = new InputDigitalActionData_t();
            isBound = input != null && input.GetDigitalActionData(action, ref data, DigitalSize, 0) == EVRInputError.None && data.bActive;
            if (isBound) return data.bState;
            uint index = system.GetTrackedDeviceIndexForControllerRole(role);
            var legacy = new VRControllerState_t();
            return index < poses.Length && system.GetControllerState(index, ref legacy, StateSize) && (legacy.ulButtonPressed & (1UL << (int)button)) != 0;
        }

        public void Begin(VrSource source, VrViewSize viewSize, bool showInPlace)
        {
            if (!IsConnected) return;
            Close();
            ShowInPlace = showInPlace;
            system.GetDeviceToAbsoluteTrackingPose(Origin, 0, poses);
            if (!poses[0].bPoseIsValid) { Status = "SteamVR connected · Headset tracking unavailable"; return; }
            transform = poses[0].mDeviceToAbsoluteTracking;
            transform.m3 -= transform.m2 * DistanceMeters;
            transform.m7 -= transform.m6 * DistanceMeters;
            transform.m11 -= transform.m10 * DistanceMeters;
            panelWidth = WidthFor(viewSize);
            Check(overlay.SetOverlayWidthInMeters(handle, panelWidth));
            Check(overlay.SetOverlayTransformAbsolute(handle, Origin, ref transform));

            try
            {
                if (graphics == null)
                {
                    int adapterIndex = -1;
                    system.GetDXGIOutputInfo(ref adapterIndex);
                    graphics = new VrGraphics(adapterIndex);
                }
                if (source != VrSource.VrChatWindow)
                {
                    var compositor = OpenVR.Compositor;
                    var eye = source == VrSource.RightEye ? EVREye.Eye_Right : EVREye.Eye_Left;
                    if (compositor != null) capture = graphics.Snapshot(compositor, eye);
                    sourceLabel = eye == EVREye.Eye_Right ? "SteamVR right eye" : "SteamVR left eye";
                }
            }
            catch (Exception ex) when (IsCaptureUnavailable(ex)) { capture = null; }

            if (capture == null)
            {
                var window = Capture.FindVrChatWindow();
                if (window != IntPtr.Zero)
                {
                    try { if (graphics != null) capture = WindowFrame.Snapshot(window, graphics); }
                    catch (Exception ex) when (IsCaptureUnavailable(ex)) { capture = null; }
                    sourceLabel = "VRChat window";
                    if (capture == null)
                    {
                        capture = Capture.VisibleWindow(window);
                        sourceLabel = "Visible VRChat window";
                    }
                }
            }
            if (capture == null)
            {
                ShowResult("Could not capture VRChat", "Open VRChat and keep its PC window restored. Then double-press left X to try again.");
                return;
            }

            imageBounds = FitPreview(capture.Size, out var canvasSize);
            PrepareCanvas(canvasSize);
            choosing = true;
            triggerReady = false;
            PrepareSelectionBackground();
            DrawSelection();
            Show();
        }

        private static bool IsCaptureUnavailable(Exception error) => error is ExternalException || error is InvalidOperationException ||
            error is InvalidCastException || error is TypeLoadException || error is MissingMethodException || error is UnauthorizedAccessException;

        internal static float WidthFor(VrViewSize size)
        {
            switch (size)
            {
                case VrViewSize.ExtraLarge: return 2.65f;
                case VrViewSize.Compact: return 1.30f;
                default: return 2.08f;
            }
        }

        internal static Rectangle FitPreview(Size source, out Size panel)
        {
            const int margin = 8, headerHeight = 38, footerHeight = 28;
            double scale = Math.Min(1184.0 / source.Width, 1000.0 / source.Height);
            int width = Math.Max(1, (int)Math.Round(source.Width * scale));
            int height = Math.Max(1, (int)Math.Round(source.Height * scale));
            panel = new Size(Math.Max(680, width + 2 * margin), Math.Max(400, headerHeight + height + footerHeight));
            return new Rectangle((panel.Width - width) / 2, headerHeight + (panel.Height - headerHeight - footerHeight - height) / 2, width, height);
        }

        private Point? PointAtPanel()
        {
            if (canvas == null) return null;
            var actionPose = new InputPoseActionData_t();
            HmdMatrix34_t hand;
            if (input != null && input.GetPoseActionDataForNextFrame(aim, Origin, ref actionPose, PoseSize, 0) == EVRInputError.None && actionPose.bActive && actionPose.pose.bPoseIsValid)
                hand = actionPose.pose.mDeviceToAbsoluteTracking;
            else
            {
                uint index = system.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.RightHand);
                system.GetDeviceToAbsoluteTrackingPose(Origin, 0, poses);
                if (index >= poses.Length || !poses[index].bPoseIsValid) return null;
                hand = poses[index].mDeviceToAbsoluteTracking;
            }
            var ray = new Vector3(-hand.m2, -hand.m6, -hand.m10);
            var position = new Vector3(hand.m3, hand.m7, hand.m11);
            return Project(transform, canvas.Size, panelWidth, position, ray);
        }

        internal static Point? Project(HmdMatrix34_t panel, Size pixels, float widthMeters, Vector3 position, Vector3 ray)
        {
            var normal = new Vector3(panel.m2, panel.m6, panel.m10);
            var center = new Vector3(panel.m3, panel.m7, panel.m11);
            var right = new Vector3(panel.m0, panel.m4, panel.m8);
            var up = new Vector3(panel.m1, panel.m5, panel.m9);
            float denominator = Vector3.Dot(ray, normal);
            if (denominator >= -0.015f) return null;
            float distance = Vector3.Dot(center - position, normal) / denominator;
            if (distance <= 0 || distance > 20) return null;
            var local = position + ray * distance - center;
            float px = (0.5f + Vector3.Dot(local, right) / widthMeters) * pixels.Width;
            float py = pixels.Height * 0.5f - Vector3.Dot(local, up) / widthMeters * pixels.Width;
            return new Point((int)Math.Floor(px), (int)Math.Floor(py));
        }

        private Point ClampToImage(Point p) => new Point(Math.Max(imageBounds.Left, Math.Min(imageBounds.Right, p.X)), Math.Max(imageBounds.Top, Math.Min(imageBounds.Bottom, p.Y)));

        internal static Rectangle SourceRegion(Rectangle box, Rectangle image, Size source)
        {
            box.Intersect(image);
            if (box.Width <= 0 || box.Height <= 0) return Rectangle.Empty;
            long x = source.Width, y = source.Height;
            return Rectangle.FromLTRB((int)((box.Left - image.Left) * x / image.Width), (int)((box.Top - image.Top) * y / image.Height),
                (int)(((box.Right - image.Left) * x + image.Width - 1) / image.Width),
                (int)(((box.Bottom - image.Top) * y + image.Height - 1) / image.Height));
        }

        internal static Rectangle PreviewRegion(Rectangle sourceRegion, Size source, Rectangle image)
        {
            var projected = Rectangle.FromLTRB(image.Left + (int)((long)sourceRegion.Left * image.Width / source.Width),
                image.Top + (int)((long)sourceRegion.Top * image.Height / source.Height),
                image.Left + (int)(((long)sourceRegion.Right * image.Width + source.Width - 1) / source.Width),
                image.Top + (int)(((long)sourceRegion.Bottom * image.Height + source.Height - 1) / source.Height));
            return Rectangle.Intersect(projected, image);
        }

        private void PrepareCanvas(Size size)
        {
            if (canvas != null && canvas.Size == size) return;
            canvas?.Dispose();
            canvas = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        }

        private void PrepareSelectionBackground()
        {
            selectionBackground = new Bitmap(canvas.Width, canvas.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(selectionBackground))
            using (var rightAlign = new StringFormat { Alignment = StringAlignment.Far })
            {
                g.Clear(Color.FromArgb(20, 26, 37));
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawString("Select text to translate", header, Brushes.White, 10, 3);
                g.DrawString(sourceLabel, label, Brushes.LightGray, new RectangleF(0, 10, canvas.Width - 12, 24), rightAlign);
                g.DrawImage(capture, imageBounds);
            }
        }

        private void DrawSelection()
        {
            using (var g = Graphics.FromImage(canvas))
            using (var line = new Pen(Color.FromArgb(135, 240, 220), 2))
            using (var fill = new SolidBrush(Color.FromArgb(56, 135, 240, 220)))
            using (var footer = new StringFormat { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
            {
                g.DrawImageUnscaled(selectionBackground, 0, 0);
                captions.Draw(g);
                if (working) g.DrawRectangle(line, pendingBox);
                if (start.HasValue && end.HasValue)
                {
                    var box = Capture.Between(start.Value, end.Value);
                    g.FillRectangle(fill, box);
                    g.DrawRectangle(line, box);
                }
                if (cursor is Point p)
                {
                    g.DrawEllipse(Pens.Black, p.X - 7, p.Y - 7, 14, 14);
                    g.DrawEllipse(line, p.X - 6, p.Y - 6, 12, 12);
                }
                const string hint = "Hold right trigger and drag · Release to translate · Double-press left X to close";
                g.DrawString(captureNotice ?? hint, label, Brushes.LightGray, new RectangleF(10, canvas.Height - 23, canvas.Width - 20, 21), footer);
            }
            Upload();
        }

        public void ShowInlineResult(Rectangle region, RecognizedText reading, string text, bool success)
        {
            working = false;
            if (success)
            {
                var selection = PreviewRegion(region, capture.Size, imageBounds);
                var words = PreviewRegion(InlineLayer.InCapture(region, reading), capture.Size, imageBounds);
                captions.Add(selection, words, reading.LineCount, text, imageBounds);
                captureNotice = null;
            }
            else captureNotice = text;
            DrawSelection();
        }

        public void ShowResult(string text, string original)
        {
            choosing = false;
            ReleaseCapture();
            if (canvas == null) PrepareCanvas(MessageSize);
            using (var g = Graphics.FromImage(canvas))
            using (var accent = new SolidBrush(Color.FromArgb(135, 240, 220)))
            using (var format = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.LineLimit })
            {
                g.Clear(Color.FromArgb(20, 26, 37));
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.DrawString("Simplified Chinese", title, accent, 24, 22);
                int originalHeight = original.Length == 0 ? 0 : Math.Min(120, canvas.Height / 4);
                int footerTop = canvas.Height - 36;
                int originalTop = footerTop - originalHeight - 14;
                g.DrawString(text, body, Brushes.White, new RectangleF(26, 80, canvas.Width - 52, originalTop - 92), format);
                if (original.Length > 0)
                    g.DrawString(original, label, Brushes.LightGray, new RectangleF(26, originalTop, canvas.Width - 52, originalHeight), format);
                g.DrawString("Double-press left X or keyboard X to close", label, Brushes.LightGray, 24, footerTop);
            }
            Upload();
            Show();
        }

        private void Show()
        {
            if (visible) return;
            Check(overlay.ShowOverlay(handle));
            visible = true;
        }

        private void Upload()
        {
            if (renderMode != RenderMode.Raw && graphics != null)
            {
                try
                {
                    if (graphics.Surface != IntPtr.Zero && graphics.SurfaceSize != canvas.Size)
                    {
                        Check(overlay.ClearOverlayTexture(handle));
                        renderMode = RenderMode.Auto;
                    }
                    graphics.CreateSurface(canvas.Size);
                    graphics.WriteSurface(canvas);
                    if (renderMode == RenderMode.Auto && graphics.SharedHandle != IntPtr.Zero)
                    {
                        var shared = new Texture_t { handle = graphics.SharedHandle, eType = ETextureType.DXGISharedHandle, eColorSpace = EColorSpace.Gamma };
                        if (overlay.SetOverlayTexture(handle, ref shared) == EVROverlayError.None)
                            renderMode = RenderMode.SharedSurface;
                    }
                    if (renderMode == RenderMode.SharedSurface)
                    {
                        // Signal new content without replacing the compositor's texture.
                        var bounds = new VRTextureBounds_t { uMax = 1, vMax = 1 };
                        Check(overlay.SetOverlayTextureBounds(handle, ref bounds));
                        return;
                    }

                    var direct = new Texture_t { handle = graphics.Surface, eType = ETextureType.DirectX, eColorSpace = EColorSpace.Gamma };
                    Check(overlay.SetOverlayTexture(handle, ref direct));
                    graphics.FlushSurface();
                    renderMode = RenderMode.DirectTexture;
                    return;
                }
                catch (Exception ex) when (ex is ExternalException || ex is InvalidOperationException)
                {
                    renderMode = RenderMode.Raw;
                }
            }
            else renderMode = RenderMode.Raw;
            UploadRaw();
        }

        private void UploadRaw()
        {
            const int compatibilityPixels = 944 * 624;
            int pixels = canvas.Width * canvas.Height;
            if (pixels <= compatibilityPixels) { UploadRaw(canvas); return; }
            double scale = Math.Sqrt((double)compatibilityPixels / pixels);
            using (var preview = new Bitmap((int)(canvas.Width * scale), (int)(canvas.Height * scale), PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(preview))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(canvas, new Rectangle(Point.Empty, preview.Size));
                }
                UploadRaw(preview);
            }
        }

        private void UploadRaw(Bitmap bitmap)
        {
            var bits = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowSize = bitmap.Width * 4, length = rowSize * bitmap.Height;
                if (raw == null || raw.Length != length) raw = new byte[length];
                if (bits.Stride == rowSize) Marshal.Copy(bits.Scan0, raw, 0, length);
                else for (int row = 0; row < bitmap.Height; row++) Marshal.Copy(IntPtr.Add(bits.Scan0, row * bits.Stride), raw, row * rowSize, rowSize);
                for (int i = 0; i < raw.Length; i += 4)
                {
                    byte blue = raw[i]; raw[i] = raw[i + 2]; raw[i + 2] = blue;
                }
            }
            finally { bitmap.UnlockBits(bits); }
            var pinned = GCHandle.Alloc(raw, GCHandleType.Pinned);
            try { Check(overlay.SetOverlayRaw(handle, pinned.AddrOfPinnedObject(), (uint)bitmap.Width, (uint)bitmap.Height, 4)); }
            finally { pinned.Free(); }
        }

        private void ReleaseCapture()
        {
            capture?.Dispose(); capture = null;
            selectionBackground?.Dispose(); selectionBackground = null;
        }

        public void Close()
        {
            if (handle != 0 && visible) overlay?.HideOverlay(handle);
            CaptureId++;
            visible = choosing = working = triggerReady = triggerWasDown = redraw = false;
            cursor = start = end = null;
            captureNotice = null;
            captions.Clear();
            lastDraw = -1000;
            ReleaseCapture();
            canvas?.Dispose(); canvas = null;
        }

        public void Disconnect()
        {
            Close();
            if (handle != 0) overlay?.DestroyOverlay(handle);
            handle = 0;
            graphics?.Dispose(); graphics = null;
            renderMode = RenderMode.Auto;
            if (initialized) OpenVR.Shutdown();
            initialized = BindingsActive = false;
            system = null; overlay = null; input = null;
            shortcut.Reset();
            Status = WaitingForSteamVr;
        }

        public void Dispose()
        {
            Disconnect();
            header.Dispose(); label.Dispose(); body.Dispose(); title.Dispose();
        }
    }
}
