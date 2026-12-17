using System;
using System.Drawing;

namespace LPH_Edit_Viewer
{
    /// <summary>
    /// What part of the LPH world (coordinates 0..100) is shown on the canvas: zoom and the world coordinate of the canvas's left/top edge.
    /// Immutable, so a redraw can take a snapshot of it while the user keeps zooming.
    /// At 1x without offset (<see cref="IsIdentity"/>) coordinates are converted exactly like before zoom existed (decimal math, truncation),
    /// so drawings look pixel for pixel the same; zoomed views use double math, precise enough up to <see cref="MAX_ZOOM"/>.
    /// </summary>
    public sealed class ViewTransform
    {
        public const decimal MIN_ZOOM = 1m;
        public const decimal MAX_ZOOM = 1_000_000_000m;
        public static readonly ViewTransform Identity = new(1m, 0m, 0m);

        public decimal Zoom { get; }
        /// <summary>
        /// World X coordinate at the left edge of the canvas.
        /// </summary>
        public decimal OffsetX { get; }
        /// <summary>
        /// World Y coordinate at the top edge of the canvas.
        /// </summary>
        public decimal OffsetY { get; }
        public bool IsIdentity { get; }

        private readonly double zoomD;
        private readonly double offsetXD;
        private readonly double offsetYD;

        public ViewTransform(decimal zoom, decimal offsetX, decimal offsetY)
        {
            Zoom = Math.Clamp(zoom, MIN_ZOOM, MAX_ZOOM);
            // the shown box (offset + 100 / zoom wide and high) must stay inside the 0..100 world.
            // Done here, so every view (zoom, pan, Home) is already corrected before anything is rendered with it.
            // Only the top-left corner is stored, the size comes from the zoom: moving the corner moves the whole box without distorting it.
            decimal boxSize = 100m / Zoom;
            OffsetX = Math.Clamp(offsetX, 0m, 100m - boxSize);
            OffsetY = Math.Clamp(offsetY, 0m, 100m - boxSize);
            IsIdentity = Zoom == 1m && OffsetX == 0m && OffsetY == 0m;
            zoomD = (double)Zoom;
            offsetXD = (double)OffsetX;
            offsetYD = (double)OffsetY;
        }

        /// <summary>
        /// Screen X (pixels, not rounded) of a world X coordinate. Only for zoomed views, see <see cref="ToScreen"/>.
        /// </summary>
        public double ToScreenX(double worldX, int width) => (worldX - offsetXD) * zoomD * width / 100;
        public double ToScreenY(double worldY, int height) => (worldY - offsetYD) * zoomD * height / 100;

        /// <summary>
        /// Screen pixel of a world coordinate: exactly the old (int)(size * value / 100) at identity, floor of the double math otherwise.
        /// Clamped to ±1 000 000, so far away objects can't overflow GDI+.
        /// </summary>
        public int ToScreen(decimal world, int size, bool vertical)
        {
            if (IsIdentity)
            {
                return (int)Math.Clamp(size * world / 100, -1_000_000m, 1_000_000m);
            }
            double screen = vertical ? ToScreenY((double)world, size) : ToScreenX((double)world, size);
            return (int)Math.Floor(Math.Clamp(screen, -1_000_000d, 1_000_000d));
        }

        /// <summary>
        /// Screen position of a line, clipped to the canvas (with a small margin). false if it's not visible at all.
        /// </summary>
        public bool LineToScreen(decimal x1, decimal y1, decimal x2, decimal y2, int width, int height, out Point start, out Point end)
        {
            if (IsIdentity)
            {
                start = new Point((int)(width * x1 / 100), (int)(height * y1 / 100));
                end = new Point((int)(width * x2 / 100), (int)(height * y2 / 100));
                return true;
            }
            double sx1 = ToScreenX((double)x1, width), sy1 = ToScreenY((double)y1, height);
            double sx2 = ToScreenX((double)x2, width), sy2 = ToScreenY((double)y2, height);
            return ClipToCanvas(ref sx1, ref sy1, ref sx2, ref sy2, width, height, out start, out end);
        }

        /// <summary>
        /// Clips a line given in screen pixels to the canvas plus a margin (Liang–Barsky) and rounds it down to pixels.
        /// </summary>
        public static bool ClipToCanvas(ref double x1, ref double y1, ref double x2, ref double y2, int width, int height, out Point start, out Point end)
        {
            const double MARGIN = 4;
            double minX = -MARGIN, minY = -MARGIN, maxX = width + MARGIN, maxY = height + MARGIN;
            double dx = x2 - x1, dy = y2 - y1;
            double t0 = 0, t1 = 1;
            start = end = Point.Empty;
            if (!ClipEdge(-dx, x1 - minX, ref t0, ref t1) || !ClipEdge(dx, maxX - x1, ref t0, ref t1)
                || !ClipEdge(-dy, y1 - minY, ref t0, ref t1) || !ClipEdge(dy, maxY - y1, ref t0, ref t1))
            {
                return false;
            }
            double nx1 = x1 + t0 * dx, ny1 = y1 + t0 * dy, nx2 = x1 + t1 * dx, ny2 = y1 + t1 * dy;
            x1 = nx1; y1 = ny1; x2 = nx2; y2 = ny2;
            start = new Point((int)Math.Floor(x1), (int)Math.Floor(y1));
            end = new Point((int)Math.Floor(x2), (int)Math.Floor(y2));
            return true;
        }

        private static bool ClipEdge(double p, double q, ref double t0, ref double t1)
        {
            if (p == 0)
            {
                // parallel to this edge: visible only if inside
                return q >= 0;
            }
            double r = q / p;
            if (p < 0)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        /// <summary>
        /// World coordinate of a screen pixel's left/top edge (for measuring, like the ruler).
        /// </summary>
        public decimal ToWorld(int pixel, int size, bool vertical)
        {
            return (vertical ? OffsetY : OffsetX) + (decimal)pixel / size * 100 / Zoom;
        }

        /// <summary>
        /// Zooms by <paramref name="factor"/> keeping the world point under the given screen pixel in place.
        /// </summary>
        public ViewTransform ZoomAt(int pixelX, int pixelY, decimal factor, int width, int height)
        {
            decimal newZoom = Math.Clamp(Zoom * factor, MIN_ZOOM, MAX_ZOOM);
            decimal cursorX = (pixelX + 0.5m) / width * 100;
            decimal cursorY = (pixelY + 0.5m) / height * 100;
            // world point under the cursor stays: offset + cursor / zoom == newOffset + cursor / newZoom
            decimal newOffsetX = OffsetX + cursorX / Zoom - cursorX / newZoom;
            decimal newOffsetY = OffsetY + cursorY / Zoom - cursorY / newZoom;
            return new ViewTransform(newZoom, newOffsetX, newOffsetY);
        }

        /// <summary>
        /// Moves the view so the picture follows the mouse by the given amount of pixels.
        /// </summary>
        public ViewTransform Pan(int deltaPixelsX, int deltaPixelsY, int width, int height)
        {
            return new ViewTransform(Zoom,
                OffsetX - (decimal)deltaPixelsX / width * 100 / Zoom,
                OffsetY - (decimal)deltaPixelsY / height * 100 / Zoom);
        }

        public override string ToString()
        {
            // no thousands separator: "1,578x" reads like 1.578 for Russian users
            return Zoom.ToString(Zoom < 10 ? "0.##" : "0", System.Globalization.CultureInfo.InvariantCulture) + "x";
        }
    }
}
