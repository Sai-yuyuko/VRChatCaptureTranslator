using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace CaptureTranslator
{
    internal sealed class DesktopSelection : Form
    {
        private readonly Bitmap shot;
        private readonly InlineLayer captions = new InlineLayer();
        private Point? anchor;
        private Point pointer;
        private bool working;
        private string notice;

        public Bitmap Selection { get; private set; }
        public bool ShowInPlace { get; }
        public event Action<Bitmap, Rectangle> RegionSelected;

        public DesktopSelection(Rectangle monitor, bool showInPlace = false)
        {
            shot = CaptureTranslator.Capture.ScreenRegion(monitor);
            ShowInPlace = showInPlace;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = monitor;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            Cursor = Cursors.Cross;
            KeyPreview = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            if (ShowInPlace && e.Control && e.KeyCode == Keys.C && captions.LatestText.Length > 0)
            {
                try { Clipboard.SetText(captions.LatestText); notice = "Translation copied"; }
                catch (System.Runtime.InteropServices.ExternalException) { notice = "Clipboard temporarily unavailable"; }
                Invalidate();
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Close(); return; }
            if (working || e.Button != MouseButtons.Left) return;
            anchor = pointer = e.Location;
            Capture = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!anchor.HasValue) return;
            pointer = new Point(Math.Max(0, Math.Min(shot.Width, e.X)), Math.Max(0, Math.Min(shot.Height, e.Y)));
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !anchor.HasValue) return;
            var box = Rectangle.Intersect(CaptureTranslator.Capture.Between(anchor.Value, e.Location), new Rectangle(Point.Empty, shot.Size));
            anchor = null;
            Capture = false;
            if (box.Width >= 7 && box.Height >= 7)
            {
                var crop = shot.Clone(box, PixelFormat.Format32bppArgb);
                if (ShowInPlace && RegionSelected != null)
                {
                    working = true;
                    notice = "Recognizing and translating text…";
                    Invalidate();
                    RegionSelected(crop, box);
                }
                else
                {
                    Selection = crop;
                    Close();
                }
                return;
            }
            Invalidate();
        }

        public void ShowInlineResult(Rectangle region, RecognizedText reading, string text, bool success)
        {
            working = false;
            if (success)
            {
                captions.Add(region, InlineLayer.InCapture(region, reading), reading.LineCount, text, new Rectangle(Point.Empty, shot.Size));
                notice = "Drag to translate another area · Ctrl+C to copy · Esc to close";
            }
            else notice = text;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.DrawImageUnscaled(shot, 0, 0);
            captions.Draw(g);
            using (var shade = new SolidBrush(Color.FromArgb(120, 10, 17, 28)))
            using (var region = new Region(ClientRectangle))
            using (var border = new Pen(Color.FromArgb(135, 240, 220), 2))
            {
                if (anchor.HasValue)
                {
                    var box = CaptureTranslator.Capture.Between(anchor.Value, pointer);
                    region.Exclude(box);
                    g.FillRegion(shade, region);
                    g.DrawRectangle(border, box);
                }
                else if (!working && captions.LatestText.Length == 0 && notice == null) g.FillRegion(shade, region);
            }
            if (anchor.HasValue) return;
            string hint = notice ?? "Drag to select text · Esc or right-click to close";
            using (var font = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Point))
            using (var backdrop = new SolidBrush(Color.FromArgb(16, 26, 40)))
            {
                const int padding = 12;
                int maxWidth = Math.Max(1, ClientSize.Width - 40);
                SizeF size = g.MeasureString(hint, font, maxWidth);
                float x = (ClientSize.Width - size.Width) / 2;
                g.FillRectangle(backdrop, x - padding, 15, size.Width + padding * 2, size.Height + padding * 2);
                g.DrawString(hint, font, Brushes.White, new RectangleF(x, 15 + padding, Math.Min(maxWidth + 4, size.Width + 4), size.Height + 2));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { shot?.Dispose(); captions.Dispose(); }
            base.Dispose(disposing);
        }
    }

    internal sealed class ResultWindow : Form
    {
        private readonly TextBox translated, original;
        private readonly Label state;
        private readonly Button copy;

        public ResultWindow()
        {
            Text = "VRChat · Translation";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(540, 335);
            MinimumSize = new Size(420, 320);
            Font = new Font("Segoe UI", 10);
            TopMost = true;
            KeyPreview = true;
            var table = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(15), ColumnCount = 1, RowCount = 5 };
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 63));
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 37));
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            state = new Label { Text = "Recognizing and translating text…", AutoSize = true, Anchor = AnchorStyles.Left };
            translated = TextField(12);
            original = TextField(10);
            copy = new Button { Text = "Copy translation", Width = 155, Height = 32, Enabled = false };
            var dismiss = new Button { Text = "Close", Width = 80, Height = 32 };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 4, 0, 0) };
            buttons.Controls.Add(dismiss);
            buttons.Controls.Add(copy);
            table.Controls.Add(state, 0, 0);
            table.Controls.Add(translated, 0, 1);
            table.Controls.Add(new Label { Text = "Recognized text", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
            table.Controls.Add(original, 0, 3);
            table.Controls.Add(buttons, 0, 4);
            Controls.Add(table);
            CancelButton = dismiss;
            dismiss.Click += (sender, e) => Close();
            copy.Click += (sender, e) =>
            {
                try { Clipboard.SetText(translated.Text); state.Text = "Translation copied"; }
                catch (System.Runtime.InteropServices.ExternalException) { state.Text = "Clipboard temporarily unavailable"; }
            };
        }

        private static TextBox TextField(int size) => new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Font = new Font("Microsoft YaHei UI", size), BackColor = Color.White
        };

        public void SetResult(string text, string source, bool success)
        {
            state.Text = success ? "Simplified Chinese" : "Translation status";
            translated.Text = text;
            original.Text = source;
            copy.Enabled = success;
        }
    }
}
