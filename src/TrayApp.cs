using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BatteryBar
{
    sealed class TrayApp : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "BatteryBar";

        const string SettingsKey = @"Software\BatteryBar";

        readonly GHubClient gh = new GHubClient();
        readonly NativeProvider native = new NativeProvider();
        readonly BluetoothProvider bluetooth = new BluetoothProvider();
        readonly Dictionary<string, Device> devices = new Dictionary<string, Device>();        // from G HUB
        readonly Dictionary<string, Device> nativeDevices = new Dictionary<string, Device>();  // from HID++ / Centurion / Bluetooth
        readonly HashSet<string> hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Timer rescanTimer = new Timer { Interval = 1500 };
        readonly DeviceWatcher watcher;
        readonly ToolStripMenuItem miDevices;
        readonly bool nativeOnly;
        List<Device> merged = new List<Device>();
        readonly Dictionary<string, NotifyIcon> icons = new Dictionary<string, NotifyIcon>();
        readonly Dictionary<string, string> iconSig = new Dictionary<string, string>();
        readonly Control invoker = new Control();
        readonly Timer settle = new Timer();
        readonly Flyout flyout;
        readonly ContextMenuStrip menu;
        readonly ToolStripMenuItem miStartup;
        readonly NotifyIcon placeholder;
        readonly TaskbarWidget widget;
        readonly string previewPath;
        DateTime firstDirty = DateTime.MinValue;

        public bool GHubConnected { get; private set; }

        public TrayApp(string previewPath, bool nativeOnly)
        {
            this.previewPath = previewPath;
            this.nativeOnly = nativeOnly;
            LoadHidden();
            invoker.CreateControl();
            var unused = invoker.Handle;

            flyout = new Flyout(this);

            menu = new ContextMenuStrip();
            menu.Items.Add(L.MenuOpenPanel, null, (s, e) => flyout.ShowAt(Cursor.Position));
            miDevices = new ToolStripMenuItem(L.MenuDevices);
            menu.Items.Add(miDevices);
            miStartup = new ToolStripMenuItem(L.MenuStartup, null, (s, e) => SetStartup(!miStartup.Checked));
            menu.Items.Add(miStartup);
            menu.Items.Add(L.MenuOpenGHub, null, (s, e) => OpenGHub());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(L.MenuExit, null, (s, e) => ExitThread());
            menu.Opening += (s, e) => { miStartup.Checked = IsStartup(); BuildDevicesMenu(); ThemeMenu(); };
            menu.Opened += (s, e) => RoundMenu(menu);
            miDevices.DropDown.Opened += (s, e) => RoundMenu(miDevices.DropDown);

            placeholder = NewIcon();
            placeholder.Text = L.TipWaiting;
            placeholder.Icon = RenderIcon(null, false);
            placeholder.Visible = false;

            // Main mode: widget inside the taskbar. If it can't be embedded, fall back to tray icons.
            widget = new TaskbarWidget(this);
            widget.LeftClick += () =>
            {
                var b = widget.ScreenBounds;
                flyout.Toggle(new Point(b.Left + b.Width / 2, b.Top));
            };
            widget.RightClick += () => menu.Show(Cursor.Position);
            if (previewPath == null && !widget.Start())
            {
                placeholder.Visible = true;
                RetryWidget();
            }

            // Settle window: G HUB sometimes sends several changes in a row
            // (e.g. when plugging in the cable, "charging" flips true/false for ~1-2 s).
            settle.Interval = 1000;
            settle.Tick += (s, e) => RenderNow();

            gh.Message += m => Post(() => OnMessage(m));
            gh.ConnectionChanged += c => Post(() => { GHubConnected = c; RenderNow(); });
            native.Changed += d => Post(() => { nativeDevices[d.Id] = d; MarkDirty(); });
            native.Removed += id => Post(() => { if (nativeDevices.Remove(id)) MarkDirty(); });
            bluetooth.Changed += d => Post(() => { nativeDevices[d.Id] = d; MarkDirty(); });
            bluetooth.Removed += id => Post(() => { if (nativeDevices.Remove(id)) MarkDirty(); });

            // Plug / unplug of receivers, cables, Bluetooth: rescan (debounced).
            rescanTimer.Tick += (s, e) => { rescanTimer.Stop(); native.Rescan(); bluetooth.Rescan(); };
            watcher = new DeviceWatcher();
            watcher.DevicesChanged += () => { rescanTimer.Stop(); rescanTimer.Start(); };
            SystemEvents.UserPreferenceChanged += OnPrefsChanged;
            SystemEvents.PowerModeChanged += OnPower;

            if (previewPath != null)
            {
                var t = new Timer { Interval = 3500 };
                t.Tick += (s, e) => { t.Stop(); SavePreview(); ExitThread(); };
                t.Start();
            }
            if (!nativeOnly) gh.Start();
            native.Start();
            bluetooth.Start();
        }

        void Post(Action a)
        {
            try { if (!invoker.IsDisposed) invoker.BeginInvoke(a); } catch { }
        }

        // Visible devices: every source merged, duplicates collapsed, hidden ones removed.
        public List<Device> OrderedDevices()
        {
            return merged.Where(d => !IsHidden(d)).ToList();
        }

        // A device's data is live unless it comes from G HUB and G HUB isn't reachable.
        public bool Live(Device d) { return d.Source != DeviceSource.GHub || GHubConnected; }

        public bool AnyNative { get { return merged.Any(d => d.Source != DeviceSource.GHub); } }

        int Score(Device d)
        {
            bool live = Live(d);
            int s = 0;
            if (d.Source == DeviceSource.GHub && GHubConnected) s += 1000; // most precise: calibrated %, hours left
            if (live && d.IsActive) s += 100;
            if (live && d.IsConnecting) s += 50;
            if (d.HasBatteryData) s += 10;
            if (d.Source == DeviceSource.Native) s += 2;
            return s;
        }

        // Groups devices that share any hardware key (same physical device seen by several sources:
        // G HUB + HID++, receiver + USB cable, ...) and keeps the best source of each group.
        void Merge()
        {
            var all = devices.Values.Concat(nativeDevices.Values).ToList();
            int n = all.Count;
            var parent = Enumerable.Range(0, n).ToArray();
            Func<int, int> find = null;
            find = x => parent[x] == x ? x : (parent[x] = find(parent[x]));
            var owner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < n; i++)
                foreach (var k in all[i].Keys)
                {
                    int o;
                    if (owner.TryGetValue(k, out o)) parent[find(i)] = find(o); else owner[k] = i;
                }

            var result = new List<Device>();
            foreach (var g in Enumerable.Range(0, n).GroupBy(i => find(i)))
            {
                var members = g.Select(i => all[i]).ToList();
                var best = members.OrderByDescending(Score).First();
                var view = best.Clone();
                foreach (var m in members) view.Keys.UnionWith(m.Keys);
                if (string.IsNullOrEmpty(view.Type)) view.Type = members.Select(m => m.Type).FirstOrDefault(t => !string.IsNullOrEmpty(t)) ?? "";
                // Prefer the friendliest name we have (G HUB > device-reported > receiver short name).
                var named = members.Where(m => !string.IsNullOrEmpty(m.ShortName)).OrderByDescending(m => m.Source == DeviceSource.GHub ? 2 : m.Inited ? 1 : 0).FirstOrDefault();
                if (named != null) { view.Name = named.Name; view.ShortName = named.ShortName; }
                result.Add(view);

                bool coveredByGHub = best.Source == DeviceSource.GHub && GHubConnected;
                foreach (var m in members.Where(m => m.Source == DeviceSource.Native)) native.SetCovered(m.Id, coveredByGHub);
            }
            merged = result.OrderBy(d => d.Rank).ThenBy(d => d.Name).ToList();
        }

        // ---------- Hidden devices ----------

        bool IsHidden(Device d) { return hidden.Contains(d.StableKey) || d.Keys.Any(k => hidden.Contains(k)); }

        void LoadHidden()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    var v = k == null ? null : k.GetValue("Hidden") as string[];
                    if (v != null) foreach (var s in v) hidden.Add(s);
                }
            }
            catch { }
        }

        void SaveHidden()
        {
            try { using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey)) k.SetValue("Hidden", hidden.ToArray(), RegistryValueKind.MultiString); }
            catch { }
        }

        void SetHidden(Device d, bool hide)
        {
            if (hide) hidden.Add(d.StableKey);
            else { hidden.Remove(d.StableKey); foreach (var k in d.Keys) hidden.Remove(k); }
            SaveHidden();
            RenderNow();
        }

        void BuildDevicesMenu()
        {
            miDevices.DropDownItems.Clear();
            if (merged.Count == 0)
            {
                miDevices.DropDownItems.Add(new ToolStripMenuItem(L.MenuNoDevices) { Enabled = false });
                return;
            }
            foreach (var d in merged)
            {
                var dev = d;
                string name = string.IsNullOrEmpty(dev.ShortName) ? dev.Name : dev.ShortName;
                var item = new ToolStripMenuItem(name) { Checked = !IsHidden(dev), CheckOnClick = false };
                item.Click += (s, e) => SetHidden(dev, !IsHidden(dev));
                miDevices.DropDownItems.Add(item);
            }
            miDevices.DropDownItems.Add(new ToolStripSeparator());
            miDevices.DropDownItems.Add(new ToolStripMenuItem(L.MenuDevicesHint) { Enabled = false });
        }

        // ---------- G HUB messages ----------

        void OnMessage(Dictionary<string, object> m)
        {
            var result = J.Obj(m, "result");
            if (result != null && J.Str(result, "code") != null && J.Str(result, "code") != "SUCCESS") return;
            var payload = J.Obj(m, "payload");
            if (payload == null) return;
            string path = J.Str(m, "path") ?? "";

            if (path == "/devices/list") HandleList(payload);
            else if (path == "/devices/state/changed") HandleDeviceInfo(payload, false);
            else if (path == "/battery/state/changed" || (path.StartsWith("/battery/") && path.EndsWith("/state"))) HandleBattery(payload);
        }

        void HandleList(Dictionary<string, object> payload)
        {
            var arr = J.Get(payload, "deviceInfos") as object[];
            if (arr == null) return;
            var seen = new HashSet<string>();
            foreach (var o in arr)
            {
                var info = o as Dictionary<string, object>;
                string id = HandleDeviceInfo(info, true);
                if (id != null) seen.Add(id);
            }
            foreach (var id in devices.Keys.Where(k => !seen.Contains(k)).ToList()) devices.Remove(id);
            MarkDirty();
        }

        string HandleDeviceInfo(Dictionary<string, object> info, bool fromList)
        {
            string id = J.Str(info, "id");
            if (id == null) return null;
            var caps = J.Obj(info, "capabilities");
            Device d;
            devices.TryGetValue(id, out d);
            if (caps != null && !J.Bool(caps, "hasBatteryStatus"))
            {
                if (d != null) { devices.Remove(id); MarkDirty(); }
                return null;
            }
            if (d == null)
            {
                if (caps == null) return null; // unknown device without capabilities: wait for /devices/list
                d = new Device { Id = id };
                devices[id] = d;
            }
            bool wasActive = d.IsActive;
            d.Name = J.Str(info, "extendedDisplayName") ?? J.Str(info, "displayName") ?? d.Name;
            d.ShortName = J.Str(info, "displayName") ?? d.ShortName;
            d.Type = J.Str(info, "deviceType") ?? d.Type;
            d.State = J.Str(info, "state") ?? d.State;
            d.Conn = J.Str(info, "displayConnectionType") ?? d.Conn;
            // Hardware keys: product id + every interface id ("046d_40bd", "046d_0af7_0" ...)
            double pid = J.Num(info, "pid", -1);
            if (pid > 0) d.Keys.Add(NativeProvider.Key((ushort)pid));
            var fw = J.Get(info, "fwInfo") as object[];
            if (fw != null)
                foreach (var o in fw)
                {
                    var iid = J.Str(o as Dictionary<string, object>, "interfaceId");
                    if (iid == null) continue;
                    var parts = iid.Split('_');
                    ushort p;
                    if (parts.Length >= 2 && ushort.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out p))
                        d.Keys.Add(NativeProvider.Key(p));
                }
            if (d.IsActive && (fromList || !wasActive || !d.HasBatteryData))
                gh.Request("GET", "/battery/" + id + "/state");
            MarkDirty();
            return id;
        }

        void HandleBattery(Dictionary<string, object> p)
        {
            string id = J.Str(p, "deviceId");
            Device d;
            if (id == null || !devices.TryGetValue(id, out d)) { gh.Request("GET", "/devices/list"); return; }
            if (!J.Has(p, "percentage")) return;
            d.Percent = (int)Math.Round(J.Num(p, "percentage", -1));
            d.Charging = J.Bool(p, "charging");
            d.Full = J.Bool(p, "fullyCharged");
            d.Critical = J.Bool(p, "criticalLevel");
            d.Mileage = J.Num(p, "mileage", -1);
            d.HasBatteryData = d.Percent >= 0;
            MarkDirty();
        }

        void MarkDirty()
        {
            DateTime now = DateTime.Now;
            if (firstDirty == DateTime.MinValue) firstDirty = now;
            if ((now - firstDirty).TotalMilliseconds > 3000) { RenderNow(); return; } // never delay more than 3 s
            settle.Stop();
            settle.Start();
        }

        // At sign-in Windows may start us before the taskbar exists: retry every 3 s (up to 5 min),
        // then switch from the tray-icon fallback to the widget.
        void RetryWidget()
        {
            var t = new Timer { Interval = 3000 };
            int tries = 0;
            t.Tick += (s, e) =>
            {
                if (widget.Start()) { t.Stop(); t.Dispose(); UpdateIcons(true); }
                else if (++tries >= 100) { t.Stop(); t.Dispose(); }
            };
            t.Start();
        }

        void RenderNow()
        {
            settle.Stop();
            firstDirty = DateTime.MinValue;
            Merge();
            UpdateIcons(false);
            flyout.Refresh2();
        }

        // ---------- Tray icons (fallback) ----------

        NotifyIcon NewIcon()
        {
            var n = new NotifyIcon { ContextMenuStrip = menu };
            n.MouseUp += (s, e) => { if (e.Button == MouseButtons.Left) flyout.Toggle(Cursor.Position); };
            return n;
        }

        void UpdateIcons(bool force)
        {
            if (previewPath != null) return;
            if (widget.Active)
            {
                foreach (var n in icons.Values) { n.Visible = false; n.Dispose(); }
                icons.Clear();
                iconSig.Clear();
                placeholder.Visible = false;
                widget.Render();
                return;
            }
            bool light = Theme.TaskbarLight();
            var list = OrderedDevices();
            foreach (var id in icons.Keys.Where(k => !devices.ContainsKey(k)).ToList())
            {
                icons[id].Visible = false;
                icons[id].Dispose();
                icons.Remove(id);
                iconSig.Remove(id);
            }
            foreach (var d in list)
            {
                NotifyIcon n;
                if (!icons.TryGetValue(d.Id, out n)) { n = NewIcon(); icons[d.Id] = n; }
                string sig = string.Join("|", Live(d), d.State, d.HasBatteryData, d.Percent, d.Charging, d.Critical, light, IconSize());
                string old;
                if (force || !iconSig.TryGetValue(d.Id, out old) || old != sig)
                {
                    var prev = n.Icon;
                    n.Icon = RenderIcon(d, Live(d));
                    if (prev != null) prev.Dispose();
                    iconSig[d.Id] = sig;
                }
                n.Text = d.Tooltip(Live(d));
                n.Visible = true;
            }
            placeholder.Text = GHubConnected ? L.TipNoDevices : L.TipWaiting;
            placeholder.Visible = list.Count == 0;
            SchedulePromote();
        }

        // Windows 11 puts new icons in the overflow menu (^). Explorer records each icon under
        // HKCU\Control Panel\NotifyIconSettings\<id>; IsPromoted=1 shows it on the taskbar.
        // Only set when IsPromoted is missing: if the user hid it manually (IsPromoted=0), respect that.
        Timer promoteTimer;
        int promoteTries;

        void SchedulePromote()
        {
            if (promoteTimer == null)
            {
                promoteTimer = new Timer { Interval = 2000 };
                promoteTimer.Tick += (s, e) =>
                {
                    bool pending = PromoteIcons();
                    if (!pending || ++promoteTries >= 5) promoteTimer.Stop();
                };
            }
            promoteTries = 0;
            promoteTimer.Stop();
            promoteTimer.Start();
        }

        static bool PromoteIcons()
        {
            bool mine = false;
            try
            {
                string exe = Application.ExecutablePath;
                using (var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings"))
                {
                    if (root == null) return true;
                    foreach (var name in root.GetSubKeyNames())
                    {
                        using (var k = root.OpenSubKey(name, true))
                        {
                            if (k == null) continue;
                            var path = k.GetValue("ExecutablePath") as string;
                            if (path == null || !string.Equals(path, exe, StringComparison.OrdinalIgnoreCase)) continue;
                            mine = true;
                            if (k.GetValue("IsPromoted") == null) k.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                        }
                    }
                }
            }
            catch { }
            return !mine; // retry if Explorer hasn't registered our icons yet
        }

        static int IconSize()
        {
            int sz = Native.GetSystemMetrics(49); // SM_CXSMICON
            return sz > 0 ? sz : 16;
        }

        static string numberFont;
        static string NumberFont()
        {
            if (numberFont != null) return numberFont;
            foreach (var f in new[] { "Bahnschrift SemiBold SemiConden", "Bahnschrift", "Segoe UI" })
            {
                try { using (new FontFamily(f)) { numberFont = f; return f; } } catch { }
            }
            return numberFont = "Segoe UI";
        }

        // Tray icon: the percentage in large digits plus a small level bar below.
        // Off / no G HUB: the dimmed device glyph.
        public static Icon RenderIcon(Device d, bool ghub)
        {
            int size = IconSize();
            bool light = Theme.TaskbarLight();
            var bmp = RenderIconBitmap(d, ghub, light, size);
            IntPtr h = bmp.GetHicon();
            Icon ic = (Icon)Icon.FromHandle(h).Clone();
            Native.DestroyIcon(h);
            bmp.Dispose();
            return ic;
        }

        public static Bitmap RenderIconBitmap(Device d, bool ghub, bool light, int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                bool number = d != null && ghub && d.IsActive && d.HasBatteryData && d.Percent >= 0;
                if (number)
                {
                    Color c = LevelIconColor(d, light, fg);
                    int barH = Math.Max(2, (int)Math.Round(size / 8f));
                    float textH = size - barH - Math.Max(1, size / 16f);
                    DrawFitted(g, d.Percent.ToString(), NumberFont(), FontStyle.Regular, c, new RectangleF(0, 0, size, textH));
                    var track = new RectangleF(size * 0.06f, size - barH, size * 0.88f, barH);
                    using (var b = new SolidBrush(Color.FromArgb(light ? 60 : 80, fg))) g.FillRectangle(b, track);
                    using (var b = new SolidBrush(c))
                        g.FillRectangle(b, track.X, track.Y, Math.Max(1, track.Width * Math.Min(100, d.Percent) / 100f), barH);
                }
                else
                {
                    string glyph = d == null ? "" : d.Glyph;
                    int alpha = d == null ? 150 : (ghub && d.IsConnecting ? 220 : 120);
                    using (var f = Gfx.Font(Gfx.IconFontName, size * 0.78f, FontStyle.Regular))
                    using (var b = new SolidBrush(Color.FromArgb(alpha, fg)))
                    {
                        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        g.DrawString(glyph, f, b, new RectangleF(0, 0, size, size), sf);
                    }
                }
            }
            return bmp;
        }

        static Color LevelIconColor(Device d, bool light, Color fg)
        {
            if (d.Charging) return light ? Theme.Hex(0x0F7B0F) : Theme.Hex(0x6CCB5F);
            if (d.Critical || d.Percent <= 10) return light ? Theme.Hex(0xC42B1C) : Theme.Hex(0xFF6B6B);
            if (d.Percent <= 20) return light ? Theme.Hex(0x9D5D00) : Theme.Hex(0xFCE100);
            return fg;
        }

        // Draws the text as large as possible inside r, centered on the actual digit outlines.
        static void DrawFitted(Graphics g, string text, string family, FontStyle style, Color c, RectangleF r)
        {
            using (var ff = new FontFamily(family))
            {
                float em = r.Height * 1.6f;
                GraphicsPath path = null;
                RectangleF b = RectangleF.Empty;
                for (int i = 0; i < 40; i++)
                {
                    if (path != null) path.Dispose();
                    path = new GraphicsPath();
                    path.AddString(text, ff, (int)style, em, PointF.Empty, StringFormat.GenericTypographic);
                    b = path.GetBounds();
                    if (b.Width <= r.Width && b.Height <= r.Height) break;
                    em *= 0.94f;
                }
                using (var m = new Matrix())
                {
                    m.Translate(r.X + (r.Width - b.Width) / 2 - b.X, r.Y + (r.Height - b.Height) / 2 - b.Y);
                    path.Transform(m);
                }
                using (var br = new SolidBrush(c)) g.FillPath(br, path);
                path.Dispose();
            }
        }

        // ---------- Menu, startup with Windows, system events ----------

        // Applies the current Windows theme to the menu and every submenu (each dropdown has its own renderer).
        void ThemeMenu()
        {
            var t = Theme.Current();
            ApplyMenuTheme(menu, new MenuRenderer(t), t);
        }

        static void ApplyMenuTheme(ToolStripDropDown dd, MenuRenderer r, Theme t)
        {
            dd.Renderer = r;
            dd.BackColor = t.Bg;
            dd.ForeColor = t.Text;
            foreach (ToolStripItem i in dd.Items)
            {
                i.ForeColor = t.Text;
                i.BackColor = t.Bg;
                var mi = i as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems) ApplyMenuTheme(mi.DropDown, r, t);
            }
        }

        // Windows 11-style rounded corners and border for a menu popup.
        static void RoundMenu(ToolStripDropDown dd)
        {
            try
            {
                var t = Theme.Current();
                int round = 3; Native.DwmSetWindowAttribute(dd.Handle, 33, ref round, 4);  // DWMWCP_ROUNDSMALL
                int border = Theme.ColorRef(t.Border); Native.DwmSetWindowAttribute(dd.Handle, 34, ref border, 4);
            }
            catch { }
        }

        static bool IsStartup()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        public static void SetStartup(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                else if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
            }
        }

        static void OpenGHub()
        {
            string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"LGHUB\lghub.exe");
            try { if (File.Exists(p)) Process.Start(p); } catch { }
        }

        void OnPrefsChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            Post(() => { UpdateIcons(true); if (flyout.Visible) flyout.ShowAt(Cursor.Position); });
        }

        void OnPower(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) gh.Request("GET", "/devices/list");
        }

        void SavePreview()
        {
            float scale = 1.5f;
            var sz = flyout.LayoutSize(scale);
            int pad = 20, iconScale = 4, iconBase = 24;
            var list = OrderedDevices();
            int stripH = iconBase * iconScale + 2 * pad;
            using (var bmp = new Bitmap(sz.Width + 2 * pad, sz.Height + 2 * pad + stripH))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(90, 90, 90));
                using (var panel = new Bitmap(sz.Width, sz.Height))
                {
                    using (var pg = Graphics.FromImage(panel)) flyout.PaintAll(pg, sz, scale, Theme.Current());
                    g.DrawImage(panel, pad, pad);
                }
                bool light = Theme.TaskbarLight();
                int x = pad, y = sz.Height + 2 * pad;
                using (var tb = new SolidBrush(light ? Color.FromArgb(238, 238, 238) : Color.FromArgb(28, 28, 28)))
                    g.FillRectangle(tb, 0, y - pad / 2, bmp.Width, stripH);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                var all = new List<Device>(list);
                foreach (var d in all.Concat(new Device[] { null }))
                {
                    using (var ib = RenderIconBitmap(d, d != null && Live(d), light, iconBase))
                        g.DrawImage(ib, x, y, iconBase * iconScale, iconBase * iconScale);
                    x += iconBase * iconScale + pad;
                }
                bmp.Save(previewPath, ImageFormat.Png);
            }
        }

        protected override void ExitThreadCore()
        {
            native.Stop();
            bluetooth.Stop();
            watcher.Dispose();
            SystemEvents.UserPreferenceChanged -= OnPrefsChanged;
            SystemEvents.PowerModeChanged -= OnPower;
            gh.Stop();
            widget.Dispose();
            foreach (var n in icons.Values) { n.Visible = false; n.Dispose(); }
            placeholder.Visible = false;
            placeholder.Dispose();
            flyout.Dispose();
            base.ExitThreadCore();
        }
    }

    // Menu renderer that follows the theme everywhere: text (normal / disabled), check marks, submenu arrows
    // and separators. The stock renderer draws the check mark and arrows in black, invisible on dark menus.
    sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        readonly Theme t;
        public MenuRenderer(Theme t) : base(new MenuColors(t)) { this.t = t; RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? t.Text : t.Text2;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item != null && !e.Item.Enabled ? t.Text2 : t.Text;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var f = Gfx.Font(Gfx.IconFontName, Math.Max(10, r.Height * 0.7f), FontStyle.Regular))
                TextRenderer.DrawText(e.Graphics, "", f, r, e.Item.Enabled ? t.Text : t.Text2,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var p = new Pen(t.Border)) e.Graphics.DrawLine(p, 4, y, e.Item.Width - 4, y);
        }
    }

    sealed class MenuColors : ProfessionalColorTable
    {
        readonly Theme t;
        public MenuColors(Theme t) { this.t = t; UseSystemColors = false; }
        Color Hover { get { return t.Dark ? Theme.Hex(0x3A3A3A) : Theme.Hex(0xE8E8E8); } }
        public override Color ToolStripDropDownBackground { get { return t.Bg; } }
        public override Color ImageMarginGradientBegin { get { return t.Bg; } }
        public override Color ImageMarginGradientMiddle { get { return t.Bg; } }
        public override Color ImageMarginGradientEnd { get { return t.Bg; } }
        public override Color MenuBorder { get { return t.Border; } }
        public override Color MenuItemBorder { get { return Hover; } }
        public override Color MenuItemSelected { get { return Hover; } }
        public override Color SeparatorDark { get { return t.Border; } }
        public override Color SeparatorLight { get { return t.Bg; } }
        public override Color CheckBackground { get { return Hover; } }
        public override Color CheckSelectedBackground { get { return Hover; } }
        public override Color CheckPressedBackground { get { return Hover; } }
    }
}
