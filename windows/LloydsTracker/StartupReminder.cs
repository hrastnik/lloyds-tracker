using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace LloydsTracker;

/// <summary>Pop-up shown at launch and at the set start of the work day, to remind you to
/// start the day (mirrors the macOS StartupReminderController/View). Same floating panel as
/// the prompt.</summary>
internal sealed class StartupReminderController
{
    private StartupReminderForm? _form;

    public bool IsVisible => _form is { IsDisposed: false };

    /// <summary>When the reminder was shown and with which backfill offer — that's how an open
    /// window is recognised as stale (it stayed up overnight, or the work day has only just
    /// started).</summary>
    public DateTime? ShownAt { get; private set; }
    public DateTime? ShownBackfillFrom { get; private set; }

    /// <summary><paramref name="startOptions"/> (from a start of the work day that has already
    /// passed — or the end of today's last entry — up to the start of the current interval, along
    /// the interval grid) adds ‹ › arrows that move the start. <paramref name="onStart"/> gets the chosen time, or null to start from now.
    /// <paramref name="snoozeLimit"/> gives the snooze limit for a moment (end of the work day or
    /// midnight) and <paramref name="nextReminderNote"/> the text next to "Ne prikazuj danas" —
    /// both are computed live, since the window can stay up for hours.
    /// <paramref name="onSnooze"/> gets the chosen snooze, or null when no snooze is on offer any
    /// more (Esc close to the end of the work day) — then the window just closes.</summary>
    public void Show(string dayTitle, IReadOnlyList<DateTime> startOptions,
        Func<DateTime, DateTime> snoozeLimit, Func<DateTime, string> nextReminderNote,
        Action<DateTime?> onStart, Action<TimeSpan?> onSnooze, Action onMuteToday)
    {
        if (IsVisible) return;
        FocusReturn.Remember();
        var form = new StartupReminderForm(dayTitle, startOptions, snoozeLimit, nextReminderNote,
            onStart: from => { Close(); onStart(from); },
            onSnooze: duration => { Close(); onSnooze(duration); },
            onMuteToday: () => { Close(); onMuteToday(); });
        _form = form;
        // Closed by the system (Alt+F4) rather than by us — same as Esc (snooze). Close() forgets
        // the form first, so this doesn't fire twice.
        form.FormClosed += (_, _) => { if (_form == form) { Forget(); onSnooze(form.SnoozeChoice()); } };
        form.Appear();
        ShownAt = DateTime.Now;
        ShownBackfillFrom = startOptions.Count > 0 ? startOptions[0] : null;
    }

    /// <summary>The offer of starts holds for the interval the window was shown in — if it stays
    /// up for hours, the latest start lags behind (shown at 8:40, at 11:00 it still offers 8:30 at
    /// most). The engine sends it a fresh offer on each new interval; the chosen time stays chosen
    /// if it's still on offer. Only when the window already offers a backfill and the new offer
    /// isn't empty — the backfill appearing and a window left overnight are handled by the engine
    /// replacing the window.</summary>
    public void UpdateStartOptions(IReadOnlyList<DateTime> options)
    {
        if (_form is not { IsDisposed: false } f || ShownBackfillFrom == null || options.Count == 0) return;
        if (f.UpdateStartOptions(options)) ShownBackfillFrom = options[0];
    }

    public void Close()
    {
        if (_form is { IsDisposed: false } f) { Forget(); FocusReturn.Restore(f); f.Close(); f.Dispose(); }
        else Forget();
    }

    private void Forget()
    {
        _form = null;
        ShownAt = null;
        ShownBackfillFrom = null;
    }
}

