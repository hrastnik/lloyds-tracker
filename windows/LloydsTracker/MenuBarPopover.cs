using System.Drawing;
using System.Windows.Forms;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace LloydsTracker;

/// <summary>The popover shown from the tray icon — mirrors the SwiftUI MenuBarView
/// (header, status + controls, today's entries, footer).</summary>
internal sealed class MenuBarPopover : Form
{
    // Scaled from the 96-DPI design (Brand.Dpi is set at startup). Everything below derives
    // from Width_ or a Brand.S(...) literal, so the whole popover scales crisply.
    private readonly int Width_ = Brand.S(340);
    private const int MaxVisibleEntries = 8;

    private readonly TrackerEngine _engine;
    /// <summary>null = ručno otvaranje (prošli dan ostaje ako se korisnik brzo vrati), inače taj dan.</summary>
    private readonly Action<DateTime?> _openSummary;
    private readonly Action _openSettings;
    private readonly Action _quit;

    private readonly WinFormsTimer _tick = new() { Interval = 1000 };
    /// <summary>Tooltip za gumbe (macOS `.help(…)`).</summary>
    private readonly ToolTip _tips = new();
    private Label? _countdown;
    private bool _suppressHide;
    /// <summary>One pause menu for the popover's lifetime — a new ContextMenuStrip per rebuild
    /// would be a new window every time, never disposed.</summary>
    private ContextMenuStrip? _pauseMenu;

    public MenuBarPopover(TrackerEngine engine, Action<DateTime?> openSummary, Action openSettings, Action quit)
    {
        _engine = engine;
        _openSummary = openSummary;
        _openSettings = openSettings;
        _quit = quit;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Palette.Black;
        Width = Width_;

        _tick.Tick += (_, _) => UpdateCountdown();
        _engine.Changed += OnEngineChanged;
    }

    private void OnEngineChanged()
    {
        if (!Visible) return;
        // The popover sits on the taskbar, so a height change (e.g. the new-version banner
        // appearing) keeps the bottom edge in place and grows upwards.
        int bottom = Bottom;
        RebuildContent();
        Top = bottom - Height;
    }

    public void Toggle()
    {
        if (Visible) HidePopover();
        else ShowPopover();
    }

    public void ShowPopover()
    {
        RebuildContent();
        var wa = Screen.PrimaryScreen!.WorkingArea;
        Location = new Point(wa.Right - Width - Brand.S(8), wa.Bottom - Height - Brand.S(8));
        Show();
        Activate();
        _tick.Start();
    }

