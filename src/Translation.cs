using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using AsyncStatus = Windows.Foundation.AsyncStatus;

namespace CaptureTranslator
{
    internal enum SourceMode { Auto, Japanese, English }

    internal sealed class RecognizedText
    {
        public string Text { get; }
        public string Language { get; }
        public Rectangle Bounds { get; }
        public int LineCount { get; }

        public RecognizedText(string text, string language, Rectangle bounds = default, int lineCount = 0)
        {
            Text = text;
            Language = language;
            Bounds = bounds;
            LineCount = lineCount;
        }
    }

    internal static class Recognition
    {
        private static readonly Regex Kana = new Regex(@"[\u3041-\u3096\u30a1-\u30fa\uff66-\uff9d]");
        private static readonly Regex Han = new Regex(@"[\u3400-\u9fff]");
        private static readonly Regex EnglishWords = new Regex(@"\b[A-Za-z]{2,}\b");

        public static string[] Languages => OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToArray();
        private static OcrEngine GetEngine(string family)
        {
            var language = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(l => l.LanguageTag.StartsWith(family, StringComparison.OrdinalIgnoreCase));
            return language == null ? null : OcrEngine.TryCreateFromLanguage(language);
        }

        public static async Task<RecognizedText> Read(Bitmap crop, SourceMode mode, CancellationToken token)
        {
            var en = mode == SourceMode.Japanese ? null : GetEngine("en");
            var ja = mode == SourceMode.English ? null : GetEngine("ja");
            if (en == null && ja == null)
                throw new InvalidOperationException("Windows OCR is missing for the selected language. Open Windows languages in settings to install the required OCR component.");

            double scale = Math.Min(2.0, (double)OcrEngine.MaxImageDimension / Math.Max(crop.Width, crop.Height));
            int width = Math.Max(1, (int)(crop.Width * scale));
            int height = Math.Max(1, (int)(crop.Height * scale));
            using (var resized = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(resized))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(crop, new Rectangle(0, 0, width, height));
                }
                using (var buffer = new DataWriter())
                {
                    buffer.WriteBytes(PixelData(resized));
                    using (var bitmap = SoftwareBitmap.CreateCopyFromBuffer(buffer.DetachBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore))
                    {
                        var english = en == null ? new RecognizedText("", "en") : ReadLayout(await Recognize(en, bitmap, token), "en", resized.Size, crop.Size);
                        var japanese = ja == null ? new RecognizedText("", "ja") : ReadLayout(await Recognize(ja, bitmap, token), "ja", resized.Size, crop.Size);
                        if (mode == SourceMode.Japanese || (mode == SourceMode.Auto &&
                            (Kana.Matches(japanese.Text).Count >= 2 || (Han.Matches(japanese.Text).Count >= 2 && EnglishWords.Matches(english.Text).Count < 2) ||
                            (string.IsNullOrWhiteSpace(english.Text) && japanese.Text.Length > 0 && !EnglishWords.IsMatch(japanese.Text)))))
                            return japanese;
                        if (english.Text.Length > 0 || japanese.Text.Length == 0) return english;
                        return new RecognizedText(japanese.Text, "en", japanese.Bounds, japanese.LineCount);
                    }
                }
            }
        }

        private static async Task<OcrResult> Recognize(OcrEngine engine, SoftwareBitmap bitmap, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var operation = engine.RecognizeAsync(bitmap);
            var result = new TaskCompletionSource<OcrResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            operation.Completed = (completed, status) =>
            {
                try
                {
                    switch (status)
                    {
                        case AsyncStatus.Completed: result.TrySetResult(completed.GetResults()); break;
                        case AsyncStatus.Canceled: result.TrySetCanceled(); break;
                        default: result.TrySetException(completed.ErrorCode ?? new InvalidOperationException("Windows OCR failed.")); break;
                    }
                }
                catch (Exception error) { result.TrySetException(error); }
            };
            using (token.Register(operation.Cancel))
            {
                var words = await result.Task.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return words;
            }
        }

        private static RecognizedText ReadLayout(OcrResult result, string language, Size input, Size original)
        {
            var lines = result.Lines.Where(line => !string.IsNullOrWhiteSpace(line.Text)).ToArray();
            bool isJapanese = language == "ja";
            string text = string.Join(isJapanese ? "" : " ", lines.Select(line => line.Text.Trim()));
            if (isJapanese) text = Regex.Replace(text, @"(?<=[\u3040-\u30ff\u3400-\u9fff])\s+(?=[\u3040-\u30ff\u3400-\u9fff])", "");

            Rectangle bounds = Rectangle.Empty;
            float angle = (float)result.TextAngle.GetValueOrDefault();
            using (var rotation = new Matrix())
            {
                if (angle != 0) rotation.RotateAt(angle, new PointF(input.Width * .5f, input.Height * .5f));
                foreach (var word in lines.SelectMany(line => line.Words))
                {
                    var area = word.BoundingRect;
                    float left = (float)area.X, top = (float)area.Y;
                    float right = (float)(area.X + area.Width), bottom = (float)(area.Y + area.Height);
                    if (angle != 0)
                    {
                        // Windows OCR reports word bounds in the deskewed image.
                        var corners = new[] { new PointF(left, top), new PointF(right, top), new PointF(right, bottom), new PointF(left, bottom) };
                        rotation.TransformPoints(corners);
                        left = corners.Min(point => point.X); top = corners.Min(point => point.Y);
                        right = corners.Max(point => point.X); bottom = corners.Max(point => point.Y);
                    }
                    var mapped = Rectangle.FromLTRB((int)Math.Floor(left * original.Width / input.Width),
                        (int)Math.Floor(top * original.Height / input.Height),
                        (int)Math.Ceiling(right * original.Width / input.Width),
                        (int)Math.Ceiling(bottom * original.Height / input.Height));
                    mapped.Intersect(new Rectangle(Point.Empty, original));
                    if (mapped.Width > 0 && mapped.Height > 0) bounds = bounds.IsEmpty ? mapped : Rectangle.Union(bounds, mapped);
                }
            }
            return new RecognizedText(text, language, bounds, lines.Length);
        }

        internal static byte[] PixelData(Bitmap bitmap)
        {
            var bounds = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowSize = bitmap.Width * 4;
                var bytes = new byte[rowSize * bitmap.Height];
                if (bounds.Stride == rowSize)
                    Marshal.Copy(bounds.Scan0, bytes, 0, bytes.Length);
                else
                    for (int row = 0; row < bitmap.Height; row++)
                        Marshal.Copy(IntPtr.Add(bounds.Scan0, row * bounds.Stride), bytes, row * rowSize, rowSize);
                return bytes;
            }
            finally { bitmap.UnlockBits(bounds); }
        }
    }

    internal static class Translation
    {
        private static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        private static readonly Regex Han = new Regex(@"[\u3400-\u9fff]");
        private static readonly Regex Kana = new Regex(@"[\u3041-\u3096\u30a1-\u30fa]");

        public static async Task<string> Translate(RecognizedText source, CancellationToken token)
        {
            var translations = new List<string>();
            foreach (string piece in Segments(source.Text))
            {
                string address = "https://api.mymemory.translated.net/get?langpair=" + source.Language + "%7Czh-CN&q=" + Uri.EscapeDataString(piece);
                using (var response = await Client.GetAsync(address, token).ConfigureAwait(false))
                {
                    if ((int)response.StatusCode == 429) throw new InvalidOperationException("The translation service is rate-limited. Try again later.");
                    response.EnsureSuccessStatusCode();
                    translations.Add(Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false), piece));
                }
            }
            return Simplify(string.Join("\n", translations));
        }

        internal static IEnumerable<string> Segments(string text)
        {
            const int limit = 460;
            string remaining = text.Trim();
            while (Encoding.UTF8.GetByteCount(remaining) > limit)
            {
                int bytes = 0, offset = 0, boundary = -1;
                while (offset < remaining.Length)
                {
                    int length = char.IsSurrogatePair(remaining, offset) ? 2 : 1;
                    bytes += Encoding.UTF8.GetByteCount(remaining.Substring(offset, length));
                    if (bytes > limit) break;
                    if (char.IsWhiteSpace(remaining[offset]) || "。！？.!?；;".IndexOf(remaining[offset]) >= 0)
                        boundary = offset + 1;
                    offset += length;
                }
                int cut = boundary > offset / 2 ? boundary : offset;
                yield return remaining.Substring(0, cut).Trim();
                remaining = remaining.Substring(cut).TrimStart();
            }
            if (remaining.Length > 0) yield return remaining;
        }

        internal static string Parse(string json, string source)
        {
            var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            if (Convert.ToString(data["responseStatus"]) != "200" || (data.TryGetValue("quotaFinished", out var quota) && Equals(quota, true)))
                throw new InvalidOperationException("The translation service is unavailable or has reached its usage limit.");
            var response = (Dictionary<string, object>)data["responseData"];
            string translated = WebUtility.HtmlDecode(Convert.ToString(response["translatedText"])).Trim();
            var matches = data.TryGetValue("matches", out var list) ? list as System.Collections.IEnumerable : null;
            if (!Plausible(translated) && matches != null)
            {
                foreach (var row in matches.OfType<Dictionary<string, object>>())
                {
                    if (!string.Equals(Convert.ToString(row["segment"]).Trim(), source, StringComparison.OrdinalIgnoreCase)) continue;
                    string alternative = WebUtility.HtmlDecode(Convert.ToString(row["translation"])).Trim();
                    if (Plausible(alternative)) return alternative;
                }
            }
            if (translated.Length == 0 || (!Plausible(translated) && (Kana.IsMatch(source) || source.Any(char.IsLetter))))
                throw new InvalidOperationException("The service did not return usable Chinese text. Try selecting one complete sentence.");
            return translated;
        }

        private static bool Plausible(string text)
        {
            int han = Han.Matches(text).Count;
            int latin = text.Count(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'));
            return han > 0 && !Kana.IsMatch(text) && latin <= Math.Max(7, han * 2);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int LCMapStringEx(string locale, uint flags, string source, int sourceLength, StringBuilder target, int targetLength, IntPtr version, IntPtr reserved, IntPtr param);

        internal static string Simplify(string value)
        {
            if (value.Length == 0) return value;
            var target = new StringBuilder(value.Length * 2);
            int written = LCMapStringEx("zh-CN", 0x02000000, value, -1, target, target.Capacity, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            return written > 0 ? target.ToString() : value;
        }
    }
}
