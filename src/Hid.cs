using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace BatteryBar
{
    // One HID top-level collection (Windows exposes each collection as its own device path).
    sealed class HidInfo
    {
        public string Path;
        public ushort Vid, Pid, UsagePage, Usage;
        public int InLen, OutLen;
        public string Product;
        public string ContainerId; // groups the collections of one physical device

        public override string ToString()
        {
            return string.Format("{0:X4}:{1:X4} up={2:X4} u={3:X4} in={4} out={5} {6}", Vid, Pid, UsagePage, Usage, InLen, OutLen, Product);
        }
    }

    // Overlapped read/write stream over a HID collection. Disposing it cancels pending reads.
    sealed class HidStream : IDisposable
    {
        readonly SafeFileHandle handle;
        readonly FileStream fs;
        public readonly HidInfo Info;
        volatile bool disposed;

        HidStream(HidInfo info, SafeFileHandle h)
        {
            Info = info;
            handle = h;
            fs = new FileStream(h, FileAccess.ReadWrite, 1, true);
        }

        public static HidStream Open(HidInfo info)
        {
            var h = HidApi.CreateFile(info.Path, HidApi.GENERIC_READ | HidApi.GENERIC_WRITE, HidApi.FILE_SHARE_READ | HidApi.FILE_SHARE_WRITE,
                IntPtr.Zero, HidApi.OPEN_EXISTING, HidApi.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (h.IsInvalid) { h.Dispose(); return null; }
            try { return new HidStream(info, h); }
            catch { h.Dispose(); return null; }
        }

        public bool IsDisposed { get { return disposed; } }

        // Returns null when the device is gone or the stream was disposed.
        public async Task<byte[]> ReadAsync()
        {
            var buf = new byte[Math.Max(1, Info.InLen)];
            try
            {
                int n = await fs.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
                if (n <= 0) return null;
                if (n < buf.Length) Array.Resize(ref buf, n);
                return buf;
            }
            catch { return null; }
        }

        public async Task<bool> WriteAsync(byte[] report)
        {
            if (disposed) return false;
            var buf = report;
            if (Info.OutLen > 0 && report.Length != Info.OutLen)
            {
                buf = new byte[Info.OutLen];
                Array.Copy(report, buf, Math.Min(report.Length, buf.Length));
            }
            try { await fs.WriteAsync(buf, 0, buf.Length).ConfigureAwait(false); return true; }
            catch { return false; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { HidApi.CancelIoEx(handle, IntPtr.Zero); } catch { }
            try { fs.Dispose(); } catch { }
            try { handle.Dispose(); } catch { }
        }
    }

    static class HidApi
    {
        public static List<HidInfo> Enumerate(Func<ushort, ushort, bool> filter)
        {
            var list = new List<HidInfo>();
            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);
            IntPtr set = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1)) return list;
            try
            {
                var did = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref did); i++)
                {
                    var dev = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA)) };
                    string path = GetPath(set, ref did, ref dev);
                    if (path == null) continue;
                    var info = Query(path, filter);
                    if (info == null) continue;
                    info.ContainerId = GetContainerId(set, ref dev);
                    list.Add(info);
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return list;
        }

        static string GetPath(IntPtr set, ref SP_DEVICE_INTERFACE_DATA did, ref SP_DEVINFO_DATA dev)
        {
            int size;
            SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out size, IntPtr.Zero);
            if (size <= 0) return null;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                IntPtr devPtr = Marshal.AllocHGlobal(dev.cbSize);
                try
                {
                    Marshal.StructureToPtr(dev, devPtr, false);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref did, buf, size, out size, devPtr)) return null;
                    dev = (SP_DEVINFO_DATA)Marshal.PtrToStructure(devPtr, typeof(SP_DEVINFO_DATA));
                }
                finally { Marshal.FreeHGlobal(devPtr); }
                return Marshal.PtrToStringUni(buf + 4);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        static string GetContainerId(IntPtr set, ref SP_DEVINFO_DATA dev)
        {
            // Walk up to the parent USB/Bluetooth device's container so collections of one device group together.
            try
            {
                var key = DEVPKEY_Device_ContainerId;
                uint type; int req;
                var buf = new byte[16];
                if (SetupDiGetDevicePropertyW(set, ref dev, ref key, out type, buf, buf.Length, out req, 0))
                    return new Guid(buf).ToString();
            }
            catch { }
            return null;
        }

        static HidInfo Query(string path, Func<ushort, ushort, bool> filter)
        {
            using (var h = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(HIDD_ATTRIBUTES)) };
                if (!HidD_GetAttributes(h, ref attr)) return null;
                if (filter != null && !filter(attr.VendorID, attr.ProductID)) return null;
                IntPtr pd;
                if (!HidD_GetPreparsedData(h, out pd)) return null;
                HIDP_CAPS caps;
                try { if (HidP_GetCaps(pd, out caps) != HIDP_STATUS_SUCCESS) return null; }
                finally { HidD_FreePreparsedData(pd); }
                var sb = new StringBuilder(256);
                string product = HidD_GetProductString(h, sb, sb.Capacity * 2) ? sb.ToString() : "";
                return new HidInfo
                {
                    Path = path, Vid = attr.VendorID, Pid = attr.ProductID,
                    UsagePage = caps.UsagePage, Usage = caps.Usage,
                    InLen = caps.InputReportByteLength, OutLen = caps.OutputReportByteLength,
                    Product = product
                };
            }
        }

        // ---------- P/Invoke ----------
        public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;
        const int DIGCF_PRESENT = 2, DIGCF_DEVICEINTERFACE = 0x10;
        const int HIDP_STATUS_SUCCESS = 0x00110000;
        static DEVPROPKEY DEVPKEY_Device_ContainerId = new DEVPROPKEY { fmtid = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), pid = 2 };

        [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID, ProductID, VersionNumber; }
        [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY { public Guid fmtid; public uint pid; }
        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
                NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll")] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr pd);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr pd);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pd, out HIDP_CAPS caps);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetProductString(SafeFileHandle h, StringBuilder sb, int len);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, string enumerator, IntPtr parent, int flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int index, ref SP_DEVICE_INTERFACE_DATA did);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA did, IntPtr detail, int size, out int required, IntPtr devInfo);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA dev, ref DEVPROPKEY key, out uint type, byte[] buf, int size, out int required, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll")] public static extern bool CancelIoEx(SafeFileHandle h, IntPtr overlapped);
    }
}