    public void HidePopover()
    {
        _tick.Stop();
        Hide();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!_suppressHide) HidePopover();
    }

    // MARK: - Content

    private void RebuildContent()
    {
        SuspendLayout();
        // ToolTip keeps every control it has a tip for (even disposed ones) until it's removed.
        _tips.RemoveAll();
        foreach (Control c in Controls.Cast<Control>().ToList()) c.Dispose();
        Controls.Clear();
        _countdown = null;

        int y = 0;
        y = BuildHeader(y);
        if (_engine.AvailableUpdate is { } update)
            y = BuildUpdateBanner(update, y);
        y = Divider(y);
        y = BuildStatus(y);
        y = Divider(y);
        y = BuildEntries(y);
        y = Divider(y);
        y = BuildFooter(y);

        ClientSize = new Size(Width_, y);
        ResumeLayout(true);
    }

    private int Divider(int y)
    {
        var d = new Panel { BackColor = Palette.White.OverBlack(0.1), Location = new Point(0, y), Size = new Size(Width_, Brand.S(1)) };
        Controls.Add(d);
        return y + Brand.S(1);
    }

    private int BuildHeader(int y)
    {
        int top = y + Brand.S(12);
        var square = new Panel { BackColor = Palette.Yellow, Size = new Size(Brand.S(18), Brand.S(18)), Location = new Point(Brand.S(16), top) };
        Controls.Add(square);

        var lloyds = new TrackedLabel { Text = "LLOYDS", Font = Brand.Ui(10.5f, FontStyle.Bold), ForeColor = Palette.White, Tracking = 2f, BackColor = Palette.Black };
        lloyds.Location = new Point(square.Right + Brand.S(8), top + (Brand.S(18) - lloyds.Height) / 2);
        Controls.Add(lloyds);

        var tracker = new TrackedLabel { Text = "TRACKER", Font = Brand.Ui(10.5f), ForeColor = Palette.Gray, Tracking = 2f, BackColor = Palette.Black };
        tracker.Location = new Point(lloyds.Right + Brand.S(6), top + (Brand.S(18) - tracker.Height) / 2);
        Controls.Add(tracker);

        var day = new Label { AutoSize = true, Text = Fmt.DayTitle(DateTime.Now), Font = Brand.Ui(8f), ForeColor = Palette.Gray.OverBlack(0.7), BackColor = Palette.Black };
        Brand.FitDayTitle(day, Width_ - Brand.S(16) - tracker.Right - Brand.S(12));
        day.Location = new Point(Width_ - Brand.S(16) - day.PreferredWidth, top + (Brand.S(18) - day.Height) / 2);
        day.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        Controls.Add(day);

        return top + Brand.S(18) + Brand.S(12);
    }

    /// <summary>New-version notice — "Ažuriraj" downloads and installs the new version (the
    /// popover stays open, so the progress shows); after a failure it leads to the manual
    /// download.</summary>
    private int BuildUpdateBanner(AvailableUpdate update, int y)
    {
        var state = _engine.UpdateInstall;
        var banner = new Panel { BackColor = Palette.Yellow, Location = new Point(0, y), Width = Width_, Cursor = Cursors.Hand };

        // The arrow stands in for the macOS arrow.down.circle.fill symbol.
        string titleText = state.IsFailed ? "⚠  Ažuriranje nije uspjelo" : $"↓  Nova verzija {update.Version}";
        var title = new Label { AutoSize = true, Text = titleText, Font = Brand.Ui(9f, FontStyle.Bold), ForeColor = Palette.Black, BackColor = Palette.Yellow, Cursor = Cursors.Hand };
        var download = new Label { AutoSize = true, Text = state.ButtonLabel, Font = Brand.Ui(8.5f, FontStyle.Bold), ForeColor = Palette.Black, BackColor = Palette.Yellow, Cursor = Cursors.Hand };

        int height = Math.Max(title.PreferredHeight, download.PreferredHeight) + Brand.S(16);
        banner.Height = height;
        title.Location = new Point(Brand.S(16), (height - title.PreferredHeight) / 2);
        download.Location = new Point(Width_ - Brand.S(16) - download.PreferredWidth, (height - download.PreferredHeight) / 2);
        banner.Controls.Add(title);
        banner.Controls.Add(download);

        // The whole strip is one button, like on macOS.
        void Open(object? sender, EventArgs e)
        {
            if (_engine.UpdateInstall.IsFailed) HidePopover();
            _engine.InstallUpdate();
        }
        banner.Click += Open;
        title.Click += Open;
        download.Click += Open;

        Controls.Add(banner);
        return y + height;
    }

    private int BuildStatus(int y)
    {
        int top = y + Brand.S(12);

        var dot = new Dot { Color = StatusColor(), BackColor = Palette.Black, Size = new Size(Brand.S(8), Brand.S(8)), Location = new Point(Brand.S(16), top + Brand.S(3)) };
        Controls.Add(dot);

        var status = new Label { AutoSize = true, Text = _engine.StatusText, Font = Brand.Ui(9.5f, FontStyle.Bold), ForeColor = Palette.White, BackColor = Palette.Black };
        status.Location = new Point(dot.Right + Brand.S(8), top);
        Controls.Add(status);

        // While waiting for the return the boundary has already passed — without CanPromptNow
        // this would read "prompt za 00:00", but the prompt only comes once you're back.
        if (_engine.CanPromptNow && _engine.NextPromptAt != null)
        {
            _countdown = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleRight, Font = Brand.Mono(8.5f), ForeColor = Palette.Yellow, BackColor = Palette.Black, Width = Brand.S(120), Height = status.Height };
            _countdown.Location = new Point(Width_ - Brand.S(16) - _countdown.Width, top);
            _countdown.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Controls.Add(_countdown);
            UpdateCountdown();
        }

        int rowY = top + status.Height + Brand.S(6);

        if (_engine.AutoStopText is string autoStop)
        {
            var info = new Label { AutoSize = true, Text = autoStop, Font = Brand.Ui(8f), ForeColor = Palette.Gray.OverBlack(0.7), BackColor = Palette.Black, Location = new Point(Brand.S(16), rowY) };
            Controls.Add(info);
            rowY += info.Height + Brand.S(2);
        }
        rowY += Brand.S(4);

        // "Zapiši sada" — prompt na zahtjev, iznad Pauziraj / Završi dan.
        if (_engine.CanPromptNow)
        {
            var now = new FlatButton
            {
                Text = "✎  Zapiši sada", TextColor = Palette.Yellow, Fill = Palette.Yellow.With(0.12),
                BorderColor = Palette.Yellow.With(0.5), BorderWidth = 1, CornerRadius = 8,
                Font = Brand.Ui(9.5f, FontStyle.Bold), BackColor = Palette.Black,
                Size = new Size(Width_ - Brand.S(32), Brand.S(30)), Location = new Point(Brand.S(16), rowY),
            };
            _tips.SetToolTip(now, "Zapiši period do sada i (ako želiš) reci čime nastavljaš");
            // Popover se ne zatvara sam kad se klikne gumb — bez ovoga bi prompt iskočio
            // ispod njega.
            now.Click += (_, _) => { HidePopover(); _engine.ManualPrompt(); };
            Controls.Add(now);
            rowY += Brand.S(30) + Brand.S(8);
        }

        if (_engine.AwaitingFinalAnswer)
        {
            // Dan je zatvoren, a zadnji prompt čeka odgovor — pauza/stop tu nemaju smisla,
            // pa nudimo samo povratak na taj prompt.
            var final = new FlatButton
            {
                Text = "✎  Otvori zadnji zapis", TextColor = Palette.Yellow, Fill = Palette.Yellow.With(0.12),
                BorderColor = Palette.Yellow.With(0.5), BorderWidth = 1, CornerRadius = 8,
                Font = Brand.Ui(9.5f, FontStyle.Bold), BackColor = Palette.Black,
                Size = new Size(Width_ - Brand.S(32), Brand.S(30)), Location = new Point(Brand.S(16), rowY),
            };
            _tips.SetToolTip(final, "Dan je završen — zapiši zadnji period da se dan zatvori");
            final.Click += (_, _) => { HidePopover(); _engine.FocusFinalPrompt(); };
            Controls.Add(final);
            rowY += Brand.S(30);
        }
        else if (_engine.IsTracking)
        {
            if (_engine.PauseUntil == null)
            {
                var pause = new FlatButton
                {
                    Text = "Pauziraj", TextColor = Palette.Gray, Align = ContentAlignment.MiddleLeft,
                    Font = Brand.Ui(9.5f, FontStyle.Bold), BackColor = Palette.Black, Size = new Size(Brand.S(90), Brand.S(26)),
                    Location = new Point(Brand.S(16), rowY),
                };
                var menu = _pauseMenu ??= BuildPauseMenu();
                pause.Click += (_, _) => { _suppressHide = true; menu.Show(pause, new Point(0, pause.Height)); };
                Controls.Add(pause);
            }
            else
            {
                var resume = Pill("Nastavi", Palette.Yellow, new Point(Brand.S(16), rowY));
                resume.Click += (_, _) => _engine.Resume();
                Controls.Add(resume);
            }

            var stop = Pill("Završi dan", Palette.StopRed, Point.Empty);
            stop.Location = new Point(Width_ - Brand.S(16) - stop.Width, rowY);
            stop.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            stop.Click += (_, _) => { HidePopover(); _engine.Stop(); };
            Controls.Add(stop);

            rowY += Brand.S(26);
        }
        else
        {
            // "Ne prikazuj danas" from the reminder — visible until Start or the end of the day.
            // "Poništi" brings today's reminders back, but doesn't show the pop-up right away.
            if (_engine.IsStartReminderMutedToday)
            {
                var muted = new Label { AutoSize = true, Text = "Podsjetnik utišan do sutra  ·", Font = Brand.Ui(8.5f), ForeColor = Palette.Gray.OverBlack(0.8), BackColor = Palette.Black, Location = new Point(Brand.S(16), rowY) };
                Controls.Add(muted);
                var undoFont = Brand.Ui(8.5f, FontStyle.Bold | FontStyle.Underline);
                var undo = new FlatButton
                {
                    Text = "Poništi", TextColor = Palette.Yellow, Font = undoFont, BackColor = Palette.Black,
                    Size = new Size(FlatButton.TextWidth("Poništi", undoFont) + Brand.S(4), muted.Height),
                    Location = new Point(muted.Right, rowY),
                };
                _tips.SetToolTip(undo, "Vrati današnji podsjetnik na početak radnog dana");
                undo.Click += (_, _) => _engine.UnmuteStartReminder();
                Controls.Add(undo);
                rowY += muted.Height + Brand.S(8);
            }

            var start = new FlatButton
            {
                Text = "Start — počni radni dan", Fill = Palette.Yellow, TextColor = Palette.Black,
                Font = Brand.Ui(9.5f, FontStyle.Bold), CornerRadius = 8, BackColor = Palette.Black,
                Size = new Size(Width_ - Brand.S(32), Brand.S(34)), Location = new Point(Brand.S(16), rowY),
            };
            start.Click += (_, _) => _engine.Start();
            Controls.Add(start);
            rowY += Brand.S(34);
        }

        return rowY + Brand.S(12);
    }

    private ContextMenuStrip BuildPauseMenu()
    {
        var menu = new ContextMenuStrip { RenderMode = ToolStripRenderMode.System };
        // Picking a pause closes the popover too, like "Završi dan" — Closed below only hides
        // it when the focus has left the popover (a click elsewhere).
        void Add(string text, int? minutes) => menu.Items.Add(text, null, (_, _) => { HidePopover(); _engine.Pause(minutes); });
        Add("15 minuta", 15);
        Add("30 minuta", 30);
        Add("1 sat", 60);
        Add("Do nastavka", null);
        menu.Closed += (_, _) =>
        {
            _suppressHide = false;
            if (!ContainsFocus) HidePopover();
        };
        return menu;
    }

    private FlatButton Pill(string text, Color color, Point location) => new()
    {
        Text = text,
        TextColor = color,
        Fill = color.With(0.12),
        BorderColor = color.With(0.5),
        BorderWidth = 1,
        CornerRadius = 8,
        Font = Brand.Ui(9.5f, FontStyle.Bold),
        BackColor = Palette.Black,
        Size = new Size(FlatButton.TextWidth(text, Brand.Ui(9.5f, FontStyle.Bold)) + Brand.S(28), Brand.S(26)),
        Location = location,
    };

    private int BuildEntries(int y)
    {
        int top = y + Brand.S(10);

        var label = new TrackedLabel { Text = "DANAS", Font = Brand.Ui(8f, FontStyle.Bold), ForeColor = Palette.Gray, Tracking = 1.5f, BackColor = Palette.Black };
        label.Location = new Point(Brand.S(16), top);
        Controls.Add(label);

        double total = Summarize.WorkTotal(_engine.Entries);
        if (total > 0)
        {
            var totalLabel = new Label { AutoSize = true, Text = $"ukupno {Fmt.Dur(total)}", Font = Brand.Ui(8f, FontStyle.Bold), ForeColor = Palette.Yellow, BackColor = Palette.Black };
            totalLabel.Location = new Point(Width_ - Brand.S(16) - totalLabel.PreferredWidth, top);
            totalLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Controls.Add(totalLabel);
        }

        int rowY = top + label.Height + Brand.S(6);

        if (_engine.Entries.Count == 0)
        {
            var empty = new Label { AutoSize = true, Text = "Još nema unosa.", Font = Brand.Ui(9f), ForeColor = Palette.Gray.OverBlack(0.6), BackColor = Palette.Black, Location = new Point(Brand.S(16), rowY) };
            Controls.Add(empty);
            return rowY + empty.Height + Brand.S(10);
        }

        int hidden = _engine.Entries.Count - MaxVisibleEntries;
        var visible = _engine.Entries.Skip(Math.Max(0, _engine.Entries.Count - MaxVisibleEntries)).Reverse().ToList();
        foreach (var entry in visible)
        {
            rowY = BuildEntryRow(entry, rowY);
        }

        if (hidden > 0)
        {
            var more = new FlatButton
            {
                Text = $"… i još {hidden} ranijih — Pregled dana", TextColor = Palette.Gray.With(0.7),
                Font = Brand.Ui(8f, FontStyle.Underline), Align = ContentAlignment.MiddleLeft,
                BackColor = Palette.Black, Size = new Size(Width_ - Brand.S(32), Brand.S(18)), Location = new Point(Brand.S(16), rowY + Brand.S(2)),
            };
            // Ovo su raniji unosi današnjeg dana — uvijek danas.
            more.Click += (_, _) => { HidePopover(); _openSummary(DateTime.Now); };
            Controls.Add(more);
            rowY += Brand.S(20);
        }

        return rowY + Brand.S(10);
    }

    private int BuildEntryRow(Entry entry, int y)
    {
        bool pause = entry.Kind == EntryKind.Pause;
        var time = new Label { AutoSize = true, Text = $"{Fmt.Hhmm(entry.Start)}–{Fmt.Hhmm(entry.End)}", Font = Brand.Mono(8f), ForeColor = Palette.Gray.OverBlack(pause ? 0.5 : 0.9), BackColor = Palette.Black, Location = new Point(Brand.S(16), y + Brand.S(2)) };
        Controls.Add(time);

        var dur = new Label { AutoSize = true, Text = Fmt.Dur(entry.Duration), Font = Brand.Mono(8f), ForeColor = Palette.Gray.OverBlack(0.7), BackColor = Palette.Black };
        dur.Location = new Point(Width_ - Brand.S(16) - dur.PreferredWidth, y + Brand.S(2));
        dur.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        Controls.Add(dur);

        int textLeft = time.Right + Brand.S(8);
        int textRight = dur.Left - Brand.S(8);
        var text = new Label
        {
            AutoSize = false, AutoEllipsis = true, Text = entry.Text,
            Font = Brand.Ui(9f, pause ? FontStyle.Italic : FontStyle.Regular),
            ForeColor = pause ? Palette.Gray.OverBlack(0.5) : Palette.White, BackColor = Palette.Black,
            Location = new Point(textLeft, y + Brand.S(2)), Size = new Size(Math.Max(Brand.S(20), textRight - textLeft), time.Height),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        Controls.Add(text);

        return y + Math.Max(time.Height, text.Height) + Brand.S(4);
    }

    private int BuildFooter(int y)
    {
        int top = y + Brand.S(10);
        var summary = FooterLink("Pregled dana", new Point(Brand.S(16), top));
        summary.Click += (_, _) => { HidePopover(); _openSummary(null); };
        Controls.Add(summary);

        var settings = FooterLink("Postavke…", Point.Empty);
        settings.Location = new Point((Width_ - settings.Width) / 2, top);
        settings.Click += (_, _) => { HidePopover(); _openSettings(); };
        Controls.Add(settings);

        var quit = FooterLink("Izlaz", Point.Empty);
        quit.Location = new Point(Width_ - Brand.S(16) - quit.Width, top);
        quit.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        quit.Click += (_, _) => _quit();
        Controls.Add(quit);

        return top + summary.Height + Brand.S(10);
    }

    private FlatButton FooterLink(string text, Point location)
    {
        var font = Brand.Ui(9f);
        return new FlatButton
        {
            Text = text, TextColor = Palette.Gray, Font = font, BackColor = Palette.Black,
            Size = new Size(FlatButton.TextWidth(text, font) + Brand.S(8), Brand.S(20)), Location = location,
        };
    }

    private void UpdateCountdown()
    {
        if (_countdown == null || _countdown.IsDisposed) return;
        if (_engine.CanPromptNow && _engine.NextPromptAt is DateTime next)
            _countdown.Text = $"prompt za {Fmt.Countdown((next - DateTime.Now).TotalSeconds)}";
    }

    private Color StatusColor()
    {
        if (!_engine.IsTracking) return Palette.Gray.With(0.5);
        if (_engine.AwaitingFinalAnswer) return Palette.Gray;
        if (_engine.PauseUntil != null) return Palette.Orange;
        if (_engine.AwaitingReturnSince != null) return Palette.Blue;
        return Palette.Yellow;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _engine.Changed -= OnEngineChanged;
            _tick.Dispose();
            _tips.Dispose();
            _pauseMenu?.Dispose();
        }
        base.Dispose(disposing);
    }
}
