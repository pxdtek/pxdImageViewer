using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace pxdImageViewer.App;

/// <summary>--store-assets DIR: the MSIX logos (Square44x44, Square150x150, Wide310x150, StoreLogo, target sizes).</summary>
internal static class StoreAssets
{
    public static void WriteLogos(string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var scale in new[] { 100, 200 })
        {
            var k = scale / 100.0;
            Save(Icon((int)(44 * k), 0.92), dir, $"Square44x44Logo.scale-{scale}.png");
            Save(Icon((int)(150 * k), 0.62), dir, $"Square150x150Logo.scale-{scale}.png");
            Save(Wide((int)(310 * k), (int)(150 * k)), dir, $"Wide310x150Logo.scale-{scale}.png");
            Save(Icon((int)(50 * k), 1.0), dir, $"StoreLogo.scale-{scale}.png");
        }

        foreach (var t in new[] { 16, 24, 32, 48, 256 })
        {
            Save(Icon(t, 1.0), dir, $"Square44x44Logo.targetsize-{t}.png");
            Save(Icon(t, 1.0), dir, $"Square44x44Logo.targetsize-{t}_altform-unplated.png");
        }
    }

    private static RenderTargetBitmap Icon(int size, double fill)
    {
        var inner = Math.Max(8, (int)Math.Round(size * fill));
        using var art = AppIcon.Render(inner);
        var bmp = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var ctx = bmp.CreateDrawingContext())
            ctx.DrawImage(art, new Rect((size - inner) / 2.0, (size - inner) / 2.0, inner, inner));
        return bmp;
    }

    private static RenderTargetBitmap Wide(int w, int h)
    {
        var inner = (int)(h * 0.5);
        using var art = AppIcon.Render(inner);
        var bmp = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
        using (var ctx = bmp.CreateDrawingContext())
        {
            var text = new FormattedText("pxd Image Viewer", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), h * 0.12, Brushes.White);
            var total = inner + h * 0.08 + text.Width;
            var x = (w - total) / 2;
            ctx.DrawImage(art, new Rect(x, (h - inner) / 2.0, inner, inner));
            ctx.DrawText(text, new Point(x + inner + h * 0.08, (h - text.Height) / 2));
        }

        return bmp;
    }

    private static void Save(RenderTargetBitmap bmp, string dir, string name)
    {
        using (bmp)
            bmp.Save(Path.Combine(dir, name));
    }
}
