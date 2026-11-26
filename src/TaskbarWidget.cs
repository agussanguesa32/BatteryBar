using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BatteryBar
{
    // Small window embedded in the taskbar (child of Shell_TrayWnd), just left of the system tray.
    // Shows  [mouse 56%]  [headset 83%]  on a transparent background (layered window with per-pixel alpha).
    // As a child of the taskbar it hides along with it (fullscreen games, auto-hide taskbar).
    sealed class TaskbarWidget : NativeWindow, IDisposable
    {
        public event Action LeftClick;
        public event Action RightClick;

        readonly TrayApp app;
        readonly Timer timer = new Timer { Interval = 1000 };
        IntPtr parent;
        Size size = new Size(1, 1);
        Rectangle placed;
        bool hover;
        string lastSig;      // what was last drawn; identical renders are skipped
        int lastH, lastDpi;  // taskbar height / DPI used for the last render

        public bool Active { get; private set; }

        public TaskbarWidget(TrayApp app)
        {
            this.app = app;
            timer.Tick += (s, e) => Track();
        }

        public bool Start()
        {
            Active = Create() && Render();
            if (Active) timer.Start(); else Destroy();
            return Active;
        }

        public Rectangle ScreenBounds
        {
            get
            {
                W.RECT r;
                return Handle != IntPtr.Zero && W.GetWindowRect(Handle, out r) ? Rectangle.FromLTRB(r.L, r.T, r.R, r.B) : Rectangle.Empty;
            }
        }

        bool Create()
        {
            IntPtr tb = W.FindWindow("Shell_TrayWnd", null);
            if (tb == IntPtr.Zero) return false;
            Destroy();
            var cp = new CreateParams
            {
                Caption = "BatteryBar.TaskbarWidget",
                Parent = tb,
                Style = W.WS_CHILD | W.WS_VISIBLE | W.WS_CLIPSIBLINGS,
                ExStyle = W.WS_EX_LAYERED | W.WS_EX_TOOLWINDOW | W.WS_EX_NOACTIVATE,
                X = 0, Y = 0, Width = 1, Height = 1
            };
            try { CreateHandle(cp); } catch { return false; }
            parent = tb;
            placed = Rectangle.Empty;
            lastSig = null;
            return Handle != IntPtr.Zero;
        }

        void Destroy()
        {
            if (Handle != IntPtr.Zero) { try { DestroyHandle(); } catch { } }
        }

        // Every 1 s: re-attach if Explorer restarted, and follow the left edge of the tray.
        void Track()
        {
            IntPtr tb = W.FindWindow("Shell_TrayWnd", null);
            if (tb == IntPtr.Zero) return;
            if (tb != parent || Handle == IntPtr.Zero || !W.IsWindow(Handle))
            {
                if (Create()) Render();
                return;
            }
            W.RECT r;
            int h = W.GetWindowRect(parent, out r) ? r.B - r.T : lastH;
            int dpi = (int)Math.Round(Scale() * 96);
            if (h != lastH || dpi != lastDpi) Render(); // monitor scaling or taskbar size changed
            else Place();
        }

        float Scale()
        {
            try { uint dpi = W.GetDpiForWindow(parent); if (dpi > 0) return dpi / 96f; } catch { }
            return 1f;
        }

        void Place()
        {
            W.RECT tbR, trR;
            if (!W.GetWindowRect(parent, out tbR)) return;
            IntPtr tray = W.FindWindowEx(parent, IntPtr.Zero, "TrayNotifyWnd", null);
            int trayLeft = tray != IntPtr.Zero && W.GetWindowRect(tray, out trR) ? trR.L : tbR.R;
            int h = tbR.B - tbR.T;
            int x = trayLeft - tbR.L - size.Width - (int)Math.Round(2 * Scale());
            int y = Math.Max(0, (h - size.Height) / 2);
            var b = new Rectangle(x, y, size.Width, size.Height);
            uint flags = W.SWP_NOACTIVATE | W.SWP_SHOWWINDOW;
            if (b == placed) flags |= W.SWP_NOMOVE | W.SWP_NOSIZE; // just make sure it stays above the taskbar content
            W.SetWindowPos(Handle, W.HWND_TOP, b.X, b.Y, b.Width, b.Height, flags);
            placed = b;
        }

        // ---------- Rendering ----------

        public bool Render()
        {
            if (Handle == IntPtr.Zero) return false;
            float s = Scale();
            W.RECT tbR;
            int h = W.GetWindowRect(parent, out tbR) ? tbR.B - tbR.T : (int)(48 * s);
            bool light = Theme.TaskbarLight();
            Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;
            bool gh = app.GHubConnected;
            List<Device> devs = app.OrderedDevices();

            var sigb = new System.Text.StringBuilder();
            sigb.Append(h).Append('|').Append(s).Append('|').Append(light).Append('|').Append(hover);
            foreach (var d in devs)
                sigb.Append('|').Append(d.Glyph).Append(app.Live(d)).Append(d.State).Append(d.HasBatteryData).Append(d.Percent).Append(d.Charging).Append(d.Critical);
            string sig = sigb.ToString();
            if (sig == lastSig) { Place(); return true; }

            using (var fText = new Font("Segoe UI", 13f * s, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fGlyph = Gfx.Font(Gfx.IconFontName, 16f * s, FontStyle.Regular))
            using (var fBolt = Gfx.Font(Gfx.IconFontName, 10f * s, FontStyle.Regular))
            using (var measureBmp = new Bitmap(1, 1))
            using (var mg = Graphics.FromImage(measureBmp))
            {
                mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                var sf = StringFormat.GenericTypographic;
                float padX = 8 * s, glyphW = 18 * s, gapGT = 5 * s, gapItems = 14 * s, boltW = 11 * s;

                var items = new List<Item>();
                if (devs.Count == 0) items.Add(new Item { Glyph = "", Text = "—", TextColor = Color.FromArgb(150, fg), GlyphColor = Color.FromArgb(150, fg) });
                foreach (var d in devs)
                {
                    bool live = app.Live(d);
                    bool on = live && d.IsActive && d.HasBatteryData && d.Percent >= 0;
                    var it = new Item { Glyph = d.Glyph };
                    it.GlyphColor = on ? fg : Color.FromArgb(live && d.IsConnecting ? 200 : 110, fg);
                    it.Text = on ? d.Percent + "%" : "—";
                    it.TextColor = on ? IconColor(d, light, fg) : Color.FromArgb(110, fg);
                    it.Bolt = on && d.Charging;
                    items.Add(it);
                }

                float w = padX;
                foreach (var it in items)
                {
                    it.TextW = mg.MeasureString(it.Text, fText, 1000, sf).Width;
                    it.X = w;
                    w += glyphW + gapGT + it.TextW + (it.Bolt ? boltW : 0) + gapItems;
                }
                w = w - gapItems + padX;
                size = new Size((int)Math.Ceiling(w), h);

                using (var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        // alpha 1: invisible, but makes the whole rectangle receive clicks
                        g.Clear(Color.FromArgb(1, 0, 0, 0));
                        if (hover)
                        {
                            var hr = new RectangleF(1 * s, 4 * s, size.Width - 2 * s, size.Height - 8 * s);
                            using (var path = Gfx.Round(hr, 5 * s))
                            using (var b = new SolidBrush(light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255)))
                                g.FillPath(b, path);
                        }
                        float cy = size.Height / 2f;
                        var center = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
                        foreach (var it in items)
                        {
                            using (var b = new SolidBrush(it.GlyphColor))
                                g.DrawString(it.Glyph, fGlyph, b, new RectangleF(it.X, 0, glyphW + 4 * s, size.Height), center);
                            float tx = it.X + glyphW + gapGT;
                            using (var b = new SolidBrush(it.TextColor))
                                g.DrawString(it.Text, fText, b, new RectangleF(tx, 0, it.TextW + 4 * s, size.Height + 1 * s), center);
                            if (it.Bolt)
                                using (var b = new SolidBrush(it.TextColor))
                                    g.DrawString("", fBolt, b, new RectangleF(tx + it.TextW + 1 * s, 0, boltW + 4 * s, size.Height), center);
                        }
                    }
                    if (!Apply(bmp)) return false;
                    lastSig = sig;
                    lastH = h;
                    lastDpi = (int)Math.Round(s * 96);
                }
            }
            Place();
            return true;
        }

        sealed class Item
        {
            public string Glyph, Text;
            public Color GlyphColor, TextColor;
            public bool Bolt;
            public float X, TextW;
        }

        static Color IconColor(Device d, bool light, Color fg)
        {
            if (d.Charging) return light ? Theme.Hex(0x0F7B0F) : Theme.Hex(0x6CCB5F);
            if (d.Critical || d.Percent <= 10) return light ? Theme.Hex(0xC42B1C) : Theme.Hex(0xFF6B6B);
            if (d.Percent <= 20) return light ? Theme.Hex(0x9D5D00) : Theme.Hex(0xFCE100);
            return fg;
        }

        bool Apply(Bitmap bmp)
        {
            IntPtr screen = W.GetDC(IntPtr.Zero);
            IntPtr mem = W.CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = W.SelectObject(mem, hbmp);
            try
            {
                var sz = new W.SIZE { cx = bmp.Width, cy = bmp.Height };
                var src = new W.POINT();
                var blend = new W.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                return W.UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref sz, mem, ref src, 0, ref blend, 2);
            }
            finally
            {
                W.SelectObject(mem, old);
                W.DeleteObject(hbmp);
                W.DeleteDC(mem);
                W.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // ---------- Mouse ----------

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x0021: // WM_MOUSEACTIVATE -> don't steal focus
                    m.Result = (IntPtr)3; // MA_NOACTIVATE
                    return;
                case 0x0200: // WM_MOUSEMOVE
                    if (!hover)
                    {
                        hover = true;
                        var tme = new W.TRACKMOUSEEVENT { cbSize = Marshal.SizeOf(typeof(W.TRACKMOUSEEVENT)), dwFlags = 2, hwndTrack = Handle };
                        W.TrackMouseEvent(ref tme);
                        Render();
                    }
                    break;
                case 0x02A3: // WM_MOUSELEAVE
                    hover = false;
                    Render();
                    break;
                case 0x0202: // WM_LBUTTONUP
                    if (LeftClick != null) LeftClick();
                    return;
                case 0x0205: // WM_RBUTTONUP
                    if (RightClick != null) RightClick();
                    return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            timer.Stop();
            timer.Dispose();
            Destroy();
        }
    }

    static class W
    {
        public const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPSIBLINGS = 0x04000000;
        public const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
        public static readonly IntPtr HWND_TOP = IntPtr.Zero;

        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)] public struct TRACKMOUSEEVENT { public int cbSize; public uint dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr hdcDst, IntPtr pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    }
}
