using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BatteryBar
{
    // Windows 11-style panel shown when the widget (or a tray icon) is clicked.
    sealed class Flyout : Form
    {
        const float W = 340, P = 14, Header = 34, CardH = 74, Gap = 8;
        const TextFormatFlags TM = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        const TextFormatFlags TF = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

        readonly TrayApp app;
        float s = 1;
        Theme th = Theme.Current();
        Point anchor;
        public DateTime LastHidden = DateTime.MinValue;

        public Flyout(TrayApp app)
        {
            this.app = app;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            KeyPreview = true;
            Text = L.Title;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: keep it out of Alt+Tab
                return cp;
            }
        }

        public void ShowAt(Point cursor)
        {
            anchor = cursor;
            th = Theme.Current();
            BackColor = th.Bg;
            DoLayout(true);
            Show();
            ApplyDwm();
            Activate();
            Native.SetForegroundWindow(Handle);
        }

        public void Toggle(Point cursor)
        {
            if (Visible) { Hide(); return; }
            // Clicking the widget first deactivates (hides) the panel; don't reopen it on that same click.
            if ((DateTime.Now - LastHidden).TotalMilliseconds < 300) return;
            ShowAt(cursor);
        }

        public void Refresh2()
        {
            if (!Visible) return;
            DoLayout(false);
            Invalidate();
        }

        public Size LayoutSize(float scale)
        {
            int n = Math.Max(1, app.OrderedDevices().Count);
            float h = P + Header + n * CardH + (n - 1) * Gap + P;
            return new Size((int)Math.Round(W * scale), (int)Math.Round(h * scale));
        }

        void DoLayout(bool reposition)
        {
            s = Native.ScaleAt(anchor);
            Size sz = LayoutSize(s);
            Rectangle wa = Screen.FromPoint(anchor).WorkingArea;
            Rectangle sb = Screen.FromPoint(anchor).Bounds;
            int m = (int)(12 * s);
            int x = Math.Max(wa.Left + m, Math.Min(anchor.X - sz.Width / 2, wa.Right - sz.Width - m));
            int y = wa.Top > sb.Top ? wa.Top + m : wa.Bottom - sz.Height - m; // taskbar at the top or bottom
            Bounds = new Rectangle(x, y, sz.Width, sz.Height);
        }

        void ApplyDwm()
        {
            try
            {
                int round = 2; Native.DwmSetWindowAttribute(Handle, 33, ref round, 4);          // DWMWA_WINDOW_CORNER_PREFERENCE = ROUND
                int dark = th.Dark ? 1 : 0; Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4); // DWMWA_USE_IMMERSIVE_DARK_MODE
                int border = Theme.ColorRef(th.Border); Native.DwmSetWindowAttribute(Handle, 34, ref border, 4); // DWMWA_BORDER_COLOR
            }
            catch { }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Hide();
            LastHidden = DateTime.Now;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Hide();
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e) { PaintAll(e.Graphics, ClientSize, s, th); }

        public void PaintAll(Graphics g, Size size, float scale, Theme t)
        {
            s = scale; th = t;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(th.Bg);

            using (var fTitle = Gfx.Font("Segoe UI Semibold", 15 * s, FontStyle.Regular))
                TextRenderer.DrawText(g, L.Title, fTitle, Gfx.R(new RectangleF(P * s, P * s, 200 * s, 22 * s)), th.Text, th.Bg, TF);

            bool gh = app.GHubConnected;
            string st = gh ? L.SourceGHub : app.AnyNative ? L.SourceDirect : L.NoGHub;
            Color dotColor = gh ? th.Green : app.AnyNative ? th.Accent : th.Red;
            using (var fs = Gfx.Font("Segoe UI", 12 * s, FontStyle.Regular))
            {
                Size ts = TextRenderer.MeasureText(g, st, fs, Size.Empty, TM);
                int x = (int)(size.Width - P * s - ts.Width - 4 * s);
                TextRenderer.DrawText(g, st, fs, new Rectangle(x, (int)(P * s), ts.Width + (int)(4 * s), (int)(22 * s)), th.Text2, th.Bg, TF);
                float d = 7 * s;
                using (var b = new SolidBrush(dotColor))
                    g.FillEllipse(b, x - d - 6 * s, P * s + 11 * s - d / 2, d, d);
            }

            List<Device> devs = app.OrderedDevices();
            float y = (P + Header) * s;
            var cardW = size.Width - 2 * P * s;
            if (devs.Count == 0)
            {
                var r = new RectangleF(P * s, y, cardW, CardH * s);
                DrawCardBg(g, r);
                string msg = L.NoDevices;
                using (var f = Gfx.Font("Segoe UI", 13 * s, FontStyle.Regular))
                    TextRenderer.DrawText(g, msg, f, Gfx.R(r), th.Text2, th.Card, TF | TextFormatFlags.HorizontalCenter);
                return;
            }
            foreach (var d in devs)
            {
                DrawCard(g, d, new RectangleF(P * s, y, cardW, CardH * s), app.Live(d));
                y += (CardH + Gap) * s;
            }
        }

        void DrawCardBg(Graphics g, RectangleF r)
        {
            using (var path = Gfx.Round(r, 8 * s))
            {
                using (var b = new SolidBrush(th.Card)) g.FillPath(b, path);
                using (var p = new Pen(th.CardBorder, Math.Max(1, s))) g.DrawPath(p, path);
            }
        }

        void DrawCard(Graphics g, Device d, RectangleF r, bool gh)
        {
            DrawCardBg(g, r);
            bool on = gh && d.IsActive;
            bool dim = !on && !(gh && d.IsConnecting);
            Color text = dim ? Theme.Mix(th.Text, th.Card, 0.45f) : th.Text;
            Color text2 = dim ? Theme.Mix(th.Text2, th.Card, 0.3f) : th.Text2;

            float pad = 12 * s, ic = 36 * s;
            var icR = new RectangleF(r.X + pad, r.Y + pad, ic, ic);
            using (var b = new SolidBrush(th.IconBg)) g.FillEllipse(b, icR);
            using (var fg = Gfx.Font(Gfx.IconFontName, 18 * s, FontStyle.Regular))
                TextRenderer.DrawText(g, d.Glyph, fg, Gfx.R(icR), text, th.IconBg, TF | TextFormatFlags.HorizontalCenter);

            float tx = icR.Right + 12 * s, right = r.Right - pad;

            string pct = d.HasBatteryData && d.Percent >= 0 ? d.Percent + "%" : "—";
            float nameRight;
            using (var fp = Gfx.Font("Segoe UI Semibold", 20 * s, FontStyle.Regular))
            {
                Size ps = TextRenderer.MeasureText(g, pct, fp, Size.Empty, TM);
                var pr = new Rectangle((int)(right - ps.Width - 4 * s), (int)(r.Y + pad - 3 * s), ps.Width + (int)(4 * s), (int)(26 * s));
                TextRenderer.DrawText(g, pct, fp, pr, on ? th.Text : text, th.Card, TF);
                nameRight = pr.Left - 8 * s;
                if (on && d.Charging)
                {
                    using (var fb = Gfx.Font(Gfx.IconFontName, 14 * s, FontStyle.Regular))
                    {
                        var br = new Rectangle((int)(pr.Left - 18 * s), pr.Top, (int)(16 * s), pr.Height);
                        TextRenderer.DrawText(g, "", fb, br, th.Green, th.Card, TF | TextFormatFlags.HorizontalCenter);
                        nameRight = br.Left - 6 * s;
                    }
                }
            }

            string name = string.IsNullOrEmpty(d.ShortName) ? d.Name : d.ShortName;
            using (var fn = Gfx.Font("Segoe UI Semibold", 14 * s, FontStyle.Regular))
                TextRenderer.DrawText(g, name, fn, Gfx.R(new RectangleF(tx, r.Y + pad - 1 * s, nameRight - tx, 20 * s)), text, th.Card, TF);
            using (var fs = Gfx.Font("Segoe UI", 12 * s, FontStyle.Regular))
                TextRenderer.DrawText(g, d.StatusText(gh), fs, Gfx.R(new RectangleF(tx, r.Y + pad + 19 * s, right - tx, 18 * s)), text2, th.Card, TF);

            var bar = new RectangleF(tx, r.Bottom - pad - 6 * s, right - tx, 6 * s);
            using (var path = Gfx.Round(bar, 3 * s))
            using (var b = new SolidBrush(th.Track)) g.FillPath(b, path);
            if (d.HasBatteryData && d.Percent > 0)
            {
                var fill = new RectangleF(bar.X, bar.Y, Math.Max(bar.Height, bar.Width * Math.Min(100, d.Percent) / 100f), bar.Height);
                Color c = dim ? Theme.Mix(th.Text2, th.Card, 0.4f) : th.LevelColor(d);
                using (var path = Gfx.Round(fill, 3 * s))
                using (var b = new SolidBrush(c)) g.FillPath(b, path);
            }
        }
    }
}
