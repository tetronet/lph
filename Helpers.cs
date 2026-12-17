using System.Diagnostics;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace LPH_Edit_Viewer
{
    public class Helpers
    {
        [DllImport("user32.dll")]
        static extern uint GetGuiResources(
            IntPtr hProcess,
            uint uiFlags
        );
        private static readonly Point[] CursorPoints = [
            new(3, 2),
            new(3, 30),
            new(12, 29),
            new(18, 48),
            new(28, 47),
            new(23, 29),
            new(33, 27)
            ];
        public static Bitmap GetDrawnCursors(ViewersCursor[] data, int width, int height)
        {
            Bitmap result = new(width, height, PixelFormat.Format32bppArgb);
            using Graphics g = Graphics.FromImage(result);
            for (int i = 0; i < data.Length; i++)
            {
                ViewersCursor currentCursor = data[i];
                if (currentCursor == null)
                {
                    continue;
                }
                g.FillPolygon(new SolidBrush(currentCursor.CursorColor), OffsetPointArray(CursorPoints, currentCursor.MouseX, currentCursor.MouseY));
                g.DrawPolygon(new Pen(WhiteOrBlack(currentCursor.CursorColor) ? Color.Black : Color.White, 1.5f), OffsetPointArray(CursorPoints, currentCursor.MouseX, currentCursor.MouseY));
            }
            return result;
        }
        public static void MeasureSystemObjects(out uint gdi, out uint user)
        {
            gdi = GetGuiResources(Process.GetCurrentProcess().Handle, 0);
            user = GetGuiResources(Process.GetCurrentProcess().Handle, 1);
        }
        public static Color InvertColorValue(Color input)
        {
            return Color.FromArgb(input.A, Math.Abs(255 - input.R), Math.Abs(255 - input.G), Math.Abs(255 - input.B));
        }
        public static bool WhiteOrBlack(Color clr)
        {
            return (clr.R + clr.G + clr.B) / 3f > 42.6;
        }

        public static Point[] OffsetPointArray(Point[] input, int dx, int dy)
        {
            Point[] result = new Point[input.Length];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = Point.Add(input[i], new(dx, dy));
            }
            return result;
        }
        /// <summary>
        /// Parses a number from LPH data independently of the system locale. Accepts both '.' and ',' as the decimal separator,
        /// because older LPH versions wrote numbers using the current culture (e.g. "12,5" on Russian Windows).
        /// </summary>
        public static decimal ParseDecimal(string s)
        {
            return decimal.Parse(s.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// LPH coordinate (0..100) of a screen pixel, written with only as many decimals as the screen can resolve
        /// (2 for a ~1000 px canvas) instead of decimal's 28 digits.
        /// Readers decode a coordinate as (int)(size * value / 100), truncating toward zero, so the middle of the pixel's range
        /// is written and rounded: it surely decodes back to the same pixel.
        /// </summary>
        /// <param name="pixel">Pixel on the canvas, may be outside of it (e.g. the brush dragged out of the panel)</param>
        /// <param name="size">Canvas width (for X) or height (for Y) in pixels</param>
        public static string PixelToLph(int pixel, int size)
        {
            if (pixel == 0 || size <= 0)
            {
                // pixel 0 covers (-1, 1) because of the truncation toward zero
                return "0";
            }
            // middle of the range that truncates to this pixel: [p, p + 1) for positive pixels, (p - 1, p] for negative ones
            decimal middle = (pixel > 0 ? pixel + 0.5m : pixel - 0.5m) / size * 100;
            // decimals the canvas can resolve: one pixel is 100 / size units, rounding error must stay well inside half of it
            int decimals = 0;
            while (50m * Pow10Decimal(decimals) < size)
            {
                decimals++;
            }
            for (; decimals <= 28; decimals++)
            {
                decimal rounded = Math.Round(middle, decimals, MidpointRounding.AwayFromZero);
                if ((int)(size * rounded / 100) == pixel)
                {
                    return rounded.ToString("0.############################", CultureInfo.InvariantCulture);
                }
            }
            return middle.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// LPH coordinate of a screen pixel in the given view: as many decimals as this zoom can resolve
        /// (2 at 1x, about one more for every 10x), always decoding back to the same pixel in this view.
        /// </summary>
        /// <param name="vertical">true for Y (height and OffsetY), false for X</param>
        public static string PixelToLph(int pixel, int size, ViewTransform view, bool vertical)
        {
            if (view.IsIdentity)
            {
                return PixelToLph(pixel, size);
            }
            if (size <= 0)
            {
                return "0";
            }
            // zoomed views decode with floor, so the pixel is [p, p + 1) for any p
            decimal offset = vertical ? view.OffsetY : view.OffsetX;
            decimal middle = offset + (pixel + 0.5m) / size * 100 / view.Zoom;
            int decimals = 0;
            while (50m * Pow10Decimal(decimals) < size * view.Zoom)
            {
                decimals++;
            }
            for (; decimals <= 28; decimals++)
            {
                decimal rounded = Math.Round(middle, decimals, MidpointRounding.AwayFromZero);
                if (view.ToScreen(rounded, size, vertical) == pixel)
                {
                    return rounded.ToString("0.############################", CultureInfo.InvariantCulture);
                }
            }
            return middle.ToString(CultureInfo.InvariantCulture);
        }

        private static decimal Pow10Decimal(int power)
        {
            decimal result = 1;
            for (int i = 0; i < power; i++)
            {
                result *= 10;
            }
            return result;
        }

        private static readonly string[] ColorChannelTexts = CreateColorChannelTexts();

        /// <summary>
        /// Text of one color channel for LPH data, written with Half (float16) precision: a few characters instead of ~29 for decimal.
        /// Readers decode a channel as (int)(value * 255), so the text is chosen to decode back to exactly the same byte.
        /// </summary>
        public static string ColorChannelToLph(int channel)
        {
            return ColorChannelTexts[channel];
        }

        /// <summary>
        /// "r g b" for LPH data, see <see cref="ColorChannelToLph"/>.
        /// </summary>
        public static string ColorToLph(Color color)
        {
            return $"{ColorChannelTexts[color.R]} {ColorChannelTexts[color.G]} {ColorChannelTexts[color.B]}";
        }

        private static string[] CreateColorChannelTexts()
        {
            string[] result = new string[256];
            for (int c = 0; c < result.Length; c++)
            {
                // plain Half(c / 255) is the shortest, but rounding often puts it just below c / 255, and (int)(value * 255) then gives c - 1;
                // the middle of the byte's range (c + 0.5) / 255 survives Half rounding and the truncation
                string plain = ((Half)(c / 255.0)).ToString(CultureInfo.InvariantCulture);
                string middle = ((Half)((c + 0.5) / 255.0)).ToString(CultureInfo.InvariantCulture);
                if (DecodeColorChannel(plain) == c)
                {
                    result[c] = plain;
                }
                else if (DecodeColorChannel(middle) == c)
                {
                    result[c] = middle;
                }
                else
                {
                    // never happens with float16, but keep the color exact anyway
                    result[c] = ((decimal)c / 255).ToString(CultureInfo.InvariantCulture);
                }
            }
            return result;
        }

        private static int DecodeColorChannel(string text)
        {
            return (int)(ParseDecimal(text) * 255);
        }

        public static void CancelActionSafe(DiskStringBuilder dsb)
        {
            dsb.RemoveLastObject();
        }
    }
}
