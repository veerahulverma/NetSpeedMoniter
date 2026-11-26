using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace NetSpeedMonitor
{
    /// <summary>
    /// Compact, phone-sized speed test that pops up above the taskbar speed when it is clicked
    /// (like the Windows Wi-Fi / volume flyouts). The expand button opens the full app.
    /// </summary>
    internal class SpeedFlyout
    {
        readonly AppCore core;
        public readonly Window Win;
        readonly SpeedGauge gauge = new SpeedGauge();
        readonly ObservableCollection<SpeedVM> rows = new ObservableCollection<SpeedVM>();
        readonly SpeedPresenter presenter;
        DateTime hiddenAt = DateTime.MinValue;
        double anchorBottom = double.NaN, anchorTop = double.NaN;
        bool dark, allowClose;

        public SpeedFlyout(AppCore core)
        {
            this.core = core;
            Win = Xaml.LoadWindow("Flyout.xaml");
            ((Image)Win.FindName("FlyLogo")).Source = Logo();
            ((Border)Win.FindName("FlyGaugeHost")).Child = gauge;
            ((ItemsControl)Win.FindName("FlyResults")).ItemsSource = rows;
            presenter = new SpeedPresenter(core.Speed, gauge, rows,
                (TextBlock)Win.FindName("FlyStartText"), (TextBlock)Win.FindName("FlyStartIcon"), Win.Resources);
            core.Speed.Updated += UpdateSub;

            ((Button)Win.FindName("FlyStart")).Click += (s, e) => { if (core.Speed.Testing) core.Speed.Stop(); else core.Speed.Start(); };
            ((Button)Win.FindName("FlyClose")).Click += (s, e) => HideNow();
            ((Button)Win.FindName("FlyExpand")).Click += (s, e) => { HideNow(); core.ShowFullSpeedTest(); };
            Win.Deactivated += (s, e) => HideNow();                       // click outside closes it, like Windows flyouts
            Win.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Escape) HideNow(); };
            Win.Closing += (s, e) => { if (!allowClose) { e.Cancel = true; HideNow(); } };
            Win.SourceInitialized += (s, e) => ThemeInfo.StyleFrame(Win, dark, true);
            Win.SizeChanged += (s, e) => Anchor();   // grows upwards from the taskbar as results are added
            ApplyTheme();
            UpdateSub();
        }

        static BitmapSource Logo()
        {
            using (var bmp = IconArt.Render(64))
            {
                var ms = new System.IO.MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                ms.Position = 0;
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.StreamSource = ms;
                img.EndInit();
                img.Freeze();
                return img;
            }
        }

        void UpdateSub()
        {
            int n = core.Speed.Results.Count;
            var sub = (TextBlock)Win.FindName("FlySub");
            sub.Text = core.Speed.Testing ? "Testing " + (n == 1 ? "your connection" : n + " connections")
                     : n > 1 ? n + " connected networks" : core.Speed.Results.Count == 1 ? core.Speed.Results[0].Name : "";
        }

        public void ApplyTheme()
        {
            dark = ThemeInfo.IsDark(core.Settings.AppTheme);
            ThemeInfo.ApplyBrushes(Win.Resources, dark);
            ThemeInfo.StyleGauge(gauge, Win.Resources, dark);
            ThemeInfo.StyleFrame(Win, dark, true);
            presenter.Sync();
        }

        void HideNow()
        {
            if (!Win.IsVisible) return;
            hiddenAt = DateTime.Now;
            Win.Hide();
        }

        /// <summary>Opens (or closes) the flyout above the taskbar speed. widget = its screen rectangle in pixels.</summary>
        public void Toggle(System.Drawing.Rectangle widget, float dpi)
        {
            if (Win.IsVisible) { HideNow(); return; }
            // The click that closed it (by deactivation) must not immediately re-open it.
            if ((DateTime.Now - hiddenAt).TotalMilliseconds < 350) return;

            double scale = dpi / 96.0;
            Rect work = SystemParameters.WorkArea;
            double cx = (widget.Left + widget.Width / 2.0) / scale;
            double left = Math.Max(work.Left + 12, Math.Min(cx - Win.Width / 2, work.Right - Win.Width - 12));
            bool bottomBar = widget.Top / scale >= work.Bottom - 1;
            anchorBottom = bottomBar ? work.Bottom - 12 : double.NaN;      // taskbar at the bottom
            anchorTop = bottomBar ? double.NaN : work.Top + 12;            // taskbar at the top
            Win.Left = left;
            Win.Top = bottomBar ? work.Bottom - 600 : anchorTop;
            Win.Show();
            Anchor();
            Win.Activate();

            // Start a fresh test unless one is running or a result is less than a minute old.
            if (!core.Speed.Testing && (DateTime.Now - core.Speed.LastFinished).TotalSeconds > 60)
                core.Speed.Start();
        }

        void Anchor()
        {
            if (!double.IsNaN(anchorBottom) && Win.ActualHeight > 0) Win.Top = anchorBottom - Win.ActualHeight;
            else if (!double.IsNaN(anchorTop)) Win.Top = anchorTop;
        }

        public void CloseForReal()
        {
            allowClose = true;
            Win.Close();
        }
    }
}
