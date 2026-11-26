using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NetSpeedMonitor
{
    /// <summary>
    /// Transparent always-on-top window docked into a fixed slot of the Windows taskbar:
    ///   Right slot = directly left of the notification area (^, mic, language, speaker, clock),
    ///   Left slot  = left edge of the taskbar (after Widgets / left-aligned app icons).
    /// It follows the slot automatically when the tray grows/shrinks. Dragging only moves it
    /// between the two slots (it snaps into place on release). Styled like the taskbar clock.
    /// </summary>
    internal class TaskbarWidget : Form
    {
        readonly AppCore core;
        readonly TaskbarLayout layout;
        readonly float dpi;
        readonly Timer fastTimer;
        readonly WidgetRenderer renderer;
        double textScale = 1.0;
        IntPtr taskbar;
        double down, up;
        bool hover, dragging, dragMoved, horizontal = true;
        int dragGrab, dragX;
        bool lightTaskbar;
        DateTime themeRead = DateTime.MinValue;
        string lastLayoutKey = "";
        public bool FullscreenHidden;
        IntPtr fgHook;
        Native.WinEventDelegate fgHookProc;   // keep a reference so it isn't garbage-collected

        public TaskbarWidget(AppCore core)
        {
            this.core = core;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            TopMost = true;
            Text = "NetSpeed Monitor Taskbar";
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX;
            renderer = new WidgetRenderer();

            layout = new TaskbarLayout();
            layout.Changed += () =>
            {
                if (IsHandleCreated && !IsDisposed)
                    try { BeginInvoke((Action)Render); } catch { }
            };

            // Fast loop: keep above the taskbar and follow the tray when it changes size.
            fastTimer = new Timer { Interval = 250 };
            fastTimer.Tick += delegate
            {
                if (!dragging && LayoutKey() != lastLayoutKey) Render();
                KeepOnTop();
            };
            fastTimer.Start();

            // React instantly when the foreground window changes (taskbar clicked, Start opened, game started...).
            fgHookProc = (hook, ev, hwnd, idObj, idChild, thread, time) =>
            {
                bool fs = ForegroundIsFullscreen();
                if (fs != FullscreenHidden) { FullscreenHidden = fs; Render(); }
                KeepOnTop();
            };
            fgHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, fgHookProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        // Content comes only from UpdateLayeredWindow; never paint the normal form background.
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                fastTimer.Dispose();
                layout.Dispose();
                if (fgHook != IntPtr.Zero) { Native.UnhookWinEvent(fgHook); fgHook = IntPtr.Zero; }
            }
            base.Dispose(disposing);
        }

        /// <summary>Same as clicking the speed (used by the /flyout command-line option).</summary>
        public void ClickForTest()
        {
            Render();
            core.ShowSpeedFlyout(CurrentBounds());
        }

        public void SetSpeeds(double downBps, double upBps)
        {
            down = downBps;
            up = upBps;
            FullscreenHidden = ForegroundIsFullscreen();
            Render();
        }

        // ---------------------------------------------------------------- slot positions

        static int TrayNotifyLeft(IntPtr tbh, Native.RECT tb)
        {
            IntPtr tray = Native.FindWindowEx(tbh, IntPtr.Zero, "TrayNotifyWnd", null);
            Native.RECT r;
            if (tray != IntPtr.Zero && Native.GetWindowRect(tray, out r) && r.Width > 0 && r.Height > 0)
            {
                if (tb.Width >= tb.Height && r.Left > tb.Left + tb.Width / 2 && r.Left < tb.Right) return r.Left;
                if (tb.Width < tb.Height && r.Top > tb.Top + tb.Height / 2 && r.Top < tb.Bottom) return r.Top;
            }
            return int.MinValue;
        }

        string LayoutKey()
        {
            IntPtr tbh = Native.FindWindow("Shell_TrayWnd", null);
            Native.RECT tb;
            if (tbh == IntPtr.Zero || !Native.GetWindowRect(tbh, out tb)) return "";
            return tb.Left + "," + tb.Top + "," + tb.Right + "," + tb.Bottom + "|" + TrayNotifyLeft(tbh, tb) + "|" + layout.LeftSlotX + "|" + layout.TrayLeftX;
        }

        /// <summary>X (or Y for a vertical taskbar) of each slot for a widget of the given length.</summary>
        void SlotPositions(IntPtr tbh, Native.RECT tb, int len, out int leftSlot, out int rightSlot)
        {
            float scale = dpi / 96f;
            int gap = (int)Math.Round(2 * scale);
            if (horizontal)
            {
                int trayLeft = TrayNotifyLeft(tbh, tb);
                if (trayLeft == int.MinValue) trayLeft = layout.TrayLeftX;
                if (trayLeft == int.MinValue || trayLeft <= tb.Left) trayLeft = tb.Right - (int)(260 * scale);
                rightSlot = trayLeft - gap - len;

                int l = layout.LeftSlotX;
                leftSlot = (l == int.MinValue ? tb.Left : l) + gap * 2;
                rightSlot = Math.Max(tb.Left, Math.Min(rightSlot, tb.Right - len));
                leftSlot = Math.Max(tb.Left, Math.Min(leftSlot, tb.Right - len));
            }
            else
            {
                int trayTop = TrayNotifyLeft(tbh, tb);
                if (trayTop == int.MinValue) trayTop = tb.Bottom - (int)(200 * scale);
                rightSlot = Math.Max(tb.Top, trayTop - gap - len);
                leftSlot = tb.Top + (int)(60 * scale);
            }
        }

        // ---------------------------------------------------------------- drawing

        public void Render()
        {
            if (IsDisposed) return;
            var st = core.Settings;
            IntPtr tbh = Native.FindWindow("Shell_TrayWnd", null);
            Native.RECT tb;
            if (!st.ShowWidget || FullscreenHidden || tbh == IntPtr.Zero || !Native.GetWindowRect(tbh, out tb) || TaskbarHidden(tb))
            {
                if (Visible) Hide();
                return;
            }
            if (taskbar != tbh) { taskbar = tbh; layout.Refresh(); }
            lastLayoutKey = LayoutKey();
            float scale = dpi / 96f;
            horizontal = tb.Width >= tb.Height;

            ReadSystemSettings();
            double px = renderer.ClockFontPx(dpi, textScale) * Math.Max(0.7f, Math.Min(1.5f, st.FontScale));
            var m = renderer.Measure(px, st.UseBits);
            int pad = (int)Math.Round(6 * scale);
            bool twoLines = !horizontal || tb.Height >= m.Pitch * 2 + 4;

            int w, h, x, y;
            if (horizontal)
            {
                h = tb.Height;
                int one = m.IconW + m.Gap + m.TextW;
                w = twoLines ? one + pad * 2 : one * 2 + pad * 3;
                int ls, rs;
                SlotPositions(tbh, tb, w, out ls, out rs);
                x = dragging ? Math.Max(tb.Left, Math.Min(dragX, tb.Right - w)) : (st.PositionLeft ? ls : rs);
                y = tb.Top;
            }
            else
            {
                w = tb.Width;
                h = m.Pitch * 2 + pad * 3;
                int ls, rs;
                SlotPositions(tbh, tb, h, out ls, out rs);
                x = tb.Left;
                y = st.PositionLeft ? ls : rs;
            }

            Color tc = ResolveTextColor();
            bool darkBar = tc.GetBrightness() > 0.5f;
            Color upC = tc, downC = tc;
            if (st.ColoredArrows)
            {
                upC = darkBar ? Color.FromArgb(0xFF, 0xB0, 0x5C) : Color.FromArgb(0xD9, 0x5D, 0x06);
                downC = darkBar ? Color.FromArgb(0x5C, 0xE0, 0x8C) : Color.FromArgb(0x15, 0x9A, 0x45);
            }

            byte[] pixels = renderer.Render(w, h, px, m, twoLines, horizontal, pad,
                Util.FormatSpeed(up, st.UseBits), Util.FormatSpeed(down, st.UseBits),
                W(tc), W(upC), W(downC), dragging ? 2 : hover ? 1 : 0, darkBar, scale);
            if (!Visible) Show();
            SetPixels(pixels, w, h, x, y);
            KeepOnTop();
        }

        static System.Windows.Media.Color W(Color c) { return System.Windows.Media.Color.FromArgb(c.A, c.R, c.G, c.B); }

        /// <summary>Puts premultiplied BGRA pixels on screen as the layered window's content.</summary>
        void SetPixels(byte[] pixels, int w, int h, int x, int y)
        {
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                var bmi = new Native.BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER)),
                    biWidth = w,
                    biHeight = -h,      // top-down
                    biPlanes = 1,
                    biBitCount = 32
                };
                IntPtr bits;
                hBmp = Native.CreateDIBSection(screenDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hBmp == IntPtr.Zero) return;
                Marshal.Copy(pixels, 0, bits, pixels.Length);
                old = Native.SelectObject(memDc, hBmp);
                var size = new Native.SIZE(w, h);
                var src = new Native.POINT(0, 0);
                var dst = new Native.POINT(x, y);
                var bf = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = Native.AC_SRC_ALPHA };
                Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref bf, Native.ULW_ALPHA);
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
                if (hBmp != IntPtr.Zero)
                {
                    Native.SelectObject(memDc, old);
                    Native.DeleteObject(hBmp);
                }
                Native.DeleteDC(memDc);
            }
        }

        static bool TaskbarHidden(Native.RECT tb)
        {
            Rectangle scr = Screen.PrimaryScreen.Bounds;
            Rectangle r = Rectangle.Intersect(scr, new Rectangle(tb.Left, tb.Top, tb.Width, tb.Height));
            return r.Width < 8 || r.Height < 8;   // auto-hidden taskbar
        }

        // Shell surfaces that cover the whole screen but are NOT full-screen apps (Start, Search,
        // notification centre, quick settings, tray overflow, Alt+Tab / Task View...).
        static readonly string[] ShellClasses = {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
            "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow",
            "ControlCenterWindow", "Shell_InputSwitchTopLevelWindow", "MultitaskingViewFrame", "ForegroundStaging",
            "TaskListThumbnailWnd", "Windows.UI.Input.InputSite.WindowClass" };

        /// <summary>True only for a real full-screen app/game/video/presentation (same test Windows uses for notifications).</summary>
        static bool ForegroundIsFullscreen()
        {
            int state;
            if (Native.SHQueryUserNotificationState(out state) != 0) return false;
            // 2 = QUNS_BUSY (full-screen app), 3 = QUNS_RUNNING_D3D_FULL_SCREEN, 4 = QUNS_PRESENTATION_MODE
            if (state != 2 && state != 3 && state != 4) return false;
            if (state == 4) return true;

            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var sb = new StringBuilder(256);
            Native.GetClassName(fg, sb, 256);
            if (Array.IndexOf(ShellClasses, sb.ToString()) >= 0) return false;
            Native.RECT r;
            if (!Native.GetWindowRect(fg, out r)) return false;
            Rectangle bnd = Screen.PrimaryScreen.Bounds;
            return r.Left <= bnd.Left && r.Top <= bnd.Top && r.Right >= bnd.Right && r.Bottom >= bnd.Bottom;
        }

        /// <summary>Same colour as the taskbar clock text.</summary>
        Color ResolveTextColor()
        {
            ReadSystemSettings();
            switch (core.Settings.TextColor)
            {
                case 1: return Color.White;
                case 2: return Color.Black;
            }
            return lightTaskbar ? Color.FromArgb(228, 0, 0, 0) : Color.White;
        }

        /// <summary>Taskbar light/dark mode and Windows "Text size" (re-read every few seconds).</summary>
        void ReadSystemSettings()
        {
            if ((DateTime.Now - themeRead).TotalSeconds > 3)
            {
                themeRead = DateTime.Now;
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        object v = k == null ? null : k.GetValue("SystemUsesLightTheme");
                        lightTaskbar = v is int && (int)v == 1;
                    }
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility"))
                    {
                        object v = k == null ? null : k.GetValue("TextScaleFactor");
                        textScale = v is int && (int)v >= 100 && (int)v <= 225 ? (int)v / 100.0 : 1.0;
                    }
                }
                catch { lightTaskbar = false; }
            }
        }

        void KeepOnTop()
        {
            if (!Visible || taskbar == IntPtr.Zero) return;
            // Only re-raise when the taskbar has come above us (e.g. after clicking it).
            IntPtr h = Handle;
            for (int i = 0; i < 1000; i++)
            {
                h = Native.GetWindow(h, Native.GW_HWNDPREV);
                if (h == IntPtr.Zero) return;
                if (h == taskbar)
                {
                    Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                    return;
                }
            }
        }

        // ---------------------------------------------------------------- mouse: drag between slots

        Rectangle CurrentBounds()
        {
            Native.RECT r;
            Native.GetWindowRect(Handle, out r);
            return new Rectangle(r.Left, r.Top, r.Width, r.Height);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            var b = CurrentBounds();
            dragging = true;
            dragMoved = false;
            dragGrab = Cursor.Position.X - b.Left;
            dragX = b.Left;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!hover) { hover = true; Render(); }
            if (!dragging) return;
            if (core.Settings.LockPosition || !horizontal) return;   // locked: never moves
            int nx = Cursor.Position.X - dragGrab;
            if (Math.Abs(nx - dragX) > 3) dragMoved = true;
            if (!dragMoved) return;
            dragX = nx;
            Render();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && dragging)
            {
                dragging = false;
                Capture = false;
                if (!dragMoved)
                {
                    hover = false;
                    core.ShowSpeedFlyout(CurrentBounds());
                }
                else
                {
                    // Snap to whichever slot is closer.
                    IntPtr tbh = Native.FindWindow("Shell_TrayWnd", null);
                    Native.RECT tb;
                    if (tbh != IntPtr.Zero && Native.GetWindowRect(tbh, out tb))
                    {
                        int w = CurrentBounds().Width, ls, rs;
                        SlotPositions(tbh, tb, w, out ls, out rs);
                        bool left = Math.Abs(dragX - ls) < Math.Abs(dragX - rs);
                        if (left != core.Settings.PositionLeft) core.SetSide(left);
                    }
                }
                Render();
            }
            else if (e.Button == MouseButtons.Right)
            {
                core.ShowMenuAt(Cursor.Position, this);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = false;
            if (!dragging) Render();
        }
    }
}
