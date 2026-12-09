using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace CaptureTranslator
{
    internal sealed class InlineLayer : IDisposable
    {
        private sealed class Caption
        {
            public Rectangle Anchor { get; }
            public Point Position { get; }
            public Bitmap Image { get; }

            public Caption(Rectangle anchor, Point position, Bitmap image)
            {
                Anchor = anchor;
                Position = position;
                Image = image;
            }
        }

        private readonly List<Caption> captions = new List<Caption>();
        public string LatestText { get; private set; } = "";

        public void Add(Rectangle selected, Rectangle words, int lines, string text, Rectangle viewport)
        {
            words.Intersect(viewport);
            var anchor = words.Width > 0 && words.Height > 0 ? words : Rectangle.Intersect(selected, viewport);
            if (anchor.Width <= 0 || anchor.Height <= 0) return;

            const int horizontalPadding = 8, verticalPadding = 5;
            float fontSize = Math.Max(14, Math.Min(32, anchor.Height * 0.84f / Math.Max(1, lines)));
            int width, height;
            using (var font = new Font("Microsoft YaHei UI", fontSize, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var layout = new StringFormat { FormatFlags = StringFormatFlags.LineLimit, Trimming = StringTrimming.EllipsisCharacter })
            {
                using (var probe = new Bitmap(1, 1))
                using (var measure = Graphics.FromImage(probe))
                {
                    int suggested = (int)Math.Ceiling(measure.MeasureString(text, font).Width) + horizontalPadding * 2;
                    width = Math.Min(viewport.Width, Math.Max(anchor.Width + horizontalPadding * 2, Math.Min(440, suggested)));
                    float textHeight = measure.MeasureString(text, font, Math.Max(1, width - horizontalPadding * 2)).Height;
                    height = Math.Min(viewport.Height, Math.Max(anchor.Height + verticalPadding * 2, (int)Math.Ceiling(textHeight) + verticalPadding * 2));
                }

                var position = new Point(Math.Max(viewport.Left, Math.Min(anchor.Left - horizontalPadding, viewport.Right - width)),
                    Math.Max(viewport.Top, Math.Min(anchor.Top - verticalPadding, viewport.Bottom - height)));
                var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
                try
                {
                    using (var g = Graphics.FromImage(bitmap))
                    using (var accent = new SolidBrush(Color.FromArgb(91, 222, 204)))
                    {
                        g.Clear(Color.FromArgb(15, 26, 43));
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.FillRectangle(accent, 0, 0, 2, height);
                        if (width > horizontalPadding * 2 && height > verticalPadding * 2)
                            g.DrawString(text, font, Brushes.White, new RectangleF(horizontalPadding, verticalPadding, width - horizontalPadding * 2, height - verticalPadding * 2), layout);
                    }
                }
                catch { bitmap.Dispose(); throw; }

                // A repeated selection replaces its previous translation.
                captions.RemoveAll(caption =>
                {
                    var overlap = Rectangle.Intersect(caption.Anchor, anchor);
                    long area = (long)overlap.Width * overlap.Height;
                    long smaller = Math.Min((long)caption.Anchor.Width * caption.Anchor.Height, (long)anchor.Width * anchor.Height);
                    if (area * 2 < smaller) return false;
                    caption.Image.Dispose();
                    return true;
                });
                captions.Add(new Caption(anchor, position, bitmap));
                LatestText = text;
            }
        }

        public void Draw(Graphics graphics)
        {
            foreach (var caption in captions) graphics.DrawImageUnscaled(caption.Image, caption.Position);
        }

        public static Rectangle InCapture(Rectangle region, RecognizedText reading)
        {
            if (reading == null || reading.Bounds.IsEmpty) return region;
            var words = reading.Bounds;
            words.Offset(region.Location);
            words.Intersect(region);
            return words.Width > 0 && words.Height > 0 ? words : region;
        }

        public void Clear()
        {
            foreach (var caption in captions) caption.Image.Dispose();
            captions.Clear();
            LatestText = "";
        }

        public void Dispose() => Clear();
    }
}
