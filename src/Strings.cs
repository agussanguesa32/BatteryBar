using System;
using System.Globalization;

namespace BatteryBar
{
    // UI text in English (default) and Spanish. Spanish is used when the Windows display language
    // is any Spanish variant (es-ES, es-AR, es-MX, ...).
    static class L
    {
        public static bool Es = IsSpanish(); // can be forced with --lang es|en (Program.Main)

        static bool IsSpanish()
        {
            try { return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es"; }
            catch { return false; }
        }

        static string T(string en, string es) { return Es ? es : en; }

        // Panel
        public static string Title { get { return T("Battery", "Batería"); } }
        public static string SourceGHub { get { return "G HUB"; } }
        public static string SourceDirect { get { return T("Direct reading", "Lectura directa"); } }
        public static string NoGHub { get { return T("G HUB not connected", "Sin conexión con G HUB"); } }
        public static string NoDevices { get { return T("No battery-powered devices found", "No se encontraron dispositivos con batería"); } }

        // Device status
        public static string Connecting { get { return T("Connecting…", "Conectando…"); } }
        public static string OffLastReading { get { return T("Off · last reading", "Apagado · última lectura"); } }
        public static string OffOrOutOfRange { get { return T("Off or out of range", "Apagado o fuera de alcance"); } }
        public static string FullyCharged { get { return T("Fully charged", "Carga completa"); } }
        public static string ChargingCable { get { return T("Charging via cable", "Cargando por cable"); } }
        public static string Charging { get { return T("Charging", "Cargando"); } }
        public static string ConnectedCable { get { return T("Connected via cable", "Conectado por cable"); } }
        public static string ConnectedBluetooth { get { return T("Connected via Bluetooth", "Conectado por Bluetooth"); } }
        public static string Connected { get { return T("Connected", "Conectado"); } }
        public static string HoursLeft(double h) { return T("≈ {0} h left", "≈ {0} h restantes").Replace("{0}", Math.Round(h).ToString("0")); }
        public static string MinutesLeft(double m) { return T("≈ {0} min left", "≈ {0} min restantes").Replace("{0}", Math.Max(1, Math.Round(m)).ToString("0")); }
        public static string HoursShort(double h) { return "≈ " + Math.Round(h).ToString("0") + " h"; }
        public static string MinutesShort(double m) { return "≈ " + Math.Max(1, Math.Round(m)).ToString("0") + " min"; }

        // Tray tooltips (fallback mode)
        public static string TipNoGHub { get { return T("G HUB not responding", "G HUB no responde"); } }
        public static string TipConnecting { get { return T("connecting…", "conectando…"); } }
        public static string TipOff { get { return T("off", "apagado"); } }
        public static string TipLast { get { return T("last", "últ."); } }
        public static string TipFull { get { return T("full", "completa"); } }
        public static string TipCharging { get { return T("charging", "cargando"); } }
        public static string TipWaiting { get { return T("Battery · waiting for G HUB…", "Batería · esperando a G HUB…"); } }
        public static string TipNoDevices { get { return T("Battery · no wireless devices", "Batería · sin dispositivos inalámbricos"); } }

        // Menu
        public static string MenuOpenPanel { get { return T("Open panel", "Abrir panel"); } }
        public static string MenuDevices { get { return T("Devices", "Dispositivos"); } }
        public static string MenuNoDevices { get { return T("No devices", "No hay dispositivos"); } }
        public static string MenuDevicesHint { get { return T("Check the ones to show on the taskbar", "Tildá los que querés ver en la barra"); } }
        public static string MenuStartup { get { return T("Start with Windows", "Iniciar con Windows"); } }
        public static string MenuOpenGHub { get { return T("Open G HUB", "Abrir G HUB"); } }
        public static string MenuExit { get { return T("Exit", "Salir"); } }

        // Fallback device names
        public static string LogitechDevice { get { return T("Logitech device", "Dispositivo Logitech"); } }
        public static string LogitechHeadset { get { return T("Logitech headset", "Auriculares Logitech"); } }
        public static string BluetoothDevice { get { return T("Bluetooth device", "Dispositivo Bluetooth"); } }
    }
}
