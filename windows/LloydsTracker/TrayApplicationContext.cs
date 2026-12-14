using System.Windows.Forms;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace LloydsTracker;

/// <summary>Owns the tray icon, the engine, and the app's windows — the WinForms
/// equivalent of the SwiftUI App scene (MenuBarExtra + Window + Settings).</summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly TrackerEngine _engine;
    private readonly NotifyIcon _tray;
    private readonly MenuBarPopover _popover;
    private SummaryForm? _summary;
    private readonly SummaryDay _summaryDay = new();
    private SettingsForm? _settings;

    private long _lastHidden;

    /// <summary>Seconds after a launch at login when the tray icon is added again — see
    /// <see cref="ReAddTrayIconAtLogin"/>.</summary>
    private static readonly int[] TrayReAddAfter = { 5, 15, 30, 60, 120 };

    /// <param name="atLogin">Started from the Run key (<c>--autostart</c>).</param>
    public TrayApplicationContext(bool atLogin = false)
    {
        _engine = new TrackerEngine();

        _tray = new NotifyIcon
        {
            Icon = TrayIconFactory.For(_engine.State),
            Text = "Lloyds Tracker",
            Visible = true,
        };
        _tray.MouseClick += OnTrayClick;
        _tray.ContextMenuStrip = BuildTrayMenu();

        _popover = new MenuBarPopover(_engine, OpenSummary, OpenSettings, Quit);
        _popover.VisibleChanged += (_, _) => { if (!_popover.Visible) _lastHidden = Environment.TickCount64; };

        _engine.OpenSummary = day => OpenSummary(day);
        _engine.QuitApp = Quit;
        _engine.Changed += UpdateTray;

        UpdateTray();
        if (atLogin) ReAddTrayIconAtLogin();
    }

    /// <summary>Right after login Explorer may still be busy and quietly refuse the icon
    /// (Shell_NotifyIcon NIM_ADD times out). NotifyIcon ignores that result and from then on
    /// only modifies an icon that doesn't exist — the app runs, but there's nothing in the tray
    /// until Explorer restarts. So during the first two minutes after a login the icon is
    /// removed and added again a few times (same icon, same spot — only a blink if it was
    /// already there).</summary>
    private void ReAddTrayIconAtLogin()
    {
        int step = 0;
        var timer = new WinFormsTimer { Interval = TrayReAddAfter[0] * 1000 };
        timer.Tick += (_, _) =>
        {
            // Not while the popover or the right-click menu is open — they hang off the icon.
            if (!_popover.Visible && _tray.ContextMenuStrip is not { Visible: true })
            {
                _tray.Visible = false;
                _tray.Visible = true;
            }
            if (++step >= TrayReAddAfter.Length)
            {
                timer.Stop();
                timer.Dispose();
                return;
            }
            timer.Interval = (TrayReAddAfter[step] - TrayReAddAfter[step - 1]) * 1000;
        };
        timer.Start();
    }

    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip { RenderMode = ToolStripRenderMode.System };
        menu.Items.Add("Pregled dana", null, (_, _) => OpenSummary());
        menu.Items.Add("Postavke…", null, (_, _) => OpenSettings());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Izlaz", null, (_, _) => Quit());
        return menu;
    }

    private void OnTrayClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        // If the popover was just hidden by the click's deactivation, treat this as a close.
        if (Environment.TickCount64 - _lastHidden < 250) return;
        _popover.Toggle();
    }

    private void UpdateTray()
    {
        _tray.Icon = TrayIconFactory.For(_engine.State);
        _tray.Text = $"Lloyds Tracker — {_engine.StatusText}";
    }

    /// <summary><paramref name="day"/> — the day to show (the end of the day opens it on the day
    /// just closed, also when the window is already open). From the menu a past day the user
    /// picked stays only if they left the window less than <see cref="SummaryDay.KeepFor"/> ago.</summary>
    private void OpenSummary(DateTime? day = null)
    {
        // Prije Activate — fokus briše vrijeme odlaska.
        if (day is DateTime d) _summaryDay.Show(d, DateTime.Now);
        else _summaryDay.Reopen(DateTime.Now);
        if (_summary is { IsDisposed: false })
        {
            _summary.RefreshData();
            _summary.WindowState = FormWindowState.Normal;
            _summary.Activate();
            return;
        }
        _summary = new SummaryForm(_engine, _summaryDay);
        _summary.FormClosed += (_, _) => _summary = null;
        _summary.Show();
        _summary.Activate();
    }

    private void OpenSettings()
    {
        if (_settings is { IsDisposed: false })
        {
            _settings.WindowState = FormWindowState.Normal;
            _settings.Activate();
            return;
        }
        _settings = new SettingsForm(_engine);
        _settings.FormClosed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    private void Quit()
    {
        _tray.Visible = false;
        _tray.Dispose();
        _engine.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _popover.Dispose();
            _engine.Dispose();
        }
        base.Dispose(disposing);
    }
}