internal sealed class StartupReminderForm : Form
{
    /// <summary>The parameter is the chosen time, or null to start from now.</summary>
    private readonly Action<DateTime?> _onStart;
    /// <summary>The parameter is the chosen snooze, or null when no snooze is on offer.</summary>
    private readonly Action<TimeSpan?> _onSnooze;
    private readonly Action _onMuteToday;
    private readonly Func<DateTime, DateTime> _snoozeLimit;
    private readonly Func<DateTime, string> _nextReminderNote;
    private readonly string _dayTitle;
    /// <summary>Not empty → the morning backfill is offered too: the arrows move the start from the
    /// start of the work day (or the end of today's last entry) up to the start of the current
    /// interval.</summary>
    private IReadOnlyList<DateTime> _startOptions;
    /// <summary>Index into <see cref="_startOptions"/>. The default is the earliest start (the start
    /// of the work day, or the end of today's last entry) — that's the reason the pop-up appeared
    /// at the set time in the first place.</summary>
    private int _selection;
    /// <summary>The chosen snooze in steps of 30 min (default 1 h). If it no longer fits before the
    /// end of the work day, the longest one that fits applies (<see cref="EffectiveSnoozeSteps"/>).</summary>
    private int _snoozeSteps = ReminderSnooze.DefaultSteps;
    private Label _subtitle = null!;
    private FlatButton _start = null!;
    /// <summary>Only with a backfill offer.</summary>
    private FlatButton? _stepBack, _stepForward;
    /// <summary>Only while a snooze is on offer.</summary>
    private FlatButton? _snooze, _snoozeBack, _snoozeForward;
    private Label? _snoozeExplanation;
    private Label _note = null!;
    /// <summary>The snooze time and its limit (end of the work day) change while the window stays up
    /// — the texts refresh when the minute changes, and the layout when the snooze row comes or goes.</summary>
    private readonly WinFormsTimer _tick = new() { Interval = 1000 };
    private int _shownMinute = -1;

    public StartupReminderForm(string dayTitle, IReadOnlyList<DateTime> startOptions,
        Func<DateTime, DateTime> snoozeLimit, Func<DateTime, string> nextReminderNote,
        Action<DateTime?> onStart, Action<TimeSpan?> onSnooze, Action onMuteToday)
    {
        _onStart = onStart;
        _onSnooze = onSnooze;
        _onMuteToday = onMuteToday;
        _snoozeLimit = snoozeLimit;
        _nextReminderNote = nextReminderNote;
        _dayTitle = dayTitle;
        _startOptions = startOptions;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Palette.Black;
        ClientSize = new Size(Brand.S(400), Brand.S(10));

        Build();

        _tick.Tick += (_, _) => RefreshMinute(DateTime.Now);
        _tick.Start();
    }

    private int MaxSnoozeSteps(DateTime now) => ReminderSnooze.MaxSteps(now, _snoozeLimit(now));

    private int EffectiveSnoozeSteps(DateTime now) => Math.Min(_snoozeSteps, MaxSnoozeSteps(now));

    /// <summary>What Esc / Alt+F4 / the snooze button choose — measured from now. null = no snooze
    /// on offer any more.</summary>
    public TimeSpan? SnoozeChoice()
    {
        int steps = EffectiveSnoozeSteps(DateTime.Now);
        return steps > 0 ? ReminderSnooze.Step * steps : null;
    }

