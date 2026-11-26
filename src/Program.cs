using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace BatteryBar
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // BatteryBar.exe --preview out.png  -> renders the panel and icons to an image and exits (for testing).
            string preview = null;
            bool nativeOnly = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--preview" && i + 1 < args.Length) preview = Path.GetFullPath(args[++i]);
                else if (args[i] == "--native-only") nativeOnly = true; // ignore G HUB (testing the direct readers)
                else if (args[i] == "--theme" && i + 1 < args.Length) Theme.ForceLight = args[++i] == "light";
                else if (args[i] == "--lang" && i + 1 < args.Length) L.Es = args[++i].StartsWith("es", StringComparison.OrdinalIgnoreCase);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Log(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log(e.ExceptionObject as Exception);

            if (preview != null) { Application.Run(new TrayApp(preview, nativeOnly)); return; }

            bool created;
            using (var mutex = new Mutex(true, @"Local\BatteryBar.TrayApp", out created))
            {
                if (!created) return; // another instance is already running
                Application.Run(new TrayApp(null, nativeOnly));
            }
        }

        static void Log(Exception ex)
        {
            if (ex == null) return;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BatteryBar");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "error.log"), DateTime.Now.ToString("s") + " " + ex + Environment.NewLine);
            }
            catch { }
        }
    }
}
