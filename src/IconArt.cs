using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace NetSpeedMonitor
{
    /// <summary>Draws the app icon (used for the .ico file and the tray icon).</summary>
    public static class IconArt
    {
        public static Bitmap Render(int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                float m = size >= 32 ? size * 0.04f : 0f;
                var rc = new RectangleF(m, m, size - 2 * m, size - 2 * m);
                using (var path = RoundRect(rc, size * 0.22f))
                using (var br = new LinearGradientBrush(new RectangleF(0, 0, size, size),
                    Color.FromArgb(0x25, 0x8C, 0xF0), Color.FromArgb(0x4F, 0x2F, 0xB5), 45f))
                {
                    g.FillPath(br, path);
                }
                Arrow(g, size * 0.36f, size * 0.20f, size * 0.80f, true, Color.FromArgb(0xB9, 0xF6, 0xCA), size);
                Arrow(g, size * 0.64f, size * 0.20f, size * 0.80f, false, Color.FromArgb(0xFF, 0xD5, 0x9E), size);
            }
            return bmp;
        }

        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static void Arrow(Graphics g, float cx, float top, float bottom, bool down, Color c, float size)
        {
            float shaft = Math.Max(1.6f, size * 0.10f);
            float head = Math.Max(2.5f, size * 0.17f);
            using (var b = new SolidBrush(c))
            {
                if (down)
                {
                    g.FillRectangle(b, cx - shaft / 2, top, shaft, bottom - top - head);
                    g.FillPolygon(b, new[] {
                        new PointF(cx - head, bottom - head * 1.1f),
                        new PointF(cx + head, bottom - head * 1.1f),
                        new PointF(cx, bottom) });
                }
                else
                {
                    g.FillRectangle(b, cx - shaft / 2, top + head, shaft, bottom - top - head);
                    g.FillPolygon(b, new[] {
                        new PointF(cx - head, top + head * 1.1f),
                        new PointF(cx + head, top + head * 1.1f),
                        new PointF(cx, top) });
                }
            }
        }
    }
}
