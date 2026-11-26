using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace NetSpeedMonitor
{
    // ======================================================================= view models

    internal class Notifier : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        protected void Set<T>(ref T field, T value, [CallerMemberName] string name = null)
        {
            if (Equals(field, value)) return;
            field = value;
            var h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    internal class ConnVM : Notifier
    {
        public string Id { get; set; }
        string rank, icon, name, status, detail, down, up;
        Brush pillBg, pillFg;
        bool canUp, canDown, isUp;
        double iconOpacity = 1;
        public string Rank { get { return rank; } set { Set(ref rank, value); } }
        public string Icon { get { return icon; } set { Set(ref icon, value); } }
        public string Name { get { return name; } set { Set(ref name, value); } }
        public string Status { get { return status; } set { Set(ref status, value); } }
        public string Detail { get { return detail; } set { Set(ref detail, value); } }
        public string Down { get { return down; } set { Set(ref down, value); } }
        public string Up { get { return up; } set { Set(ref up, value); } }
        public Brush PillBg { get { return pillBg; } set { Set(ref pillBg, value); } }
        public Brush PillFg { get { return pillFg; } set { Set(ref pillFg, value); } }
        public bool CanUp { get { return canUp; } set { Set(ref canUp, value); } }
        public bool CanDown { get { return canDown; } set { Set(ref canDown, value); } }
        public bool IsUp { get { return isUp; } set { Set(ref isUp, value); } }
        public double IconOpacity { get { return iconOpacity; } set { Set(ref iconOpacity, value); } }
    }

    internal class SpeedVM : Notifier
    {
        public string Id { get; set; }
        string icon, name, status, ping, down, up;
        Brush statusBrush, border;
        Visibility bestVis = Visibility.Collapsed;
        public string Icon { get { return icon; } set { Set(ref icon, value); } }
        public string Name { get { return name; } set { Set(ref name, value); } }
        public string Status { get { return status; } set { Set(ref status, value); } }
        public string Ping { get { return ping; } set { Set(ref ping, value); } }
        public string Down { get { return down; } set { Set(ref down, value); } }
        public string Up { get { return up; } set { Set(ref up, value); } }
        public Brush StatusBrush { get { return statusBrush; } set { Set(ref statusBrush, value); } }
        public Brush Border { get { return border; } set { Set(ref border, value); } }
        public Visibility BestVis { get { return bestVis; } set { Set(ref bestVis, value); } }
    }

    internal static class Glyphs
    {
        public static string ForKind(string kind)
        {
            switch (kind)
            {
                case "Wi-Fi": return "";
                case "Ethernet": return "";
                case "USB tethering": return "";
                case "Mobile broadband": return "";
                case "Bluetooth": return "";
                case "Combined": return "";
            }
            return "";
        }
    }

    internal static class Fonts2
    {
        public static readonly Typeface Text = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        public static readonly Typeface TextSemi = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        public static readonly Typeface Display = new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        public static FormattedText Make(string s, Typeface tf, double size, Brush b)
        {
            return new FormattedText(s ?? "", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, size, b, 1.0);
        }
    }

    // ======================================================================= live graph

    /// <summary>Smooth 60-second traffic chart: green filled area for download, orange line for upload.</summary>
    internal class LiveGraph : FrameworkElement
    {
        float[] down = new float[0], up = new float[0];
        bool bits;
        public Brush DownBrush = Brushes.LimeGreen, UpBrush = Brushes.Orange, GridBrush = Brushes.Gray, TextBrush = Brushes.Gray;

        public void SetData(float[] d, float[] u, bool b)
        {
            down = d; up = u; bits = b;
            InvalidateVisual();
        }

        static double NiceMax(double v)
        {
            double e = Math.Pow(10, Math.Floor(Math.Log10(v)));
            double m = v / e;
            return (m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10) * e;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 20 || h < 20) return;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            int n = Math.Min(down.Length, up.Length);
            double max = 1024;
            for (int i = 0; i < n; i++) max = Math.Max(max, Math.Max(down[i], up[i]));
            max = NiceMax(max * 1.1);

            double left = 0, right = w - 64, top = 6, bottom = h - 4;
            var gridPen = new Pen(GridBrush, 1) { DashStyle = new DashStyle(new double[] { 3, 4 }, 0) };
            for (int k = 0; k <= 4; k++)
            {
                double y = Math.Round(top + (bottom - top) * k / 4.0) + 0.5;
                dc.DrawLine(gridPen, new Point(left, y), new Point(right, y));
                var ft = Fonts2.Make(Util.FormatSpeed(max * (4 - k) / 4.0, bits), Fonts2.Text, 11, TextBrush);
                dc.DrawText(ft, new Point(right + 10, y - ft.Height / 2));
            }
            if (n < 2) return;

            Func<int, float, Point> pt = (i, v) => new Point(left + (right - left) * i / (n - 1.0), bottom - (bottom - top) * Math.Min(1.0, v / max));

            // download area
            var area = new StreamGeometry();
            using (var c = area.Open())
            {
                c.BeginFigure(new Point(left, bottom), true, true);
                for (int i = 0; i < n; i++) c.LineTo(pt(i, down[i]), true, true);
                c.LineTo(new Point(right, bottom), true, true);
            }
            area.Freeze();
            var dc1 = ((SolidColorBrush)DownBrush).Color;
            var fill = new LinearGradientBrush(Color.FromArgb(0x66, dc1.R, dc1.G, dc1.B), Color.FromArgb(0x05, dc1.R, dc1.G, dc1.B), 90);
            dc.DrawGeometry(fill, null, area);
            dc.DrawGeometry(null, new Pen(DownBrush, 2) { LineJoin = PenLineJoin.Round }, Line(n, i => pt(i, down[i])));
            dc.DrawGeometry(null, new Pen(UpBrush, 2) { LineJoin = PenLineJoin.Round }, Line(n, i => pt(i, up[i])));
        }

        static Geometry Line(int n, Func<int, Point> p)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(p(0), false, false);
                for (int i = 1; i < n; i++) c.LineTo(p(i), true, true);
            }
            g.Freeze();
            return g;
        }
    }

    // ======================================================================= speed gauge

    internal class SpeedGauge : FrameworkElement
    {
        double value, max = 100, fraction;
        TestPhase phase;
        bool active, final;
        string message;
        public string Caption = "";
        public Brush TrackBrush = Brushes.DimGray, TextBrush = Brushes.White, MutedBrush = Brushes.Gray,
                     AccentBrush = Brushes.DeepSkyBlue, DownBrush = Brushes.LimeGreen, UpBrush = Brushes.Orange;
        static readonly double[] Scales = { 10, 25, 50, 100, 250, 500, 1000, 2500, 10000 };

        public void Reset() { value = 0; max = 100; fraction = 0; active = false; final = false; message = null; InvalidateVisual(); }

        public void SetValue(TestPhase ph, double v, double f)
        {
            if (ph != phase || !active) max = ph == TestPhase.Ping ? 100 : 10;
            phase = ph; value = v; fraction = f; active = true; final = false; message = null;
            if (ph == TestPhase.Ping) { while (value > max * 0.95 && max < 2500) max *= 2; }
            else while (value > max * 0.95 && max < Scales[Scales.Length - 1]) max = Scales.First(x => x > max);
            InvalidateVisual();
        }

        public void ShowFinal(double down, string caption)
        {
            phase = TestPhase.Download; value = down; final = true; active = true; fraction = 1; Caption = caption; message = null;
            max = 10;
            while (value > max * 0.95 && max < Scales[Scales.Length - 1]) max = Scales.First(x => x > max);
            InvalidateVisual();
        }

        public void ShowMessage(string m) { message = m; active = false; InvalidateVisual(); }

        /// <summary>Shows the state of a shared speed test session.</summary>
        public void Sync(SpeedSession s)
        {
            if (s.Message != null) { message = s.Message; active = false; final = false; }
            else if (!s.Active) { value = 0; max = 100; fraction = 0; active = false; final = false; message = null; }
            else if (s.Final) ShowFinal(s.Value, s.Caption);
            else SetValue(s.Phase, s.Value, s.Fraction);
            Caption = s.Caption ?? "";
            InvalidateVisual();
        }

        Brush PhaseBrush { get { return phase == TestPhase.Upload ? UpBrush : phase == TestPhase.Download ? DownBrush : AccentBrush; } }

        static Point At(Point c, double r, double deg)
        {
            double a = deg * Math.PI / 180;
            return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
        }

        static Geometry Arc(Point c, double r, double start, double sweep)
        {
            sweep = Math.Max(0.01, Math.Min(359.9, sweep));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(At(c, r, start), false, false);
                ctx.ArcTo(At(c, r, start + sweep), new Size(r, r), 0, sweep > 180, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 50 || h < 50) return;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            const double t = 14, start = 150, sweep = 240;
            // leave room under the arc for the caption and progress bar
            double r = Math.Min(w / 2 - t - 4, (h - t - 40) / 1.5);
            var c = new Point(w / 2, t + 4 + r);

            dc.DrawGeometry(null, new Pen(TrackBrush, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, Arc(c, r, start, sweep));
            double frac = Math.Max(0, Math.Min(1, value / max));
            if (active && frac > 0.003)
                dc.DrawGeometry(null, new Pen(PhaseBrush, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, Arc(c, r, start, sweep * frac));

            for (int i = 0; i <= 4; i++)
            {
                double v = max * i / 4.0;
                string s = v >= 1000 ? (v / 1000).ToString("0.#") + "G" : v.ToString("0.#");
                var ft = Fonts2.Make(s, Fonts2.Text, 11, MutedBrush);
                var p = At(c, r - t - 14, start + sweep * i / 4.0);
                dc.DrawText(ft, new Point(p.X - ft.Width / 2, p.Y - ft.Height / 2));
            }

            Action<FormattedText, double> center = (ft, y) => dc.DrawText(ft, new Point(c.X - ft.Width / 2, y));
            if (message != null)
            {
                center(Fonts2.Make(message, Fonts2.Display, 22, TextBrush), c.Y - 16);
            }
            else if (!active)
            {
                center(Fonts2.Make("Ready", Fonts2.Display, 30, TextBrush), c.Y - 30);
                center(Fonts2.Make("Press Start test to measure every connection", Fonts2.Text, 13, MutedBrush), c.Y + 12);
            }
            else
            {
                string ph = final ? "DOWNLOAD" : phase == TestPhase.Ping ? "PING" : phase == TestPhase.Download ? "DOWNLOAD" : "UPLOAD";
                center(Fonts2.Make(ph, Fonts2.TextSemi, 12, PhaseBrush), c.Y - 58);
                string num = phase == TestPhase.Ping && !final ? value.ToString("0") : value >= 100 ? value.ToString("0") : value.ToString("0.0");
                center(Fonts2.Make(num, Fonts2.Display, 52, TextBrush), c.Y - 42);
                center(Fonts2.Make(phase == TestPhase.Ping && !final ? "ms" : "Mbps", Fonts2.Text, 14, MutedBrush), c.Y + 22);
            }
            var cap = Fonts2.Make(Caption, Fonts2.Text, 13, MutedBrush);
            cap.MaxTextWidth = Math.Max(10, r * 1.4);
            cap.Trimming = TextTrimming.CharacterEllipsis;
            cap.MaxLineCount = 1;
            center(cap, c.Y + r * 0.5 - 6);
            if (active && !final && fraction > 0)
            {
                double bw = r * 0.7, by = c.Y + r * 0.5 + 18;
                dc.DrawRoundedRectangle(TrackBrush, null, new Rect(c.X - bw / 2, by, bw, 4), 2, 2);
                dc.DrawRoundedRectangle(PhaseBrush, null, new Rect(c.X - bw / 2, by, bw * Math.Min(1, fraction), 4), 2, 2);
            }
        }
    }
}