    private void Build()
    {
        var now = DateTime.Now;
        int pad = Brand.S(22);
        int innerW = ClientSize.Width - pad * 2;
        int y = pad;

        var logoRow = new Panel { Location = new Point(pad, y), Size = new Size(innerW, Brand.S(18)), BackColor = Palette.Black };
        var square = new Panel { BackColor = Palette.Yellow, Size = new Size(Brand.S(18), Brand.S(18)), Location = new Point(0, 0) };
        var lloyds = new TrackedLabel { Text = "LLOYDS", Font = Brand.Ui(10.5f, FontStyle.Bold), ForeColor = Palette.White, Tracking = 2f, BackColor = Palette.Black };
        lloyds.Location = new Point(square.Right + Brand.S(8), (Brand.S(18) - lloyds.Height) / 2);
        var tracker = new TrackedLabel { Text = "TRACKER", Font = Brand.Ui(10.5f), ForeColor = Palette.Gray, Tracking = 2f, BackColor = Palette.Black };
        tracker.Location = new Point(lloyds.Right + Brand.S(6), (Brand.S(18) - tracker.Height) / 2);
        var day = new Label { AutoSize = true, Text = _dayTitle, Font = Brand.Ui(8f), ForeColor = Palette.Gray.OverBlack(0.7), BackColor = Palette.Black };
        Brand.FitDayTitle(day, innerW - tracker.Right - Brand.S(12));
        day.Location = new Point(innerW - day.PreferredWidth, (Brand.S(18) - day.Height) / 2);
        day.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        logoRow.Controls.AddRange(new Control[] { square, lloyds, tracker, day });
        Controls.Add(logoRow);
        y += Brand.S(18) + Brand.S(16);

        var title = new Label { AutoSize = true, Text = "Novi radni dan?", Font = Brand.Ui(16f, FontStyle.Bold), ForeColor = Palette.White, BackColor = Palette.Black, Location = new Point(pad, y) };
        Controls.Add(title);
        y += title.Height + Brand.S(6);

        var subtitle = new Label { AutoSize = false, Text = SubtitleText(), Font = Brand.Ui(9f), ForeColor = Palette.Gray, BackColor = Palette.Black, Location = new Point(pad, y), Width = innerW };
        subtitle.Height = WrappedHeight(subtitle.Text, subtitle.Font, innerW);
        Controls.Add(subtitle);
        _subtitle = subtitle;
        y += subtitle.Height + Brand.S(16);

        // The time sits in the Start button itself and ‹ › move it by one interval — one click for
        // the default, no separate picker.
        int h = Brand.S(40);
        int left = pad;
        int right = pad + innerW;
        FlatButton? back = null, forward = null;
        if (_startOptions.Count > 0)
        {
            back = StepButton("‹", new Point(left, y), h, yellow: true);
            forward = StepButton("›", new Point(right - Brand.S(30), y), h, yellow: true);
            left = back.Right + Brand.S(2);
            right = forward.Left - Brand.S(2);
        }

        var start = new FlatButton { Focusable = false, Text = StartTitle(), Fill = Palette.Yellow, TextColor = Palette.Black, Font = Brand.Ui(10f, FontStyle.Bold), CornerRadius = 10, BackColor = Palette.Black, Size = new Size(right - left, h), Location = new Point(left, y) };
        start.Click += (_, _) => _onStart(SelectedStart());
        Controls.Add(start);
        _start = start;

        if (back is FlatButton stepBack && forward is FlatButton stepForward)
        {
            stepBack.Click += (_, _) => { if (_selection > 0) { _selection--; ShowSelection(); } };
            stepForward.Click += (_, _) => { if (_selection < _startOptions.Count - 1) { _selection++; ShowSelection(); } };
            Controls.Add(stepBack);
            Controls.Add(stepForward);
            _stepBack = stepBack;
            _stepForward = stepForward;
            ShowSelection();
        }
        y += h;

        // Snooze — same shape as Start, but gray: ‹ › change the duration by 30 min.
        _snooze = _snoozeBack = _snoozeForward = null;
        _snoozeExplanation = null;
        if (MaxSnoozeSteps(now) > 0)
        {
            y += Brand.S(8);
            var snoozeBack = StepButton("‹", new Point(pad, y), h, yellow: false);
            var snoozeForward = StepButton("›", new Point(pad + innerW - Brand.S(30), y), h, yellow: false);
            var snooze = new FlatButton
            {
                Focusable = false, Fill = Palette.White.OverBlack(0.04), BorderColor = Palette.White.OverBlack(0.18), BorderWidth = 1,
                TextColor = Palette.White.OverBlack(0.88), Font = Brand.Ui(10f, FontStyle.Bold), CornerRadius = 10, BackColor = Palette.Black,
                Location = new Point(snoozeBack.Right + Brand.S(2), y), Size = new Size(snoozeForward.Left - Brand.S(2) - snoozeBack.Right - Brand.S(2), h),
            };
            snooze.Click += (_, _) => _onSnooze(SnoozeChoice());
            snoozeBack.Click += (_, _) => StepSnooze(-1);
            snoozeForward.Click += (_, _) => StepSnooze(+1);
            Controls.AddRange(new Control[] { snoozeBack, snooze, snoozeForward });
            _snooze = snooze;
            _snoozeBack = snoozeBack;
            _snoozeForward = snoozeForward;
            y += h + Brand.S(8);

            var explanation = new Label { AutoSize = false, Text = SnoozeExplanation(now), Font = Brand.Ui(8.25f), ForeColor = Palette.Gray.OverBlack(0.65), BackColor = Palette.Black, Location = new Point(pad + Brand.S(2), y), Width = innerW - Brand.S(4) };
            explanation.Height = WrappedHeight(explanation.Text, explanation.Font, explanation.Width);
            Controls.Add(explanation);
            _snoozeExplanation = explanation;
            y += explanation.Height;
        }
        y += Brand.S(16);

        // "Ne prikazuj danas" — mutes both reminders until the end of the day (also after a restart).
        var divider = new Panel { BackColor = Palette.White.OverBlack(0.08), Location = new Point(pad, y), Size = new Size(innerW, 1) };
        Controls.Add(divider);
        y += 1 + Brand.S(12);

        var muteFont = Brand.Ui(9f, FontStyle.Bold | FontStyle.Underline);
        var mute = new FlatButton { Focusable = false, Text = "Ne prikazuj danas", TextColor = Palette.Gray, Font = muteFont, BackColor = Palette.Black, Location = new Point(pad, y), Size = new Size(FlatButton.TextWidth("Ne prikazuj danas", muteFont) + Brand.S(4), Brand.S(20)) };
        mute.Click += (_, _) => _onMuteToday();
        Controls.Add(mute);
        var note = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleRight, Text = _nextReminderNote(now), Font = Brand.Ui(7.5f), ForeColor = Palette.Gray.OverBlack(0.5), BackColor = Palette.Black, Location = new Point(mute.Right + Brand.S(8), y), Size = new Size(pad + innerW - mute.Right - Brand.S(8), mute.Height) };
        Controls.Add(note);
        _note = note;
        y += mute.Height + pad;

