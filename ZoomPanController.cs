using System;
using System.Drawing;
using System.Windows.Forms;

namespace LPH_Edit_Viewer
{
    /// <summary>
    /// Zoom and pan input for a canvas: mouse wheel zooms around the cursor, the middle mouse button drags the picture,
    /// Home returns to 1x. The current view is in <see cref="View"/>, <see cref="ViewChanged"/> asks the window to redraw.
    /// </summary>
    internal sealed class ZoomPanController
    {
        private const decimal WHEEL_STEP = 1.25m;
        private readonly Control surface;
        private Point panStart;
        private ViewTransform panStartView = ViewTransform.Identity;
        private bool panning = false;

        public ViewTransform View { get; private set; } = ViewTransform.Identity;
        public event Action ViewChanged = delegate { };
        /// <summary>
        /// The window can forbid changing the view, e.g. in the middle of a brush stroke, whose points are in the old view's pixels.
        /// </summary>
        public Func<bool> CanChangeView = () => true;

        public ZoomPanController(Control surface, Form form)
        {
            this.surface = surface;
            surface.MouseWheel += OnMouseWheel;
            surface.MouseDown += OnMouseDown;
            surface.MouseMove += OnMouseMove;
            surface.MouseUp += OnMouseUp;
            // the canvas panel can't get focus, so the wheel may come to the form while the cursor is over the canvas
            form.MouseWheel += OnFormMouseWheel;
            form.KeyPreview = true;
            form.KeyDown += OnKeyDown;
        }

        /// <summary>
        /// true for mouse events that belong to zoom/pan and must not be handled by drawing tools.
        /// </summary>
        public static bool IsPanButton(MouseEventArgs e)
        {
            return e.Button == MouseButtons.Middle;
        }

        private void SetView(ViewTransform view)
        {
            View = view;
            ViewChanged();
        }

        private void OnMouseWheel(object? sender, MouseEventArgs e)
        {
            Zoom(e.Location, e.Delta);
        }

        private void OnFormMouseWheel(object? sender, MouseEventArgs e)
        {
            Point onSurface = surface.PointToClient(Cursor.Position);
            if (surface.ClientRectangle.Contains(onSurface))
            {
                Zoom(onSurface, e.Delta);
            }
        }

        private void Zoom(Point at, int wheelDelta)
        {
            if (wheelDelta == 0 || panning || !CanChangeView())
            {
                return;
            }
            // one notch is 120; touchpads send smaller steps
            double notches = wheelDelta / 120d;
            decimal factor = (decimal)Math.Pow((double)WHEEL_STEP, notches);
            SetView(View.ZoomAt(at.X, at.Y, factor, surface.Width, surface.Height));
        }

        private void OnMouseDown(object? sender, MouseEventArgs e)
        {
            if (IsPanButton(e) && CanChangeView())
            {
                panning = true;
                panStart = e.Location;
                panStartView = View;
            }
        }

        private void OnMouseMove(object? sender, MouseEventArgs e)
        {
            if (panning)
            {
                SetView(panStartView.Pan(e.X - panStart.X, e.Y - panStart.Y, surface.Width, surface.Height));
            }
        }

        private void OnMouseUp(object? sender, MouseEventArgs e)
        {
            if (IsPanButton(e))
            {
                panning = false;
            }
        }

        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Home && !panning && CanChangeView())
            {
                SetView(ViewTransform.Identity);
                e.Handled = true;
            }
        }
    }
}
