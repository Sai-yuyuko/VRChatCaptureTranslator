using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("VRChat Capture Translator")]
[assembly: AssemblyDescription("OCR and translation for SteamVR and Windows screen captures")]
[assembly: AssemblyProduct("VRChat Capture Translator")]
[assembly: AssemblyVersion("0.3.1.0")]
[assembly: AssemblyFileVersion("0.3.1.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace CaptureTranslator
{
    internal static class Program
    {
        internal const string ProductName = "VRChat Capture Translator";

        [STAThread]
        private static void Main()
        {
            var english = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentUICulture = english;
            Thread.CurrentThread.CurrentUICulture = english;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var instance = new Mutex(true, "Local\\VRChatCaptureTranslator", out bool available))
            {
                if (!available)
                {
                    MessageBox.Show("The translator is already running. Open it from the taskbar or system tray.", ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                using (var app = new SetupWindow()) Application.Run(app);
            }
        }
    }

    internal sealed class SetupWindow : Form
    {
        private const int ContentWidth = 650;
        private static readonly Color Ink = Color.FromArgb(21, 38, 57);
        private static readonly Color Muted = Color.FromArgb(69, 90, 114);
        private static readonly Color Accent = Color.FromArgb(30, 92, 149);
        private static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRChatCaptureTranslator");
        private readonly string consentPath = Path.Combine(Home, "online-translation.enabled");
        private readonly string viewSettingsPath = Path.Combine(Home, "vr-view.txt");
        private readonly VrOverlay vr = new VrOverlay(Home);
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly DoublePress keyboard = new DoublePress();
        private readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 16 };
        private readonly CheckBox online, keyboardEnabled, inPlace;
        private readonly ComboBox language, captureSource, viewSize;
        private readonly Label connection, ocrStatus, notice;
        private readonly Button inHeadset;
        private readonly NotifyIcon tray;
        private DesktopSelection selection;
        private ResultWindow result;
        private CancellationTokenSource operation;
        private long nextConnectionCheck;
        private bool closing, workingInHeadset, consent;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        public SetupWindow()
        {
            Text = Program.ProductName;
            Icon = SystemIcons.Application;
            Font = new Font("Segoe UI", 10);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(702, 530);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            BackColor = Color.FromArgb(237, 243, 248);
            ForeColor = Ink;

            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(24, 18, 24, 14), AutoScroll = true };
            var title = new Label { Text = Text, AutoSize = true, Font = new Font(Font.FontFamily, 22, FontStyle.Bold), Margin = new Padding(0) };
            flow.Controls.Add(title);
            var version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            flow.Controls.Add(Info("Quest 3 + Virtual Desktop · v" + version, 25));
            connection = Info("Waiting for SteamVR", 35);
            connection.TextAlign = ContentAlignment.MiddleLeft;
            connection.Padding = new Padding(12, 0, 8, 0);
            connection.ForeColor = Accent;
            connection.BackColor = Color.FromArgb(218, 233, 247);
            connection.Margin = new Padding(0, 4, 0, 10);
            flow.Controls.Add(connection);
            flow.Controls.Add(Info("Double-press left X. Hold the right trigger and drag to select text.", 29));

            var captureSettings = Section(122);
            var viewRow = SettingsRow();
            viewRow.Controls.Add(new Label { Text = "Headset source", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
            captureSource = SelectionBox(176);
            captureSource.Items.AddRange(new object[] { "SteamVR left eye", "SteamVR right eye", "VRChat window" });
            viewRow.Controls.Add(captureSource);
            viewRow.Controls.Add(new Label { Text = "Panel size", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
            viewSize = SelectionBox(146);
            viewSize.Items.AddRange(new object[] { "Large (default)", "Extra large", "Compact" });
            viewRow.Controls.Add(viewSize);
            captureSettings.Controls.Add(viewRow);

            var row = SettingsRow();
            row.Controls.Add(new Label { Text = "Source language", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
            language = SelectionBox(145);
            language.Items.AddRange(new object[] { "Auto (JP / EN)", "Japanese", "English" });
            language.SelectedIndex = 0;
            row.Controls.Add(language);
            var addLanguage = ActionButton("Windows languages", 172);
            addLanguage.Click += (sender, e) =>
            {
                try { Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true }); }
                catch (Exception ex) { SetNotice(ex.Message); }
            };
            row.Controls.Add(addLanguage);
            var refresh = ActionButton("Refresh OCR", 130);
            refresh.Click += (sender, e) => RefreshOcr();
            row.Controls.Add(refresh);
            captureSettings.Controls.Add(row);
            ocrStatus = Info("Checking Windows OCR…", 23);
            ocrStatus.Width = ContentWidth - 30;
            captureSettings.Controls.Add(ocrStatus);
            flow.Controls.Add(captureSettings);

            var preferences = Section(122);
            consent = File.Exists(consentPath);
            online = Preference("Allow online translation (sends recognized text to MyMemory)", consent);
            online.CheckedChanged += (sender, e) => ChangeConsent();
            inPlace = Preference("Show translations on the captured image", true);
            keyboardEnabled = Preference("Enable double-press X for desktop capture", true);
            preferences.Controls.Add(inPlace);
            preferences.Controls.Add(online);
            preferences.Controls.Add(keyboardEnabled);
            LoadViewSettings();
            captureSource.SelectedIndexChanged += (sender, e) => SaveViewSettings();
            viewSize.SelectedIndexChanged += (sender, e) => SaveViewSettings();
            inPlace.CheckedChanged += (sender, e) => SaveViewSettings();
            flow.Controls.Add(preferences);

            var buttons = new FlowLayoutPanel { Width = ContentWidth, Height = 45, WrapContents = false, Margin = new Padding(0, 6, 0, 2) };
            var test = ActionButton("Capture desktop", 162, true);
            test.Click += (sender, e) => StartDesktop(true);
            inHeadset = ActionButton("Open in headset", 152);
            inHeadset.Enabled = false;
            inHeadset.Click += (sender, e) => ToggleHeadset();
            var hide = ActionButton("Minimize to tray", 152);
            hide.Click += (sender, e) => Hide();
            buttons.Controls.Add(test);
            buttons.Controls.Add(inHeadset);
            buttons.Controls.Add(hide);
            flow.Controls.Add(buttons);
            notice = Info("", 42);
            notice.Visible = false;
            flow.Controls.Add(notice);
            Controls.Add(flow);

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open settings", null, (sender, e) => ShowSetup());
            menu.Items.Add("Capture desktop", null, (sender, e) => StartDesktop(false));
            menu.Items.Add("Project license", null, (sender, e) => ShowLicense("Project-LICENSE.txt", "Project license"));
            menu.Items.Add("OpenVR license", null, (sender, e) => ShowLicense("OpenVR-LICENSE.txt", "OpenVR license"));
            menu.Items.Add("Exit", null, (sender, e) => Close());
            tray = new NotifyIcon { Text = Text, Icon = Icon, Visible = true, ContextMenuStrip = menu };
            tray.DoubleClick += (sender, e) => ShowSetup();
            vr.TogglePressed += ToggleHeadset;
            vr.Selected += (bitmap, region) => StartTranslation(bitmap, region, true);
            tick.Tick += (sender, e) => Poll();
            Shown += (sender, e) => { RefreshOcr(); tick.Start(); };
        }

        private static void ShowLicense(string resourceName, string title)
        {
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            using (var reader = new StreamReader(resource)) MessageBox.Show(reader.ReadToEnd(), title);
        }

        private static Label Info(string text, int height) => new Label
        {
            Text = text, AutoSize = false, Width = ContentWidth, Height = height,
            ForeColor = Muted, Margin = new Padding(0, 2, 0, 0)
        };

        private static FlowLayoutPanel Section(int height) => new FlowLayoutPanel
        {
            Width = ContentWidth, Height = height, BackColor = Color.White, Padding = new Padding(12, 8, 12, 8),
            Margin = new Padding(0, 0, 0, 10), FlowDirection = FlowDirection.TopDown, WrapContents = false
        };

        private static FlowLayoutPanel SettingsRow() => new FlowLayoutPanel
        {
            Width = ContentWidth - 24, Height = 38, WrapContents = false, Margin = new Padding(0, 1, 0, 1)
        };

        private static ComboBox SelectionBox(int width) => new ComboBox
        {
            Width = width, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(238, 244, 249),
            DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 3, 12, 0)
        };

        private static CheckBox Preference(string text, bool enabled) => new CheckBox
        {
            AutoSize = true, Text = text, Checked = enabled, Margin = new Padding(0, 3, 0, 4)
        };

        private static Button ActionButton(string text, int width, bool primary = false)
        {
            var button = new Button
            {
                Text = text, Width = width, Height = 34, Margin = new Padding(0, 1, 8, 0), FlatStyle = FlatStyle.Flat,
                BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Ink, UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(181, 200, 219);
            button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(22, 71, 121) : Color.FromArgb(230, 240, 250);
            return button;
        }

        private void ShowSetup() { Show(); WindowState = FormWindowState.Normal; Activate(); }
        private void SetNotice(string value) { notice.Text = value; notice.Visible = !string.IsNullOrWhiteSpace(value); }

        private void LoadViewSettings()
        {
            captureSource.SelectedIndex = 0;
            viewSize.SelectedIndex = 0;
            try
            {
                if (!File.Exists(viewSettingsPath)) return;
                string[] settings = File.ReadAllLines(viewSettingsPath);
                if (settings.Length > 0 && int.TryParse(settings[0], out int source) && source >= 0 && source < captureSource.Items.Count)
                    captureSource.SelectedIndex = source;
                if (settings.Length > 1 && int.TryParse(settings[1], out int size) && size >= 0 && size < viewSize.Items.Count)
                    viewSize.SelectedIndex = size;
                if (settings.Length > 2 && bool.TryParse(settings[2], out bool showInPlace)) inPlace.Checked = showInPlace;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void SaveViewSettings()
        {
            try
            {
                Directory.CreateDirectory(Home);
                File.WriteAllLines(viewSettingsPath, new[] { captureSource.SelectedIndex.ToString(), viewSize.SelectedIndex.ToString(), inPlace.Checked.ToString() });
                SetNotice("Settings saved for the next capture.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                SetNotice("The settings apply for this session. Saving them for the next launch failed.");
            }
        }

        private void ChangeConsent()
        {
            if (online.Checked == consent) return;
            try
            {
                if (online.Checked) { Directory.CreateDirectory(Home); File.WriteAllText(consentPath, "true"); }
                else File.Delete(consentPath);
                consent = online.Checked;
                if (!consent && operation != null) { CloseHeadset(); CloseDesktop(); }
                SetNotice(consent ? "Online translation is on." : "Online translation is off.");
            }
            catch (Exception ex) { online.Checked = consent; SetNotice("Could not save settings. " + ex.Message); }
        }

        private void RefreshOcr()
        {
            try
            {
                string[] tags = Recognition.Languages;
                string Check(string prefix) => tags.Any(tag => tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ? "available" : "needs installation";
                ocrStatus.Text = "Windows OCR · Japanese " + Check("ja") + " · English " + Check("en");
            }
            catch (Exception ex) { ocrStatus.Text = "Could not check Windows OCR"; SetNotice(ex.Message); }
        }

        private static bool IsDown(Keys key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;

        private void Poll()
        {
            long now = clock.ElapsedMilliseconds;
            if (now >= nextConnectionCheck)
            {
                nextConnectionCheck = now + 2500;
                if (vr.IsConnected && !VrOverlay.ServerRunning()) vr.Disconnect();
                if (!vr.IsConnected) vr.Connect();
            }
            try { vr.Tick(now); }
            catch (Exception ex) { SetNotice("SteamVR overlay error. " + ex.Message); vr.Close(); }
            string connectionStatus = vr.Status + vr.RendererStatus;
            if (connection.Text != connectionStatus) connection.Text = connectionStatus;
            if (inHeadset.Enabled != vr.IsConnected) inHeadset.Enabled = vr.IsConnected;
            if (keyboardEnabled.Checked && !IsDown(Keys.ControlKey) && !IsDown(Keys.Menu) && !IsDown(Keys.ShiftKey) && !IsDown(Keys.LWin) && !IsDown(Keys.RWin))
            {
                if (keyboard.Update(IsDown(Keys.X), now))
                {
                    if (vr.IsVisible) CloseHeadset();
                    else if (selection != null && !selection.IsDisposed) selection.Close();
                    else if (result != null && !result.IsDisposed) result.Close();
                    else StartDesktop(Visible && Form.ActiveForm == this);
                }
            }
            else keyboard.Reset();
        }

        private void ToggleHeadset()
        {
            if (vr.IsVisible) { CloseHeadset(); return; }
            if (!vr.IsConnected) return;
            CloseDesktop();
            try { vr.Begin((VrSource)captureSource.SelectedIndex, (VrViewSize)viewSize.SelectedIndex, inPlace.Checked); }
            catch (Exception ex) { vr.Close(); SetNotice("Could not open the headset overlay. " + ex.Message); }
        }

        private void CloseHeadset()
        {
            if (workingInHeadset) CancelOperation();
            vr.Close();
        }

        private void CloseDesktop()
        {
            selection?.Close();
            result?.Close();
            if (!workingInHeadset) CancelOperation();
        }

        private void StartDesktop(bool hideSetup)
        {
            if (closing || selection != null) return;
            CloseHeadset();
            CloseDesktop();
            if (hideSetup && Visible) { Hide(); DwmFlush(); }
            try
            {
                var current = new DesktopSelection(Screen.FromPoint(Cursor.Position).Bounds, inPlace.Checked);
                selection = current;
                current.RegionSelected += (bitmap, region) => StartTranslation(bitmap, region, false, current);
                current.FormClosed += (sender, e) =>
                {
                    selection = null;
                    if (current.Selection != null && !closing) StartTranslation(current.Selection, Rectangle.Empty, false);
                    else
                    {
                        if (current.ShowInPlace && !workingInHeadset) CancelOperation();
                        current.Selection?.Dispose();
                        if (hideSetup && !closing) ShowSetup();
                    }
                };
                current.Show();
                current.Activate();
            }
            catch (Exception ex) { selection = null; if (hideSetup) ShowSetup(); SetNotice("Screen capture failed. " + ex.Message); }
        }

        private void CancelOperation()
        {
            var current = operation;
            operation = null;
            current?.Cancel();
        }

        private async void StartTranslation(Bitmap bitmap, Rectangle region, bool headset, DesktopSelection desktop = null)
        {
            using (bitmap)
            using (var current = new CancellationTokenSource())
            {
                CancelOperation();
                if (closing) return;
                operation = current;
                workingInHeadset = headset;
                int captureId = vr.CaptureId;
                var mode = (SourceMode)language.SelectedIndex;
                bool useOnline = consent;
                if (!headset && desktop == null)
                {
                    var window = new ResultWindow();
                    result = window;
                    window.FormClosed += (sender, e) =>
                    {
                        if (result == window) result = null;
                        if (operation == current) CancelOperation();
                    };
                    window.Show();
                }

                RecognizedText recognized = null;
                string translation;
                bool success = false;
                try
                {
                    recognized = await Task.Run(() => Recognition.Read(bitmap, mode, current.Token), current.Token);
                    if (string.IsNullOrWhiteSpace(recognized.Text)) translation = "No text found. Select a full line, or move closer and try again.";
                    else if (!useOnline) translation = "Text recognized. Enable Allow online translation in the settings window, then select the text again.";
                    else
                    {
                        try { translation = await Translation.Translate(recognized, current.Token); success = true; }
                        catch (HttpRequestException) { translation = "Could not reach the translation service. Check your connection and try again."; }
                        catch (OperationCanceledException) when (!current.IsCancellationRequested) { translation = "The translation service timed out. Try again in a moment."; }
                    }
                }
                catch (OperationCanceledException) when (current.IsCancellationRequested) { return; }
                catch (InvalidOperationException ex) { translation = ex.Message; }
                catch (Exception ex) { translation = "Could not recognize or translate the text. " + ex.Message; }
                finally { if (operation == current) operation = null; }

                if (closing || current.IsCancellationRequested) return;
                if (headset && vr.IsVisible && vr.CaptureId == captureId)
                {
                    try
                    {
                        if (vr.ShowInPlace) vr.ShowInlineResult(region, recognized, translation, success);
                        else vr.ShowResult(translation, recognized?.Text ?? "");
                    }
                    catch (Exception ex) { vr.Close(); SetNotice("Could not show the translation in the headset. " + ex.Message); }
                }
                else if (!headset && desktop != null && !desktop.IsDisposed)
                {
                    try { desktop.ShowInlineResult(region, recognized, translation, success); }
                    catch (Exception ex) { desktop.Close(); SetNotice("Could not show the translation on the screenshot. " + ex.Message); }
                }
                else if (!headset && desktop == null) result?.SetResult(translation, recognized?.Text ?? "", success);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            closing = true;
            tick.Stop();
            CancelOperation();
            CloseDesktop();
            vr.Dispose();
            tick.Dispose();
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            base.OnFormClosing(e);
        }
    }
}
