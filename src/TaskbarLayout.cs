using System;
using System.Threading;
using System.Windows.Automation;

namespace NetSpeedMonitor
{
    /// <summary>
    /// Reads where things are on the taskbar (Start, Widgets, app icons, tray) through UI Automation,
    /// on a background thread every few seconds, so the widget can dock into free space
    /// without covering any Windows icon.
    /// </summary>
    internal class TaskbarLayout
    {
        readonly System.Threading.Timer timer;
        int busy;

        /// <summary>X where the free area on the left side starts (after Widgets / left-aligned apps). int.MinValue = unknown.</summary>
        public volatile int LeftSlotX = int.MinValue;
        /// <summary>Left edge of the notification area (the "^" button). int.MinValue = unknown.</summary>
        public volatile int TrayLeftX = int.MinValue;
        public event Action Changed;

        public TaskbarLayout()
        {
            timer = new System.Threading.Timer(Scan, null, 0, 3000);
        }

        public void Refresh() { try { timer.Change(0, 3000); } catch (ObjectDisposedException) { } }

        public void Dispose() { timer.Dispose(); }

        void Scan(object state)
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                IntPtr tbh = Native.FindWindow("Shell_TrayWnd", null);
                Native.RECT tb;
                if (tbh == IntPtr.Zero || !Native.GetWindowRect(tbh, out tb) || tb.Width < tb.Height) return;

                var root = AutomationElement.FromHandle(tbh);
                var buttons = root.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));

                int startLeft = int.MaxValue, trayLeft = int.MaxValue;
                foreach (AutomationElement b in buttons)
                {
                    var c = b.Current;
                    var r = c.BoundingRectangle;
                    if (r.IsEmpty || r.Width <= 0) continue;
                    if (c.AutomationId == "StartButton") startLeft = (int)r.Left;
                    if (c.AutomationId == "SystemTrayIcon") trayLeft = Math.Min(trayLeft, (int)r.Left);
                }
                if (trayLeft == int.MaxValue) trayLeft = tb.Right;
                bool startOnLeft = startLeft != int.MaxValue && startLeft < tb.Left + tb.Width / 4;

                // Rightmost edge of anything that lives in the left part of the taskbar.
                int leftX = tb.Left;
                foreach (AutomationElement b in buttons)
                {
                    var c = b.Current;
                    var r = c.BoundingRectangle;
                    if (r.IsEmpty || r.Width <= 0 || c.AutomationId == "SystemTrayIcon") continue;
                    if (r.Right > trayLeft) continue;
                    bool include = startOnLeft
                        ? true                                       // left-aligned: after all app icons
                        : startLeft != int.MaxValue && r.Right <= startLeft + 1 && r.Left < tb.Left + tb.Width / 3;   // centered: things left of Start (Widgets)
                    if (include) leftX = Math.Max(leftX, (int)r.Right);
                }

                bool changed = leftX != LeftSlotX || trayLeft != TrayLeftX;
                LeftSlotX = leftX;
                TrayLeftX = trayLeft;
                var h = Changed;
                if (changed && h != null) h();
            }
            catch { }
            finally { Interlocked.Exchange(ref busy, 0); }
        }
    }
}
