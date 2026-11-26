using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BatteryBar
{
    // Reads battery straight from Logitech hardware, without G HUB:
    //  - HID++ 2.0 over receivers (LIGHTSPEED / Unifying, one "slot" per paired device) and over direct
    //    USB / Bluetooth connections (device index 0xFF). Battery features 0x1004, 0x1000, 0x1001.
    //  - "Centurion" vendor protocol for headsets like the PRO X 2 LIGHTSPEED (usage page 0xFFA0).
    // Devices are identified by their Logitech product IDs (e.g. 046D:40BD) so TrayApp can merge them
    // with what G HUB reports. Devices that G HUB already covers are not polled (we only listen).
    sealed class NativeProvider
    {
        public event Action<Device> Changed;   // receives a snapshot (clone)
        public event Action<string> Removed;

        readonly Dictionary<string, Endpoint> endpoints = new Dictionary<string, Endpoint>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> covered = new HashSet<string>();
        readonly SemaphoreSlim scanLock = new SemaphoreSlim(1, 1);
        Timer pollTimer;
        volatile bool stopped;

        public void Start()
        {
            Rescan();
            pollTimer = new Timer(_ => Poll(), null, 30000, 30000);
        }

        public void Stop()
        {
            stopped = true;
            if (pollTimer != null) pollTimer.Dispose();
            lock (endpoints)
            {
                foreach (var e in endpoints.Values) e.Dispose();
                endpoints.Clear();
            }
        }

        // TrayApp tells us which of our devices G HUB already shows. Uncovering triggers an immediate read.
        public void SetCovered(string id, bool value)
        {
            bool changed;
            lock (covered) changed = value ? covered.Add(id) : covered.Remove(id);
            if (changed && !value)
            {
                Endpoint ep = FindEndpoint(id);
                if (ep != null) Task.Run(() => ep.RefreshAsync(id));
            }
        }

        public bool IsCovered(string id) { lock (covered) return covered.Contains(id); }

        public void Rescan() { if (!stopped) Task.Run(() => RescanAsync()); }

        async Task RescanAsync()
        {
            await scanLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (stopped) return;
                var infos = HidApi.Enumerate((v, p) => v == 0x046D);
                var found = new Dictionary<string, Func<Endpoint>>(StringComparer.OrdinalIgnoreCase);
                foreach (var lng in infos.Where(i => i.UsagePage == 0xFF00 && i.Usage == 0x0002))
                {
                    var l = lng;
                    var sh = infos.FirstOrDefault(i => i.UsagePage == 0xFF00 && i.Usage == 0x0001 && i.Pid == l.Pid && i.ContainerId == l.ContainerId);
                    found[l.Path] = () => new HidppEndpoint(this, l, sh);
                }
                foreach (var c in infos.Where(i => i.UsagePage == 0xFFA0 && CenturionEndpoint.Supports(i.Pid)))
                {
                    var cc = c;
                    found[cc.Path] = () => new CenturionEndpoint(this, cc);
                }

                List<Endpoint> gone, added = new List<Endpoint>();
                lock (endpoints)
                {
                    gone = endpoints.Where(kv => !found.ContainsKey(kv.Key) || kv.Value.Dead).Select(kv => kv.Value).ToList();
                    foreach (var g in gone) endpoints.Remove(g.Key);
                    foreach (var kv in found)
                        if (!endpoints.ContainsKey(kv.Key)) { var ep = kv.Value(); endpoints[kv.Key] = ep; added.Add(ep); }
                }
                foreach (var g in gone) { g.Dispose(); foreach (var id in g.DeviceIds()) Remove(id); }
                foreach (var ep in added)
                {
                    try { await ep.InitAsync().ConfigureAwait(false); } catch { }
                }
            }
            finally { scanLock.Release(); }
        }

        void Poll()
        {
            List<Endpoint> list;
            lock (endpoints) list = endpoints.Values.ToList();
            foreach (var ep in list)
            {
                if (ep.Dead) { Rescan(); continue; }
                var e = ep;
                Task.Run(() => e.PollAsync());
            }
        }

        Endpoint FindEndpoint(string deviceId)
        {
            lock (endpoints) return endpoints.Values.FirstOrDefault(e => e.DeviceIds().Contains(deviceId));
        }

        internal void Emit(Device d)
        {
            var h = Changed;
            if (h == null || stopped) return;
            Device snap;
            lock (d) snap = d.Clone();
            h(snap);
        }
        internal void Remove(string id) { var h = Removed; if (h != null) h(id); }
        internal void EndpointDied(Endpoint ep)
        {
            if (stopped) return;
            foreach (var id in ep.DeviceIds()) Remove(id);
            Rescan();
        }

        internal static string Key(ushort pid) { return "046D:" + pid.ToString("X4"); }
        internal static string Hash(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char c in s.ToUpperInvariant()) h = (h ^ c) * 16777619;
                return h.ToString("x8");
            }
        }
    }

    abstract class Endpoint : IDisposable
    {
        public string Key;
        public volatile bool Dead;
        protected readonly NativeProvider P;
        protected Endpoint(NativeProvider p, string key) { P = p; Key = key; }
        public abstract Task InitAsync();
        public abstract Task PollAsync();
        public abstract Task RefreshAsync(string deviceId);
        public abstract List<string> DeviceIds();
        public abstract void Dispose();
    }

    // ------------------------------------------------------------------------------------------------
    // HID++ (receiver or directly connected device)
    // ------------------------------------------------------------------------------------------------
    sealed class HidppEndpoint : Endpoint
    {
        const byte SW = 0x0E; // our software id (low nibble of byte 3); events from devices use 0
        static readonly TimeSpan ReadEvery = TimeSpan.FromMinutes(5), RetryOfflineEvery = TimeSpan.FromSeconds(60);

        readonly HidInfo longInfo, shortInfo;
        HidStream lng, sht;
        bool receiver, disposed;
        readonly Dictionary<byte, Slot> slots = new Dictionary<byte, Slot>();
        readonly SemaphoreSlim reqLock = new SemaphoreSlim(1, 1);
        volatile Func<byte[], bool> waitMatch;
        volatile TaskCompletionSource<byte[]> waitTcs;

        sealed class Slot
        {
            public byte Index;
            public Device Dev;
            public ushort BatFeature;
            public byte BatIdx, WdsIdx;
            public bool Inited;
            public DateTime LastRead, LastTry;
            public readonly SemaphoreSlim Busy = new SemaphoreSlim(1, 1);
        }

        public HidppEndpoint(NativeProvider p, HidInfo lng, HidInfo sht) : base(p, lng.Path)
        {
            longInfo = lng;
            shortInfo = sht;
        }

        public override List<string> DeviceIds() { lock (slots) return slots.Values.Select(s => s.Dev.Id).ToList(); }

        public override async Task InitAsync()
        {
            lng = HidStream.Open(longInfo);
            if (lng == null) { Dead = true; return; }
            if (shortInfo != null) sht = HidStream.Open(shortInfo);
            ReadLoop(lng);
            if (sht != null) ReadLoop(sht);

            // Receivers answer HID++ 1.0 register reads at device index 0xFF; devices don't.
            var r = await Req10(0x81, 0x02, null).ConfigureAwait(false);
            receiver = Ok10(r, 0x81);
            if (receiver)
            {
                // Make sure the receiver reports connect/disconnect (0x41) notifications: bits "wireless" (0x100)
                // and "software present" (0x800) of register 0x00. G HUB usually has them on already.
                var n = await Req10(0x81, 0x00, null).ConfigureAwait(false);
                if (Ok10(n, 0x81) && (n[5] & 0x09) != 0x09)
                    await Req10(0x80, 0x00, new byte[] { n[4], (byte)(n[5] | 0x09), n[6] }).ConfigureAwait(false);

                bool anyPairing = false;
                for (byte i = 1; i <= 6; i++)
                {
                    var pi = await Req10(0x83, 0xB5, new byte[] { (byte)(0x20 + i - 1) }).ConfigureAwait(false);
                    if (!Ok10(pi, 0x83) || pi.Length < 12) continue;
                    anyPairing = true;
                    ushort wpid = (ushort)((pi[7] << 8) | pi[8]);
                    var s = GetSlot(i);
                    if (wpid != 0) s.Dev.Keys.Add(NativeProvider.Key(wpid));
                    s.Dev.Type = KindToType(pi[11] & 0x0F);
                    var nm = await Req10(0x83, 0xB5, new byte[] { (byte)(0x40 + i - 1) }).ConfigureAwait(false);
                    if (Ok10(nm, 0x83) && nm.Length > 6)
                    {
                        string name = Ascii(nm, 6, Math.Min(nm[5], nm.Length - 6));
                        if (name.Length > 0) { s.Dev.Name = name; s.Dev.ShortName = name; }
                    }
                }
                for (byte i = 1; i <= 6; i++)
                {
                    bool known;
                    lock (slots) known = slots.ContainsKey(i);
                    if (known || !anyPairing) await TryInitSlot(i, !known).ConfigureAwait(false);
                    Slot s = FindSlot(i);
                    if (s != null && s.Dev.State == "") { s.Dev.State = "NOT_CONNECTED"; P.Emit(s.Dev); }
                }
            }
            else
            {
                var s = GetSlot(0xFF);
                s.Dev.Keys.Add(NativeProvider.Key(longInfo.Pid));
                if (!string.IsNullOrEmpty(longInfo.Product)) { s.Dev.Name = longInfo.Product; s.Dev.ShortName = longInfo.Product; }
                await TryInitSlot(0xFF, false).ConfigureAwait(false);
                if (!s.Inited) { lock (slots) slots.Remove(0xFF); P.Remove(s.Dev.Id); } // not a HID++ 2.0 device with battery
            }
        }

        public override async Task PollAsync()
        {
            List<Slot> list;
            lock (slots) list = slots.Values.ToList();
            foreach (var s in list)
            {
                if (P.IsCovered(s.Dev.Id)) continue;
                DateTime now = DateTime.Now;
                if (s.Dev.IsActive && now - s.LastRead >= ReadEvery) await ReadBattery(s, true).ConfigureAwait(false);
                else if (!s.Dev.IsActive && now - s.LastTry >= RetryOfflineEvery) await TryInitSlot(s.Index, false).ConfigureAwait(false);
            }
        }

        public override async Task RefreshAsync(string deviceId)
        {
            Slot s;
            lock (slots) s = slots.Values.FirstOrDefault(x => x.Dev.Id == deviceId);
            if (s == null) return;
            if (s.Inited && s.Dev.IsActive) await ReadBattery(s, true).ConfigureAwait(false);
            else await TryInitSlot(s.Index, false).ConfigureAwait(false);
        }

        Slot GetSlot(byte idx)
        {
            lock (slots)
            {
                Slot s;
                if (!slots.TryGetValue(idx, out s))
                {
                    s = new Slot { Index = idx };
                    s.Dev = new Device
                    {
                        Id = "hidpp:" + NativeProvider.Hash(longInfo.Path) + ":" + idx.ToString("X2"),
                        Source = DeviceSource.Native,
                        Inited = false,
                        Type = "",
                        Conn = idx == 0xFF ? (IsBluetooth(longInfo.Path) ? "BLUETOOTH" : "USB") : "WIRELESS",
                    };
                    slots[idx] = s;
                }
                return s;
            }
        }

        Slot FindSlot(byte idx) { lock (slots) { Slot s; return slots.TryGetValue(idx, out s) ? s : null; } }

        static bool IsBluetooth(string path)
        {
            string p = path.ToUpperInvariant();
            return p.Contains("{00001124-") || p.Contains("BTHENUM") || p.Contains("BTHLE") || p.Contains("_VID&0002046D");
        }

        // Ping the device; on first success discover its features, name and IDs; then read the battery.
        async Task TryInitSlot(byte idx, bool createOnlyIfOnline)
        {
            Slot s = createOnlyIfOnline ? null : FindSlot(idx);
            if (s != null && !await s.Busy.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                if (s != null) s.LastTry = DateTime.Now;
                var ping = await Req20(idx, 0x00, 1, new byte[] { 0, 0, 0x5A }, 800).ConfigureAwait(false);
                bool online = Ok20(ping, 0x00);
                if (!online)
                {
                    if (s != null && s.Dev.State != "NOT_CONNECTED") { s.Dev.State = "NOT_CONNECTED"; P.Emit(s.Dev); }
                    return;
                }
                if (s == null)
                {
                    s = GetSlot(idx);
                    await s.Busy.WaitAsync().ConfigureAwait(false);
                }
                s.LastTry = DateTime.Now;
                if (!s.Inited) await Discover(s).ConfigureAwait(false);
                if (s.BatIdx == 0)
                {
                    // No battery feature: not interesting (e.g. a wired-only device).
                    lock (slots) slots.Remove(idx);
                    P.Remove(s.Dev.Id);
                    return;
                }
                s.Dev.State = "ACTIVE";
                await ReadBattery(s, false).ConfigureAwait(false);
                P.Emit(s.Dev);
            }
            finally { if (s != null) { try { s.Busy.Release(); } catch { } } }
        }

        async Task Discover(Slot s)
        {
            byte idx = s.Index;
            byte fInfo = await GetFeature(idx, 0x0003).ConfigureAwait(false);
            byte fName = await GetFeature(idx, 0x0005).ConfigureAwait(false);
            s.WdsIdx = await GetFeature(idx, 0x1D4B).ConfigureAwait(false);
            foreach (ushort f in new ushort[] { 0x1004, 0x1000, 0x1001 })
            {
                byte bi = await GetFeature(idx, f).ConfigureAwait(false);
                if (bi != 0) { s.BatIdx = bi; s.BatFeature = f; break; }
            }
            if (fInfo != 0)
            {
                // getDeviceInfo: [4]=entities [5..8]=unitId [9..10]=transport [11..16]=up to 3 product IDs
                var r = await Req20(idx, fInfo, 0, null).ConfigureAwait(false);
                if (Ok20(r, fInfo))
                    for (int i = 11; i + 1 <= 16; i += 2)
                    {
                        ushort pid = (ushort)((r[i] << 8) | r[i + 1]);
                        if (pid != 0) s.Dev.Keys.Add(NativeProvider.Key(pid));
                    }
            }
            if (fName != 0)
            {
                var c = await Req20(idx, fName, 0, null).ConfigureAwait(false);
                int len = Ok20(c, fName) ? c[4] : 0;
                var sb = new StringBuilder();
                while (sb.Length < len)
                {
                    var n = await Req20(idx, fName, 1, new byte[] { (byte)sb.Length }).ConfigureAwait(false);
                    if (!Ok20(n, fName)) break;
                    string part = Ascii(n, 4, Math.Min(16, len - sb.Length));
                    if (part.Length == 0) break;
                    sb.Append(part);
                }
                if (sb.Length > 0) { s.Dev.Name = sb.ToString(); s.Dev.ShortName = sb.ToString(); }
                var t = await Req20(idx, fName, 2, null).ConfigureAwait(false);
                if (Ok20(t, fName)) s.Dev.Type = DeviceTypeToType(t[4]);
            }
            if (string.IsNullOrEmpty(s.Dev.Name)) { s.Dev.Name = L.LogitechDevice; s.Dev.ShortName = s.Dev.Name; }
            s.Inited = true;
            s.Dev.Inited = true;
        }

        async Task ReadBattery(Slot s, bool emit)
        {
            byte func = (byte)(s.BatFeature == 0x1004 ? 1 : 0);
            var r = await Req20(s.Index, s.BatIdx, func, null).ConfigureAwait(false);
            if (!Ok20(r, s.BatIdx))
            {
                if (s.Dev.State != "NOT_CONNECTED") { s.Dev.State = "NOT_CONNECTED"; P.Emit(s.Dev); }
                return;
            }
            ParseBattery(s, r);
            s.Dev.State = "ACTIVE";
            if (emit) P.Emit(s.Dev);
        }

        static readonly int[,] LiPo = { { 4186, 100 }, { 4067, 90 }, { 3989, 80 }, { 3922, 70 }, { 3859, 60 }, { 3811, 50 },
                                        { 3778, 40 }, { 3751, 30 }, { 3717, 20 }, { 3671, 10 }, { 3646, 5 }, { 3579, 2 }, { 3500, 0 } };

        void ParseBattery(Slot s, byte[] r)
        {
            lock (s.Dev) ParseBatteryLocked(s, r);
        }

        void ParseBatteryLocked(Slot s, byte[] r)
        {
            var d = s.Dev;
            s.LastRead = DateTime.Now;
            if (s.BatFeature == 0x1004)
            {
                // [4]=state of charge %, [5]=level flags (8 full, 4 good, 2 low, 1 critical), [6]=charging status, [7]=external power
                int soc = r[4], level = r[5], st = r[6];
                d.Percent = soc > 0 ? soc : (level & 8) != 0 ? 90 : (level & 4) != 0 ? 50 : (level & 2) != 0 ? 20 : (level & 1) != 0 ? 5 : 0;
                d.Charging = st == 1 || st == 2 || st == 3;
                d.Full = st == 3;
                d.Critical = (level & 1) != 0;
            }
            else if (s.BatFeature == 0x1000)
            {
                // [4]=level %, [5]=next level, [6]=status (0 discharging, 1 recharging, 2 almost full, 3 full, 4 slow recharge)
                d.Percent = r[4];
                int st = r[6];
                d.Charging = st >= 1 && st <= 4;
                d.Full = st == 3;
                d.Critical = r[4] > 0 && r[4] <= 5;
            }
            else
            {
                // 0x1001: [4..5]=millivolts, [6]=flags (bit 7 = external power / charging, low bits = charge status)
                int mv = (r[4] << 8) | r[5], flags = r[6];
                d.Percent = VoltageToPercent(mv);
                d.Charging = (flags & 0x80) != 0;
                d.Full = d.Charging && (flags & 0x07) == 1;
                d.Critical = d.Percent <= 5;
            }
            d.HasBatteryData = d.Percent >= 0;
        }

        static int VoltageToPercent(int mv)
        {
            if (mv >= LiPo[0, 0]) return 100;
            for (int i = 1; i < LiPo.GetLength(0); i++)
                if (mv >= LiPo[i, 0])
                {
                    double t = (double)(mv - LiPo[i, 0]) / (LiPo[i - 1, 0] - LiPo[i, 0]);
                    return (int)Math.Round(LiPo[i, 1] + t * (LiPo[i - 1, 1] - LiPo[i, 1]));
                }
            return 0;
        }

        // Unsolicited reports: receiver connection notifications and device events (incl. replies G HUB asked for).
        void HandleReport(byte[] r)
        {
            if (r.Length < 7 || (r[0] != 0x10 && r[0] != 0x11)) return;
            byte dev = r[1], sub = r[2];

            if (receiver && sub == 0x41 && dev >= 1 && dev <= 6)
            {
                // [4] flags: bit 6 set = link NOT established; [5..6] = wireless PID (little endian)
                bool online = (r[4] & 0x40) == 0;
                ushort wpid = (ushort)((r[6] << 8) | r[5]);
                var s = GetSlot(dev);
                if (wpid != 0 && s.Inited && !s.Dev.Keys.Contains(NativeProvider.Key(wpid)))
                {
                    s.Inited = false; s.Dev.Inited = false; s.BatIdx = 0; s.Dev.Keys.Clear(); // a different device was paired into this slot
                }
                if (wpid != 0) s.Dev.Keys.Add(NativeProvider.Key(wpid));
                if (online)
                    Task.Run(async () => { await Task.Delay(400).ConfigureAwait(false); await TryInitSlot(dev, false).ConfigureAwait(false); });
                else if (s.Dev.State != "NOT_CONNECTED")
                {
                    s.Dev.State = "NOT_CONNECTED";
                    P.Emit(s.Dev);
                }
                return;
            }

            if (sub >= 0x80) return; // HID++ 1.0 errors / registers
            var slot = FindSlot(dev);
            if (slot == null || !slot.Inited) return;
            int func = r[3] >> 4, sw = r[3] & 0x0F;
            byte statusFunc = (byte)(slot.BatFeature == 0x1004 ? 1 : 0);

            // Battery event (sw 0, event 0) or a battery reply requested by anyone (e.g. G HUB): free update.
            if (sub == slot.BatIdx && slot.BatIdx != 0 && ((sw == 0 && func == 0) || (sw != 0 && func == statusFunc && r[0] == 0x11)))
            {
                ParseBattery(slot, r);
                slot.Dev.State = "ACTIVE";
                P.Emit(slot.Dev);
            }
            else if (sw == 0 && sub == slot.WdsIdx && slot.WdsIdx != 0)
            {
                // Wireless device status: the device (re)connected or woke up.
                Task.Run(() => TryInitSlot(dev, false));
            }
        }

        // ---------- transport ----------

        async void ReadLoop(HidStream s)
        {
            while (!disposed)
            {
                var r = await s.ReadAsync().ConfigureAwait(false);
                if (r == null) break;
                var m = waitMatch;
                var t = waitTcs;
                if (m != null && t != null && m(r)) { t.TrySetResult(r); continue; }
                try { HandleReport(r); } catch { }
            }
            if (!disposed) { Dead = true; P.EndpointDied(this); }
        }

        async Task<byte[]> Send(HidStream s, byte[] msg, Func<byte[], bool> match, int timeout)
        {
            if (s == null || disposed) return null;
            await reqLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var tcs = new TaskCompletionSource<byte[]>();
                waitMatch = match;
                waitTcs = tcs;
                if (!await s.WriteAsync(msg).ConfigureAwait(false)) return null;
                var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
                return done == tcs.Task ? tcs.Task.Result : null;
            }
            finally
            {
                waitMatch = null;
                waitTcs = null;
                reqLock.Release();
            }
        }

        Task<byte[]> Req20(byte dev, byte feat, byte func, byte[] p, int timeout = 1000)
        {
            var m = new byte[20];
            m[0] = 0x11; m[1] = dev; m[2] = feat; m[3] = (byte)((func << 4) | SW);
            if (p != null) Array.Copy(p, 0, m, 4, Math.Min(p.Length, 16));
            byte fs = m[3];
            return Send(lng, m, r => r.Length >= 6 && r[1] == dev &&
                ((r[0] == 0x11 && r[2] == feat && r[3] == fs) ||
                 (r[2] == 0xFF && r[3] == feat && r[4] == fs) ||
                 (r[2] == 0x8F && r[3] == feat && r[4] == fs)), timeout);
        }

        Task<byte[]> Req10(byte sub, byte reg, byte[] p, int timeout = 1000)
        {
            var s = sht ?? lng;
            var m = new byte[s == sht ? 7 : 20];
            m[0] = (byte)(s == sht ? 0x10 : 0x11); m[1] = 0xFF; m[2] = sub; m[3] = reg;
            if (p != null) Array.Copy(p, 0, m, 4, Math.Min(p.Length, m.Length - 4));
            return Send(s, m, r => r.Length >= 5 && r[1] == 0xFF &&
                ((r[2] == sub && r[3] == reg) || (r[2] == 0x8F && r[3] == sub && r[4] == reg)), timeout);
        }

        async Task<byte> GetFeature(byte dev, ushort feature)
        {
            var r = await Req20(dev, 0x00, 0, new byte[] { (byte)(feature >> 8), (byte)feature }).ConfigureAwait(false);
            return Ok20(r, 0x00) ? r[4] : (byte)0;
        }

        static bool Ok20(byte[] r, byte feat) { return r != null && r[2] == feat && r[0] == 0x11; }
        static bool Ok10(byte[] r, byte sub) { return r != null && r[2] == sub; }

        static string Ascii(byte[] b, int start, int count)
        {
            var sb = new StringBuilder();
            for (int i = start; i < start + count && i < b.Length && b[i] != 0; i++) sb.Append((char)b[i]);
            return sb.ToString().Trim();
        }

        // Receiver pairing "kind": 1 keyboard, 2 mouse, 3 numpad, 4 presenter, 8 trackball, 9 touchpad
        static string KindToType(int kind)
        {
            switch (kind) { case 1: case 3: return "KEYBOARD"; case 2: case 8: case 9: return "MOUSE"; default: return ""; }
        }

        // Feature 0x0005 device type: 0 keyboard, 1 remote, 2 numpad, 3 mouse, 4 trackpad, 5 trackball, 8 headset
        static string DeviceTypeToType(int t)
        {
            switch (t) { case 0: case 2: return "KEYBOARD"; case 3: case 4: case 5: return "MOUSE"; case 8: return "HEADSET"; default: return ""; }
        }

        public override void Dispose()
        {
            disposed = true;
            if (lng != null) lng.Dispose();
            if (sht != null) sht.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Centurion headsets (PRO X 2 LIGHTSPEED): 64-byte reports starting with 0x51 on usage page 0xFFA0.
    // Battery request/response layout from HeadsetControl (lib/devices/logitech_gpro_x2_lightspeed.hpp).
    // ------------------------------------------------------------------------------------------------
    sealed class CenturionEndpoint : Endpoint
    {
        static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(60);
        public static bool Supports(ushort pid) { return pid == 0x0AF7; }

        readonly HidInfo info;
        readonly Device dev;
        HidStream hs;
        bool disposed;
        DateTime lastQuery;
        volatile TaskCompletionSource<bool> waiting;
        readonly SemaphoreSlim busy = new SemaphoreSlim(1, 1);

        public CenturionEndpoint(NativeProvider p, HidInfo info) : base(p, info.Path)
        {
            this.info = info;
            string name = string.IsNullOrEmpty(info.Product) ? L.LogitechHeadset : info.Product;
            dev = new Device
            {
                Id = "centurion:" + NativeProvider.Hash(info.Path),
                Source = DeviceSource.Native,
                Name = name, ShortName = name, Type = "HEADSET", Conn = "WIRELESS", State = ""
            };
            dev.Keys.Add(NativeProvider.Key(info.Pid));
        }

        public override List<string> DeviceIds() { return new List<string> { dev.Id }; }

        public override async Task InitAsync()
        {
            hs = HidStream.Open(info);
            if (hs == null) { Dead = true; return; }
            ReadLoop();
            await Query().ConfigureAwait(false);
        }

        public override Task PollAsync()
        {
            if (P.IsCovered(dev.Id) || DateTime.Now - lastQuery < PollEvery) return Task.FromResult(0);
            return Query();
        }

        public override Task RefreshAsync(string deviceId) { return Query(); }

        async Task Query()
        {
            if (!await busy.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                lastQuery = DateTime.Now;
                var tcs = new TaskCompletionSource<bool>();
                waiting = tcs;
                var req = new byte[64];
                req[0] = 0x51; req[1] = 0x08; req[3] = 0x03; req[4] = 0x1A; req[6] = 0x03; req[8] = 0x04; req[9] = 0x0A;
                if (!await hs.WriteAsync(req).ConfigureAwait(false)) return;
                var done = await Task.WhenAny(tcs.Task, Task.Delay(1500)).ConfigureAwait(false);
                if (done != tcs.Task && dev.State != "NOT_CONNECTED")
                {
                    dev.State = "NOT_CONNECTED"; // no answer: headset off or out of range
                    P.Emit(dev);
                }
            }
            finally { waiting = null; busy.Release(); }
        }

        async void ReadLoop()
        {
            while (!disposed)
            {
                var r = await hs.ReadAsync().ConfigureAwait(false);
                if (r == null) break;
                try { Handle(r); } catch { }
            }
            if (!disposed) { Dead = true; P.EndpointDied(this); }
        }

        void Handle(byte[] r)
        {
            if (r.Length < 7 || r[0] != 0x51) return;
            if (r.Length >= 13 && r[1] == 0x0B && r[8] == 0x04 && r[10] <= 100)
            {
                // Battery: [10] = level %, [12] = 0x02 while charging. Also arrives when G HUB asks.
                dev.Percent = r[10];
                dev.Charging = r[12] == 0x02;
                dev.Full = dev.Charging && r[10] >= 100;
                dev.Critical = r[10] <= 5;
                dev.HasBatteryData = true;
                dev.State = "ACTIVE";
                P.Emit(dev);
                Signal();
            }
            else if (r[1] == 0x05)
            {
                // Power event: [6] = 0 -> headset turned off; otherwise it turned on, so ask for the battery.
                if (r[6] == 0x00)
                {
                    dev.State = "NOT_CONNECTED";
                    P.Emit(dev);
                    Signal();
                }
                else if (!P.IsCovered(dev.Id))
                    Task.Run(async () => { await Task.Delay(1500).ConfigureAwait(false); await Query().ConfigureAwait(false); });
            }
        }

        void Signal() { var w = waiting; if (w != null) w.TrySetResult(true); }

        public override void Dispose()
        {
            disposed = true;
            if (hs != null) hs.Dispose();
        }
    }
}
