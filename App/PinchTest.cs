using Avalonia;
using Avalonia.Input;

namespace pxdImageViewer.App;

internal static class PinchTest
{
    internal static bool Run(ViewerImage image)
    {
        var canvas = new ImageCanvas();
        var window = new Avalonia.Controls.Window { Content = canvas, Width = 320, Height = 240, ShowActivated = false, Opacity = 0, ShowInTaskbar = false };
        window.Show();
        try {
        window.UpdateLayout();
        canvas.Show(image);
        var anchor = new Point(189, 134);
        var start = window.RenderScaling * Math.Max(2, 2 * Math.Max(320d/image.Width, 240d/image.Height));
        if (start > 400) { canvas.Show(null); return true; }
        canvas.SetZoom(start);
        var before = canvas.ToImage(anchor);
        bool Pinch(double delta)
        {
            var e = new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent, canvas,
                new Pointer(1, PointerType.Mouse, true), window, anchor, 1, new PointerPointProperties(),
                KeyModifiers.None, new Vector(0, delta));
            canvas.RaiseEvent(e);
            return e.Handled && ((Vector)(canvas.ToImage(anchor) - before)).Length < 1e-6;
        }
        var ok = Pinch(.1) && Math.Abs(canvas.Zoom/start - 1.1) < 1e-6 &&
            Pinch(1/1.1 - 1) && Math.Abs(canvas.Zoom/start - 1) < 1e-6;
        canvas.Show(null);
        return ok;
        } finally { window.Close(); }
    }
}
