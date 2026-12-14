using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LloydsTracker;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Single instance — a second launch just exits (the tray icon is already there).
        // Started by an update (Updater), the new version waits for the old one to exit.
        using var mutex = new Mutex(initiallyOwned: true, "LloydsTracker.SingleInstance.Mutex", out bool isNew);
        if (!isNew && args.Contains(Updater.AfterUpdateArg, StringComparer.OrdinalIgnoreCase))
        {
            try { isNew = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { isNew = true; } // the old one exited without releasing it
        }
        if (!isNew) return;
        Updater.CleanUpOldVersion();

        // System-DPI aware: render at the primary monitor's scale factor so the UI stays
        // crisp on high-DPI displays. The forms lay out in fixed 96-DPI pixels and scale
        // every dimension and font from Brand.Dpi, captured here before any window is
        // created (SetHighDpiMode must run first). See app.manifest.
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Brand.Dpi = Math.Max(96, (int)GetDpiForSystem());

        // EnableVisualStyles + text-rendering defaults.
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // No main window / no taskbar entry — a tray-only app (like macOS LSUIElement).
        bool atLogin = args.Contains(LaunchAtLogin.AutostartArg, StringComparer.OrdinalIgnoreCase);
        Application.Run(new TrayApplicationContext(atLogin));

        GC.KeepAlive(mutex);
    }

    // System DPI (96 = 100%). Available on Windows 10 1607+, which the manifest targets.
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
