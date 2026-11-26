using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetSpeedMonitor
{
    /// <summary>
    /// Draws the taskbar widget with WPF (DirectWrite-quality text, like the Windows taskbar itself),
    /// using the clock's font and metrics and the Windows Fluent icon font for the arrows.
    /// Output is premultiplied BGRA pixels ready for UpdateLayeredWindow.
    /// </summary>
    internal class WidgetRenderer
    {
        public readonly bool IsWin11Font;
        readonly Typeface textFace;
        readonly Typeface iconFace;    // null = no icon font, use text arrows
        const string IconUp = "", IconDown = "";   // "Up" / "Down" in Segoe Fluent Icons / MDL2 Assets

        public WidgetRenderer()
        {
            var names = Fonts.SystemFontFamilies.Select(f => f.Source).ToList();
            IsWin11Font = names.Contains("Segoe UI Variable Text");
            textFace = new Typeface(new FontFamily(IsWin11Font ? "Segoe UI Variable Text" : "Segoe UI"),
                FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            string icons = names.Contains("Segoe Fluent Icons") ? "Segoe Fluent Icons"
                         : names.Contains("Segoe MDL2 Assets") ? "Segoe MDL2 Assets" : null;
            if (icons != null)
                iconFace = new Typeface(new FontFamily(icons), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        }

        /// <summary>Clock font size in pixels: 13px (Win 11) / 12px (Win 10) at 100%, scaled by DPI and Windows text size.</summary>
        public double ClockFontPx(float dpi, double textScale)
        {
            return (IsWin11Font ? 13.0 : 12.0) * dpi / 96.0 * textScale;
        }

        FormattedText Text(string s, Typeface tf, double px, Brush b)
        {
            return new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, px, b, 1.0);
        }

        public struct Metrics
        {
            public int IconW, TextW, Pitch, Gap;
        }

        public Metrics Measure(double px, bool bits)
        {
            string[] samples = bits
                ? new[] { "99.9 Mbps", "999 Kbps", "999 bps", "9.99 Gbps" }
                : new[] { "99.9 MB/s", "999 KB/s", "999 B/s", "9.9 GB/s" };
            double tw = samples.Max(s => Text(s, textFace, px, Brushes.White).Width);
            double iw = iconFace != null ? IconSize(px) : Text("↓", textFace, px, Brushes.White).Width;
            return new Metrics
            {
                TextW = (int)Math.Ceiling(tw) + 1,
                IconW = (int)Math.Ceiling(iw),
                Pitch = (int)Math.Round(px * 16.0 / 13.0),   // clock line pitch: 16px at 13px font
                Gap = (int)Math.Round(px * 0.3)
            };
        }

        static double IconSize(double px) { return Math.Max(7, Math.Round(px * 0.62)); }

        /// <summary>
        /// hover: 0 none, 1 hover, 2 dragging. Colors are ARGB.
        /// </summary>
        public byte[] Render(int w, int h, double px, Metrics m, bool twoLines, bool horizontal, int pad,
                             string upT, string downT, Color text, Color upC, Color downC, int hover, bool darkBar, float scale)
        {
            var dv = new DrawingVisual();
            TextOptions.SetTextFormattingMode(dv, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(dv, TextRenderingMode.Grayscale);
            using (DrawingContext dc = dv.RenderOpen())
            {
                // Alpha 1 keeps the whole area clickable while looking fully transparent.
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), null, new Rect(0, 0, w, h));
                if (hover > 0)
                {
                    // Same rounded hover highlight as the taskbar's own buttons.
                    double inset = Math.Round(4 * scale), r = 4 * scale;
                    Color hc = darkBar ? Color.FromArgb((byte)(hover == 2 ? 26 : 16), 255, 255, 255)
                                       : Color.FromArgb((byte)(hover == 2 ? 20 : 10), 0, 0, 0);
                    dc.DrawRoundedRectangle(new SolidColorBrush(hc), null, new Rect(1, inset, w - 2, h - inset * 2), r, r);
                }

                var tb = new SolidColorBrush(text);
                var ub = new SolidColorBrush(upC);
                var db = new SolidColorBrush(downC);
                double capH = textFace.CapsHeight * px;

                if (twoLines)
                {
                    // Same vertical placement as the clock's two lines.
                    double b1 = Math.Round(h / 2.0 + capH / 2.0 - m.Pitch / 2.0);
                    double b2 = b1 + m.Pitch;
                    double x0 = horizontal ? pad : Math.Max(0, (w - m.IconW - m.Gap - m.TextW) / 2.0);
                    double right = x0 + m.IconW + m.Gap + m.TextW;
                    DrawLine(dc, IconUp, "↑", upT, ub, tb, px, x0, right, b1, capH);
                    DrawLine(dc, IconDown, "↓", downT, db, tb, px, x0, right, b2, capH);
                }
                else
                {
                    double b = Math.Round(h / 2.0 + capH / 2.0);
                    double x0 = pad;
                    double right = x0 + m.IconW + m.Gap + m.TextW;
                    DrawLine(dc, IconDown, "↓", downT, db, tb, px, x0, right, b, capH);
                    x0 = right + pad;
                    right = x0 + m.IconW + m.Gap + m.TextW;
                    DrawLine(dc, IconUp, "↑", upT, ub, tb, px, x0, right, b, capH);
                }
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var pixels = new byte[w * h * 4];
            rtb.CopyPixels(pixels, w * 4, 0);
            return pixels;
        }

        void DrawLine(DrawingContext dc, string icon, string fallback, string value, Brush iconBrush, Brush textBrush,
                      double px, double x0, double right, double baseline, double capH)
        {
            // Icon, vertically centred on the digits.
            if (iconFace != null)
            {
                var ift = Text(icon, iconFace, IconSize(px), iconBrush);
                Rect g = ift.BuildGeometry(new Point(0, 0)).Bounds;
                if (!g.IsEmpty)
                {
                    double ix = Math.Round(x0 - g.Left);
                    double iy = Math.Round(baseline - capH / 2.0 - (g.Top + g.Height / 2.0));
                    dc.DrawText(ift, new Point(ix, iy));
                }
            }
            else
            {
                var aft = Text(fallback, textFace, px, iconBrush);
                dc.DrawText(aft, new Point(x0, baseline - aft.Baseline));
            }
            // Value, right-aligned like the clock.
            var ft = Text(value, textFace, px, textBrush);
            dc.DrawText(ft, new Point(Math.Round(right - ft.Width), baseline - ft.Baseline));
        }
    }
}
