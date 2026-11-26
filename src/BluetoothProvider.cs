using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace BatteryBar
{
    // Battery of any Bluetooth device, as already known by Windows (the same value shown in
    // Settings > Bluetooth & devices). Windows stores it as a device property on the Bluetooth
    // device nodes (classic hands-free / LE battery service). Works for any brand; read-only polling.
    sealed class BluetoothProvider
    {
        public event Action<Device> Changed;
        public event Action<string> Removed;

        static readonly DEVPROPKEY BatteryKey = new DEVPROPKEY { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
        static readonly DEVPROPKEY FriendlyNameKey = new DEVPROPKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
        static readonly DEVPROPKEY DeviceDescKey = new DEVPROPKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 2 };
        static readonly DEVPROPKEY ClassOfDeviceKey = new DEVPROPKEY { fmtid = new Guid("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A"), pid = 10 };
        static readonly DEVPROPKEY ContainerKey = new DEVPROPKEY { fmtid = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), pid = 2 };

        readonly Dictionary<string, Device> known = new Dictionary<string, Device>();
        readonly object gate = new object();
        Timer timer;

        public void Start() { timer = new Timer(_ => Scan(), null, 0, 60000); }
        public void Stop() { if (timer != null) timer.Dispose(); }
        public void Rescan() { Task.Run(() => Scan()); }

        void Scan()
        {
            Dictionary<string, Device> found;
            try { found = Enumerate(); } catch { return; }
            var changed = new List<Device>();
            var removed = new List<string>();
            lock (gate)
            {
                foreach (var d in found.Values)
                {
                    Device old;
                    if (!known.TryGetValue(d.Id, out old) || old.Percent != d.Percent || old.Name != d.Name) changed.Add(d);
                    known[d.Id] = d;
                }
                foreach (var id in known.Keys.Where(k => !found.ContainsKey(k)).ToList()) { known.Remove(id); removed.Add(id); }
            }
            var c = Changed; if (c != null) foreach (var d in changed) c(d.Clone());
            var r = Removed; if (r != null) foreach (var id in removed) r(id);
        }

        static Dictionary<string, Device> Enumerate()
        {
            var result = new Dictionary<string, Device>();
            IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
            if (set == new IntPtr(-1)) return result;
            try
            {
                var dev = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA)) };
                var sb = new System.Text.StringBuilder(512);
                for (int i = 0; SetupDiEnumDeviceInfo(set, i, ref dev); i++)
                {
                    int req;
                    if (!SetupDiGetDeviceInstanceId(set, ref dev, sb, sb.Capacity, out req)) continue;
                    string inst = sb.ToString().ToUpperInvariant();
                    if (!(inst.StartsWith(@"BTHENUM\") || inst.StartsWith(@"BTHLE\") || inst.StartsWith(@"BTHLEDEVICE\"))) continue;
                    byte[] bat = GetProp(set, ref dev, BatteryKey);
                    if (bat == null || bat.Length < 1 || bat[0] > 100) continue;
                    byte[] cont = GetProp(set, ref dev, ContainerKey);
                    string container = cont != null && cont.Length == 16 ? new Guid(cont).ToString() : inst;
                    string name = GetString(set, ref dev, FriendlyNameKey) ?? GetString(set, ref dev, DeviceDescKey) ?? L.BluetoothDevice;
                    string id = "bt:" + container;
                    Device d;
                    if (!result.TryGetValue(id, out d))
                    {
                        d = new Device { Id = id, Source = DeviceSource.Bluetooth, Name = name, ShortName = name, Conn = "BLUETOOTH", State = "ACTIVE", Type = "" };
                        d.Keys.Add("BT:" + name.Trim().ToUpperInvariant());
                        result[id] = d;
                    }
                    if (d.Type == "") d.Type = DetectType(set, ref dev, inst, name);
                    d.Percent = Math.Max(d.Percent, bat[0]);
                    d.HasBatteryData = true;
                    d.Critical = d.Percent <= 5;
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return result;
        }

        // Bluetooth Class of Device (major/minor class), then audio service UUIDs, then the name.
        static string DetectType(IntPtr set, ref SP_DEVINFO_DATA dev, string inst, string name)
        {
            var cod = GetProp(set, ref dev, ClassOfDeviceKey);
            if (cod != null && cod.Length >= 4)
            {
                uint c = BitConverter.ToUInt32(cod, 0);
                uint major = (c >> 8) & 0x1F, minor = (c >> 6) & 0x3;
                if (major == 0x04) return "HEADSET";                 // audio / video
                if (major == 0x05) return minor == 2 ? "MOUSE" : "KEYBOARD"; // peripheral: 1 keyboard, 2 pointing, 3 combo
            }
            if (inst.Contains("0000111E") || inst.Contains("0000110B") || inst.Contains("0000111F")) return "HEADSET";
            string n = name.ToLowerInvariant();
            foreach (var w in new[] { "headset", "headphone", "earbud", "buds", "airpods", "auricular", "wh-", "wf-" }) if (n.Contains(w)) return "HEADSET";
            foreach (var w in new[] { "mouse", "mx master", "mx anywhere", "trackball", "ratón" }) if (n.Contains(w)) return "MOUSE";
            foreach (var w in new[] { "keyboard", "keys", "teclado" }) if (n.Contains(w)) return "KEYBOARD";
            return "";
        }

        static byte[] GetProp(IntPtr set, ref SP_DEVINFO_DATA dev, DEVPROPKEY key)
        {
            uint type; int req;
            var k = key;
            SetupDiGetDevicePropertyW(set, ref dev, ref k, out type, null, 0, out req, 0);
            if (req <= 0) return null;
            var buf = new byte[req];
            return SetupDiGetDevicePropertyW(set, ref dev, ref k, out type, buf, buf.Length, out req, 0) ? buf : null;
        }

        static string GetString(IntPtr set, ref SP_DEVINFO_DATA dev, DEVPROPKEY key)
        {
            var b = GetProp(set, ref dev, key);
            if (b == null || b.Length < 2) return null;
            string s = System.Text.Encoding.Unicode.GetString(b).TrimEnd('\0').Trim();
            return s.Length == 0 ? null : s;
        }

        const int DIGCF_PRESENT = 2, DIGCF_ALLCLASSES = 4;
        [StructLayout(LayoutKind.Sequential)] struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY { public Guid fmtid; public uint pid; }
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(IntPtr g, string enumerator, IntPtr parent, int flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInfo(IntPtr set, int index, ref SP_DEVINFO_DATA dev);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA dev, System.Text.StringBuilder id, int size, out int required);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA dev, ref DEVPROPKEY key, out uint type, byte[] buf, int size, out int required, int flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    }
}