        ClientSize = new Size(ClientSize.Width, y);

        var wa = PromptGeometry.PromptScreen().WorkingArea;
        Location = new Point(wa.Right - Width - Brand.S(24), wa.Top + Brand.S(24));
        Region = Brand.RoundedRegion(Size, Brand.Sf(16));
        _shownMinute = MinuteOf(now);
        ShowSnooze(now);
    }

    private static int WrappedHeight(string text, Font font, int width)
        => TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak).Height + Brand.S(2);

    private static int MinuteOf(DateTime t) => (int)(t.Ticks / TimeSpan.TicksPerMinute);

    /// <summary>Once a minute: a fresh snooze time and note; if the snooze row has to come or go
    /// (the end of the work day is getting close), the window is laid out again.</summary>
    private void RefreshMinute(DateTime now)
    {
        if (IsDisposed || MinuteOf(now) == _shownMinute) return;
        _shownMinute = MinuteOf(now);
        if ((MaxSnoozeSteps(now) > 0) != (_snooze != null))
        {
            SuspendLayout();
            var old = Controls.Cast<Control>().ToList();
            Controls.Clear();
            foreach (var c in old) c.Dispose();
            Build();
            ResumeLayout();
            Invalidate();
            return;
        }
        _note.Text = _nextReminderNote(now);
        ShowSnooze(now);
    }

    private void StepSnooze(int delta)
    {
        var now = DateTime.Now;
        int steps = EffectiveSnoozeSteps(now) + delta;
        if (steps < 1 || steps > MaxSnoozeSteps(now)) return;
        _snoozeSteps = steps;
        ShowSnooze(now);
    }

    private void ShowSnooze(DateTime now)
    {
        if (_snooze is not FlatButton snooze || _snoozeBack is not FlatButton back || _snoozeForward is not FlatButton forward) return;
        int steps = EffectiveSnoozeSteps(now);
        snooze.Text = $"Podsjeti za {ReminderSnooze.Label(steps)}";
        snooze.Invalidate();
        SetStepEnabled(back, steps > 1, yellow: false);
        SetStepEnabled(forward, steps < MaxSnoozeSteps(now), yellow: false);
        if (_snoozeExplanation is Label explanation) explanation.Text = SnoozeExplanation(now);
    }

    private string SnoozeExplanation(DateTime now)
        => $"Podsjetnik se ponovno prikazuje u {Fmt.Hhmm(now + ReminderSnooze.Step * EffectiveSnoozeSteps(now))}. Ako prije toga zaklopiš laptop ili odeš od računala, prikazat će se čim se vratiš.";

    private void ShowSelection()
    {
        _start.Text = StartTitle();
        _start.Invalidate();
        if (_stepBack is FlatButton back && _stepForward is FlatButton forward)
        {
            SetStepEnabled(back, _selection > 0, yellow: true);
            SetStepEnabled(forward, _selection < _startOptions.Count - 1, yellow: true);
        }
    }

    /// <summary>See <see cref="StartupReminderController.UpdateStartOptions"/>. Only swaps the
    /// offer of a window that already has the arrows; returns whether anything changed.</summary>
    public bool UpdateStartOptions(IReadOnlyList<DateTime> options)
    {
        if (_stepBack == null || options.Count == 0 || options.SequenceEqual(_startOptions)) return false;
        int at = SelectedStart() is DateTime selected ? IndexOf(options, selected) : -1;
        _selection = at >= 0 ? at : Math.Min(_selection, options.Count - 1);
        _startOptions = options;
        // The subtitle doesn't depend on the offered times — it keeps its height.
        _subtitle.Text = SubtitleText();
        ShowSelection();
        return true;
    }

    private static int IndexOf(IReadOnlyList<DateTime> options, DateTime value)
    {
        for (int i = 0; i < options.Count; i++)
            if (options[i] == value) return i;
        return -1;
    }

    private string SubtitleText() => _startOptions.Count > 0
        ? "Tracking još nije pokrenut. Strelicama odaberi od kad radiš — nakon Starta te prompt odmah pita za propušteno vrijeme."
        : "Tracking još nije pokrenut. Klikni Start da počneš bilježiti vrijeme.";

    private DateTime? SelectedStart()
        => _selection >= 0 && _selection < _startOptions.Count ? _startOptions[_selection] : null;

    private string StartTitle()
        => SelectedStart() is DateTime from ? $"Start od {Fmt.Hhmm(from)}" : "Start — počni radni dan";

    /// <summary>Arrow next to a button — moves the start (yellow, next to Start) or the snooze
    /// duration (gray).</summary>
    private static FlatButton StepButton(string glyph, Point location, int height, bool yellow)
        => new() { Focusable = false, Text = glyph, Fill = yellow ? Palette.Yellow : Palette.White.OverBlack(0.08), TextColor = yellow ? Palette.Black : Palette.White.OverBlack(0.8), Font = Brand.Ui(12f, FontStyle.Bold), CornerRadius = 10, BackColor = Palette.Black, Size = new Size(Brand.S(30), height), Location = location };

    private static void SetStepEnabled(FlatButton button, bool enabled, bool yellow)
    {
        button.Enabled = enabled;
        if (yellow)
        {
            button.Fill = enabled ? Palette.Yellow : Palette.Yellow.OverBlack(0.35);
            // Black at 50 % over the dimmed yellow, flattened — GDI text doesn't blend.
            button.TextColor = enabled ? Palette.Black : Palette.Yellow.OverBlack(0.175);
        }
        else
        {
            button.Fill = Palette.White.OverBlack(enabled ? 0.08 : 0.04);
            button.TextColor = Palette.White.OverBlack(enabled ? 0.8 : 0.3);
        }
        button.Cursor = enabled ? Cursors.Hand : Cursors.Default;
        button.Invalidate();
    }

    /// <summary>Pop-up ne uzima tipkovnicu odmah — vidi <see cref="PanelFade"/>.</summary>
    protected override bool ShowWithoutActivation => true;

    public void Appear() => PanelFade.Appear(this);

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Esc = snooze with the chosen duration (closing without a decision mustn't mute the day).
        if (keyData == Keys.Escape) { _onSnooze(SnoozeChoice()); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Palette.Yellow.With(0.35), 1f);
        using var path = Brand.RoundedRect(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), Brand.Sf(16));
        e.Graphics.DrawPath(pen, path);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tick.Stop();
            _tick.Dispose();
        }
        base.Dispose(disposing);
    }
}
