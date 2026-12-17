using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LPH_Edit_Viewer
{
    public class PolylineObject : RenderObject
    {
        private List<PointM> points = [];
        public Color Color;
        public PolylineObject() { }
        public PolylineObject(List<PointM> points, Color color)
        {
            this.points = points;
            this.Color = color;
            IsPolyline = true;
        }
        
        public override bool Draw(Graphics g, Rectangle boundingBox)
        {
            Point[] pointsBound = new Point[points.Count];
            for (int i = 0; i < pointsBound.Length; i++)
            {
                pointsBound[i] = points[i].ToPoint(boundingBox.Width, boundingBox.Height);
            }
            if (pointsBound.Length < 2)
            {
                Console.WriteLine("not enough points: " + pointsBound.Length);
                return false;
            }
            try
            {
                g.DrawLines(new Pen(Color), pointsBound);
            }
            catch
            {
                return false;
            }
            return true;
        }

        /// <summary>
        /// Draws the polyline for the given view; at 1x without offset it's exactly <see cref="Draw(Graphics, Rectangle)"/>.
        /// </summary>
        public bool Draw(Graphics g, int width, int height, ViewTransform view)
        {
            if (view.IsIdentity)
            {
                return Draw(g, new Rectangle(0, 0, width, height));
            }
            if (points.Count < 2)
            {
                return false;
            }
            double[] xs = new double[points.Count];
            double[] ys = new double[points.Count];
            bool allNear = true;
            for (int i = 0; i < points.Count; i++)
            {
                xs[i] = view.ToScreenX((double)points[i].X, width);
                ys[i] = view.ToScreenY((double)points[i].Y, height);
                allNear &= Math.Abs(xs[i]) < 100_000 && Math.Abs(ys[i]) < 100_000;
            }
            using Pen pen = new(Color);
            try
            {
                if (allNear)
                {
                    Point[] screen = new Point[points.Count];
                    for (int i = 0; i < screen.Length; i++)
                    {
                        screen[i] = new Point((int)Math.Floor(xs[i]), (int)Math.Floor(ys[i]));
                    }
                    g.DrawLines(pen, screen);
                }
                else
                {
                    // deep zoom: points can be millions of pixels away, clip every segment so GDI+ gets sane coordinates
                    for (int i = 1; i < points.Count; i++)
                    {
                        double x1 = xs[i - 1], y1 = ys[i - 1], x2 = xs[i], y2 = ys[i];
                        if (ViewTransform.ClipToCanvas(ref x1, ref y1, ref x2, ref y2, width, height, out Point a, out Point b))
                        {
                            g.DrawLine(pen, a, b);
                        }
                    }
                }
            }
            catch
            {
                return false;
            }
            return true;
        }

        public void AddPoint(PointM point)
        {
            //Console.WriteLine("append point to polyline");
            points.Add(point);
        }
    }
}
