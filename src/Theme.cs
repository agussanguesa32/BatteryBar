using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BatteryBar
{
    sealed class Theme
    {
        public bool Dark;
        public Color Bg, Card, CardBorder, Border, IconBg, Track, Text, Text2, Accent, Green, Amber, Red;

        // Forced theme for testing (--theme light|dark); null = follow Windows.
        public static bool? ForceLight;

        // The widget, its panel and its menu are shell surfaces (next to the taskbar), so they follow the
        // Windows mode ("SystemUsesLightTheme"), like the taskbar, Start and tray flyouts, not the app mode.
        public static Theme Current()
        {
            bool light = TaskbarLight();
            var t = new Theme { Dark = !light };
            if (t.Dark)
            {
                t.Bg = Hex(0x202020); t.Card = Hex(0x2B2B2B); t.CardBorder = Hex(0x343434); t.Border = Hex(0x454545);
                t.IconBg = Hex(0x3A3A3A); t.Track = Hex(0x454545); t.Text = Hex(0xFFFFFF); t.Text2 = Hex(0xA8A8A8);
                t.Green = Hex(0x6CCB5F); t.Amber = Hex(0xFCE100); t.Red = Hex(0xFF99A4);
            }
            else
            {
                t.Bg = Hex(0xF3F3F3); t.Card = Hex(0xFFFFFF); t.CardBorder = Hex(0xE5E5E5); t.Border = Hex(0xCFCFCF);
                t.IconBg = Hex(0xF0F0F0); t.Track = Hex(0xE3E3E3); t.Text = Hex(0x1B1B1B); t.Text2 = Hex(0x616161);
                t.Green = Hex(0x0F7B0F); t.Amber = Hex(0x9D5D00); t.Red = Hex(0xC42B1C);
            }
            t.Accent = AccentColor(t.Dark);
            return t;
        }

        public static bool TaskbarLight()
        {
            if (ForceLight.HasValue) return ForceLight.Value;
            return RegDword(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) != 0;
        }

        // AccentPalette: 8 RGBA colors (Light3, Light2, Light1, Base, Dark1, Dark2, Dark3, -).
        // Windows uses Light2 on dark backgrounds and Dark1 on light backgrounds.
        public static Color AccentColor(bool dark)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent"))
                {
                    var p = k == null ? null : k.GetValue("AccentPalette") as byte[];
                    if (p != null && p.Length >= 32)
                    {
                        int i = (dark ? 1 : 4) * 4;
                        var c = Color.FromArgb(p[i], p[i + 1], p[i + 2]);
                        if (c.GetSaturation() >= 0.25f) return c; // gray/neutral accent: fall back to Windows blue
                    }
                }
            }
            catch { }
            return dark ? Hex(0x60CDFF) : Hex(0x005FB8);
        }

        public Color LevelColor(Device d)
        {
            if (d.Charging) return Green;
            if (d.Critical || d.Percent <= 10) return Red;
            if (d.Percent <= 20) return Amber;
            return Accent;
        }

        static int RegDword(string key, string name, int def)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(key))
                {
                    var v = k == null ? null : k.GetValue(name);
                    return v is int ? (int)v : def;
                }
            }
            catch { return def; }
        }

        public static Color Hex(int rgb) { return Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        public static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        public static int ColorRef(Color c) { return c.R | (c.G << 8) | (c.B << 16); }
    }

    static class Gfx
    {
        public const string IconFontName = "Segoe Fluent Icons";

        public static Font Font(string family, float px, FontStyle style)
        {
            var f = new Font(family, px, style, GraphicsUnit.Pixel);
            if (!string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase))
            {
                f.Dispose();
                string fb = family == IconFontName ? "Segoe MDL2 Assets" : (family.Contains("Semibold") ? "Segoe UI Semibold" : "Segoe UI");
                f = new Font(fb, px, style, GraphicsUnit.Pixel);
            }
            return f;
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Rectangle R(RectangleF r) { return Rectangle.Round(r); }
    }

    static class Native
    {
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

        public static float ScaleAt(Point p)
        {
            try
            {
                POINT pt; pt.X = p.X; pt.Y = p.Y;
                IntPtr m = MonitorFromPoint(pt, 2);
                uint x, y;
                if (GetDpiForMonitor(m, 0, out x, out y) == 0 && x > 0) return x / 96f;
            }
            catch { }
            return 1f;
        }
    }
}
