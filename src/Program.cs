using System.IO;

namespace WindowsSessions;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == BrowserWire.ExtensionOrigin)
        {
            BrowserWire.RunHost(args).GetAwaiter().GetResult();
            return;
        }

        using var instance = new Mutex(false, @"Local\WindowsSessions");
        try
        {
            if (!instance.WaitOne(0))
            {
                MessageBox.Show("Windows Sessions is already running in the system tray.", "Windows Sessions");
                return;
            }
        }
        catch (AbandonedMutexException)
        {
            // Retain ownership so operation recovery can proceed.
        }

        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var store = new SessionStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Windows Sessions"));
            using var browser = new BrowserBridge();
            Application.Run(new SessionsForm(new SessionManager(store, browser)));
        }
        finally { instance.ReleaseMutex(); }
    }
}
