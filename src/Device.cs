using System;
using System.Collections.Generic;
using System.Linq;

namespace BatteryBar
{
    enum DeviceSource { GHub, Native, Bluetooth }

    sealed class Device
    {
        public string Id;
        public DeviceSource Source = DeviceSource.GHub;
        // Hardware identities used to recognise the same physical device across sources,
        // e.g. "046D:40BD" (Logitech product IDs) or "BT:<NAME>".
        public HashSet<string> Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Stable identity used to remember hidden devices, whichever source currently shows it.
        public string StableKey { get { return Keys.Count > 0 ? Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).First() : Id; } }

        public Device Clone()
        {
            var d = (Device)MemberwiseClone();
            d.Keys = new HashSet<string>(Keys, StringComparer.OrdinalIgnoreCase);
            return d;
        }
        public string Name = "";        // extendedDisplayName, e.g. "PRO X2 SUPERSTRIKE Wireless Mouse"
        public string ShortName = "";   // displayName, e.g. "PRO X2 SUPERSTRIKE"
        public string Type = "";        // MOUSE, HEADSET, KEYBOARD...
        public string State = "";       // ACTIVE, NOT_CONNECTED, BLOCKED, INITIALIZING, LOADING_RESOURCES, PENDING...
        public string Conn = "";        // displayConnectionType: LIGHTSPEED, USB, BLUETOOTH
        public bool HasBatteryData;
        public int Percent = -1;
        public bool Charging, Full, Critical;
        public double Mileage = -1;     // hours left, as estimated by G HUB
        public bool Inited = true;      // false while only the receiver's short name is known

        public bool IsActive { get { return State == "ACTIVE"; } }
        public bool IsConnecting { get { return State == "INITIALIZING" || State == "LOADING_RESOURCES" || State == "PENDING"; } }
        public bool IsWired { get { return Conn == "USB"; } }

        public int Rank
        {
            get
            {
                switch (Type) { case "MOUSE": return 0; case "KEYBOARD": return 1; case "HEADSET": return 2; default: return 3; }
            }
        }

        public string Glyph
        {
            get
            {
                switch (Type)
                {
                    case "MOUSE": return "";
                    case "HEADSET": return "";
                    case "KEYBOARD": return "";
                    default: return "";
                }
            }
        }

        public string StatusText(bool ghub)
        {
            if (!ghub) return L.NoGHub;
            if (IsConnecting) return L.Connecting;
            if (!IsActive) return HasBatteryData ? L.OffLastReading : L.OffOrOutOfRange;
            if (Charging && Full) return L.FullyCharged;
            if (Charging) return IsWired ? L.ChargingCable : L.Charging;
            string s = IsWired ? L.ConnectedCable : Conn == "BLUETOOTH" ? L.ConnectedBluetooth : L.Connected;
            if (Mileage > 0) s += " · " + FormatMileage(Mileage);
            return s;
        }

        public static string FormatMileage(double h)
        {
            if (h >= 1) return L.HoursLeft(h);
            return L.MinutesLeft(h * 60);
        }

        public string Tooltip(bool ghub)
        {
            string n = string.IsNullOrEmpty(ShortName) ? Name : ShortName;
            string t;
            if (!ghub) t = n + " · " + L.TipNoGHub;
            else if (IsConnecting) t = n + " · " + L.TipConnecting;
            else if (!IsActive) t = n + " · " + L.TipOff + (HasBatteryData ? " (" + L.TipLast + " " + Percent + "%)" : "");
            else if (!HasBatteryData) t = n;
            else
            {
                t = n + " · " + Percent + "%";
                if (Charging) t += " · " + (Full ? L.TipFull : L.TipCharging);
                else if (Mileage > 0) t += " · " + (Mileage >= 1 ? L.HoursShort(Mileage) : L.MinutesShort(Mileage * 60));
            }
            return t.Length > 63 ? t.Substring(0, 62) + "…" : t;
        }
    }
}
