using System;
using System.Windows.Forms;

namespace BatteryBar
{
    // Hidden top-level window that receives WM_DEVICECHANGE broadcasts (USB / Bluetooth plug and unplug).
    sealed class DeviceWatcher : NativeWindow, IDisposable
    {
        public event Action DevicesChanged;

        public DeviceWatcher() { CreateHandle(new CreateParams { Caption = "BatteryBar.DeviceWatcher" }); }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0219) { var h = DevicesChanged; if (h != null) h(); } // WM_DEVICECHANGE
            base.WndProc(ref m);
        }

        public void Dispose() { if (Handle != IntPtr.Zero) DestroyHandle(); }
    }
}
