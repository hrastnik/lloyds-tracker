using System.Drawing;
using System.Windows.Forms;

namespace LloydsTracker;

/// <summary>Settings window — mirrors the SwiftUI SettingsView: the same four tabs
/// (Promptanje / Radni dan / Sustav / AI prompt) with the same sections. One long list outgrew the
/// screen height (worse here, since every dimension is DPI-scaled), so it's split into
/// short pages; the window is sized to the tallest page and each page scrolls if needed.</summary>
internal sealed class SettingsForm : Form
{
    private readonly TrackerEngine _engine;
    /// <summary>The page the Build*Section helpers currently append to.</summary>
    private Panel _stack = null!;
    private int _y;

    private ComboBox _idleThreshold = null!;
    private ComboBox _autoStopHour = null!;
    private ComboBox _autoStopMinute = null!;
    private ComboBox _workdayStartHour = null!;
    private ComboBox _workdayStartMinute = null!;
    private CheckBox _workdayBackfill = null!;
    private Label _workdayReminderCaption = null!;
    private Label _workdayBackfillCaption = null!;
    private Label _launchStatus = null!;
    /// <summary>Space the launch-at-login error takes on the page. Not read from
    /// <c>Visible</c>: that's false while the page (or the window) is still hidden.</summary>
    private int _launchStatusHeight;
    private FlatButton _checkNow = null!;
    private Label _updateStatus = null!;
    private FlatButton _installUpdate = null!;
    private Label _installStatus = null!;
    private TextBox _logFolder = null!;
    private Label _logFolderStatus = null!;
    private FlatButton _logFolderReset = null!;
    private Panel _aiPromptFrame = null!;
    private TextBox _aiPromptBox = null!;
    private Label _aiPromptStatus = null!;
    private FlatButton _aiPromptReset = null!;

    private readonly List<FlatButton> _pills = new();
    private readonly List<Panel> _pages = new();

    public SettingsForm(TrackerEngine engine)
    {
        _engine = engine;
        Text = "Postavke";
        // Brand tile in the title bar / taskbar / Alt+Tab, like the macOS AppIcon.
        Icon = TrayIconFactory.Window;
        // Width is final from the start (control widths derive from it); the height is set
        // below, once the pages have been measured.
        ClientSize = new Size(Brand.S(460), Brand.S(200));
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Palette.Black;
        Font = Brand.Ui(9.5f);

        int tabsHeight = Brand.S(46);
        var tabBar = new Panel { Location = new Point(0, 0), Size = new Size(ClientSize.Width, tabsHeight), BackColor = Palette.Black };
        Controls.Add(tabBar);

        int contentHeight = 0;
        AddPage(tabBar, tabsHeight, "Promptanje", () => { BuildPromptSection(); BuildHistorySection(); }, ref contentHeight);
        AddPage(tabBar, tabsHeight, "Radni dan", () => { BuildWorkdayStartSection(); BuildAutoStopSection(); BuildIdleSection(); }, ref contentHeight);
        AddPage(tabBar, tabsHeight, "Sustav", () => { BuildSystemSection(); BuildUpdateSection(); BuildDataSection(); }, ref contentHeight);
        // Built with a short editor so it never decides the window height; the editor then
        // grows into whatever the tallest page leaves (below).
        AddPage(tabBar, tabsHeight, "AI prompt", BuildAiPromptSection, ref contentHeight);

        // Prozor ne smije prerasti ekran (svaki px je DPI-skaliran) — višak stranica scrolla.
        if (Screen.PrimaryScreen is Screen screen)
            contentHeight = Math.Max(Brand.S(200), Math.Min(contentHeight, screen.WorkingArea.Height - tabsHeight - Brand.S(60)));
        ClientSize = new Size(ClientSize.Width, tabsHeight + contentHeight);
        foreach (var page in _pages) page.Size = new Size(ClientSize.Width, contentHeight);
        GrowAiPromptEditor(contentHeight);
        SelectTab(0);

        // The new-version status changes while the window is open ("Provjeravam…" → result).
        _engine.Changed += OnEngineChanged;
    }

    private void OnEngineChanged()
    {
        if (IsDisposed) return;
        UpdateCheckControls();
        UpdateLogFolderControls();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _engine.Changed -= OnEngineChanged;
        base.Dispose(disposing);
    }

    /// <summary>Build one tab: a pill in the tab bar plus its page. Grows
    /// <paramref name="contentHeight"/> to fit the tallest page.</summary>
    private void AddPage(Panel tabBar, int tabsHeight, string title, Action build, ref int contentHeight)
    {
        var page = new Panel
        {
            Location = new Point(0, tabsHeight),
            Size = new Size(ClientSize.Width, Brand.S(100)),
            BackColor = Palette.Black,
            AutoScroll = true,
            Visible = false,
        };
        _stack = page;
        _y = Brand.S(16);
        build();
        contentHeight = Math.Max(contentHeight, _y + Brand.S(8));
        Controls.Add(page);
        _pages.Add(page);

        var font = Brand.Ui(9.5f, FontStyle.Bold);
        int x = _pills.Count == 0 ? Brand.S(16) : _pills[^1].Right + Brand.S(6);
        var pill = new FlatButton
        {
            Text = title,
            CornerRadius = 8,
            Font = font,
            BackColor = Palette.Black,
            Size = new Size(FlatButton.TextWidth(title, font) + Brand.S(24), Brand.S(28)),
            Location = new Point(x, (tabsHeight - Brand.S(28)) / 2),
        };
        int index = _pills.Count;
        pill.Click += (_, _) => SelectTab(index);
        _pills.Add(pill);
        tabBar.Controls.Add(pill);
    }

    private void SelectTab(int index)
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            bool active = i == index;
            _pages[i].Visible = active;
            _pills[i].Fill = active ? Palette.Yellow : Color.Transparent;
            _pills[i].TextColor = active ? Palette.Black : Palette.Gray;
            _pills[i].BorderColor = active ? Color.Transparent : Palette.White.OverBlack(0.2);
            _pills[i].BorderWidth = active ? 0 : 1;
            _pills[i].Invalidate();
        }
    }

    // MARK: - Sections

    private void BuildPromptSection()
    {
        SectionHeader("PROMPTANJE");
        LabeledCombo("Interval", new[] { 5, 10, 15, 20, 30, 45, 60 }, _engine.Settings.IntervalMinutes, " min",
            v => _engine.MutateSettings(s => s.IntervalMinutes = v));

        var styleValues = new[] { PromptStyle.Floating, PromptStyle.Fullscreen };
        LabeledComboRaw("Stil prompta", styleValues.Select(s => s.Label()).ToArray(),
            Array.IndexOf(styleValues, _engine.Settings.PromptStyle),
            i => _engine.MutateSettings(s => s.PromptStyle = styleValues[i]));

        Toggle("Zvuk kod prompta", _engine.Settings.SoundEnabled,
            v => _engine.MutateSettings(s => s.SoundEnabled = v));
        Gap(8);
    }

    private void BuildWorkdayStartSection()
    {
        SectionHeader("POČETAK RADNOG DANA");
        Toggle("Podsjetnik u zadano vrijeme", _engine.Settings.WorkdayStartEnabled, v =>
        {
            _engine.MutateSettings(s => s.WorkdayStartEnabled = v);
            _workdayStartHour.Enabled = v;
            _workdayStartMinute.Enabled = v;
            _workdayBackfill.Enabled = v;
        });

        _workdayReminderCaption = Caption(WorkdayReminderCaption());
        Gap(6);

        (_workdayStartHour, _workdayStartMinute) = LabeledTimeCombos(
            "Vrijeme",
            _engine.Settings.WorkdayStartHour,
            _engine.Settings.WorkdayStartMinute,
            (h, m) =>
            {
                _engine.MutateSettings(s => { s.WorkdayStartHour = h; s.WorkdayStartMinute = m; });
                // The captions name the configured time, so they follow the pickers. Both
                // strings keep their length (HH:mm), so no re-layout is needed.
                _workdayReminderCaption.Text = WorkdayReminderCaption();
                _workdayBackfillCaption.Text = WorkdayBackfillCaption();
            });
        _workdayStartHour.Enabled = _engine.Settings.WorkdayStartEnabled;
        _workdayStartMinute.Enabled = _engine.Settings.WorkdayStartEnabled;

        _workdayBackfill = Toggle("Ponudi i nadoknadu od tog vremena", _engine.Settings.WorkdayStartBackfillEnabled,
            v => _engine.MutateSettings(s => s.WorkdayStartBackfillEnabled = v));
        _workdayBackfill.Enabled = _engine.Settings.WorkdayStartEnabled;

        _workdayBackfillCaption = Caption(WorkdayBackfillCaption());
        Gap(6);

        Toggle("Preskoči vikende", _engine.Settings.SkipWeekendReminders,
            v => _engine.MutateSettings(s => s.SkipWeekendReminders = v));
        Caption("Subotom i nedjeljom nema podsjetnika u zadano vrijeme ni kod pokretanja aplikacije.");
        Gap(8);
    }

    private string WorkdayReminderCaption()
        => $"Svaki dan u {WorkdayClock(0)} iskoči pop-up i pita želiš li pokrenuti radni dan — ali samo ako tracking već nije aktivan. "
            + $"Ako je računalo u {WorkdayClock(0)} bilo ugašeno ili je spavalo, podsjetnik ne propada: iskoči čim ga probudiš. Javlja se jednom dnevno.";

    private string WorkdayBackfillCaption()
        => $"Određuje što pop-up nudi kad ga otvoriš nakon {WorkdayClock(0)}. "
            + $"Uključeno: gumb „Start od {WorkdayClock(0)}” upisuje dan od {WorkdayClock(0)}, pa te prompt odmah pita što si radio od {WorkdayClock(0)} "
            + $"— npr. probudiš laptop u {WorkdayClock(75)} i prompt te pita za {WorkdayClock(0)}–{WorkdayClock(75)} (tekući blok ide u sljedeći prompt). Strelicama ‹ › uz gumb pomičeš početak po intervalima — zadnji korak je start od sada. "
            + "Isključeno: pop-up ima samo „Start” i tracking teče od trenutka klika — jutro ostaje neupisano.";

    /// <summary>The configured workday start, <paramref name="offsetMinutes"/> later, as
    /// HH:mm — the same format as the reminder's "Start od 08:30" button. The +75 min
    /// variant is the wake-up time in the backfill example, so it stays sensible when the
    /// start is moved (10:00 → 11:15).</summary>
    private string WorkdayClock(int offsetMinutes)
    {
        int m = (_engine.Settings.WorkdayStartHour * 60 + _engine.Settings.WorkdayStartMinute + offsetMinutes) % 1440;
        if (m < 0) m += 1440;
        return $"{m / 60:D2}:{m % 60:D2}";
    }

    private void BuildAutoStopSection()
    {
        SectionHeader("AUTOMATSKO ZAUSTAVLJANJE");
        Toggle("Zaustavi tracking u zadano vrijeme", _engine.Settings.AutoStopEnabled, v =>
        {
            _engine.MutateSettings(s => s.AutoStopEnabled = v);
            _autoStopHour.Enabled = v;
            _autoStopMinute.Enabled = v;
        });

        (_autoStopHour, _autoStopMinute) = LabeledTimeCombos(
            "Vrijeme",
            _engine.Settings.AutoStopHour,
            _engine.Settings.AutoStopMinute,
            (h, m) => _engine.MutateSettings(s => { s.AutoStopHour = h; s.AutoStopMinute = m; }));
        _autoStopHour.Enabled = _engine.Settings.AutoStopEnabled;
        _autoStopMinute.Enabled = _engine.Settings.AutoStopEnabled;

        Caption("Minutu prije iskoči upozorenje s produženjem (+15 / +30 / +45 / +1 h), koje vrijedi samo za taj dan. Bez reakcije — ili ako je računalo tada ugašeno ili spava — dan se zatvara u to vrijeme, a prompt pita za blokove od zadnjeg zapisa.");
        Gap(8);
    }

    private void BuildIdleSection()
    {
        SectionHeader("ODSUTNOST");
        Toggle("Detekcija neaktivnosti (tipkovnica/miš)", _engine.Settings.IdleDetectionEnabled, v =>
        {
            _engine.MutateSettings(s => s.IdleDetectionEnabled = v);
            _idleThreshold.Enabled = v;
        });
        _idleThreshold = LabeledCombo("Prag neaktivnosti", new[] { 3, 5, 10, 15 }, _engine.Settings.IdleThresholdMinutes, " min",
            v => _engine.MutateSettings(s => s.IdleThresholdMinutes = v));
        _idleThreshold.Enabled = _engine.Settings.IdleDetectionEnabled;
        Toggle("Bilježi pauzu kad je ekran zaključan", _engine.Settings.LockPauseEnabled,
            v => _engine.MutateSettings(s => s.LockPauseEnabled = v));
        Caption("Uključeno: razdoblje odsutnosti se bilježi kao pauza, a prompt čeka da se vratiš. Isključeno: prompt te u zakazano vrijeme samo pita što si radio.");
        Gap(8);
    }

    private void BuildHistorySection()
    {
        SectionHeader("POVIJEST");
        LabeledCombo("Broj zapamćenih unosa", new[] { 5, 10, 15, 25, 50 }, _engine.Settings.HistoryLimit, "",
            v => _engine.MutateSettings(s => s.HistoryLimit = v));
        Caption("Koliko se nedavnih unosa pamti za pre-fill i listanje (↑/↓) u promptu.");
        Gap(8);
    }

    private void BuildSystemSection()
    {
        SectionHeader("SUSTAV");
        Toggle("Pokreni kod prijave (launch at login)", _engine.Settings.LaunchAtLogin, v =>
        {
            _engine.MutateSettings(s => s.LaunchAtLogin = v);
            UpdateLaunchStatus();
        });
        _launchStatus = new Label { AutoSize = false, ForeColor = Palette.Orange, BackColor = Palette.Black, Font = Brand.Ui(8f), Location = new Point(Brand.S(20), _y), Width = ClientSize.Width - Brand.S(40), Visible = false, Height = 0 };
        _stack.Controls.Add(_launchStatus);
        UpdateLaunchStatus(); // at build nothing is below it yet, so it only sizes the label
        _y += _launchStatusHeight;

        Toggle("Podsjetnik kod pokretanja (pop-up)", _engine.Settings.ShowStartupReminder,
            v => _engine.MutateSettings(s => s.ShowStartupReminder = v));
        Caption("Kad se app pokrene u radnom vremenu, iskoči pop-up da te podsjeti da pokreneš radni dan ako tracking još nije aktivan. Prije početka radnog dana čeka zadano vrijeme, a nakon automatskog zaustavljanja šuti. Tracking prekinut gašenjem računala se sam nastavlja.");
        Gap(8);
    }

    /// <summary>The launch-at-login error appears or disappears after a toggle while the
    /// window is open, so everything below it on the page moves by the height change —
    /// otherwise the error would cover "Podsjetnik kod pokretanja".</summary>
    private void UpdateLaunchStatus()
    {
        string text = _engine.LaunchAtLoginStatus ?? "";
        _launchStatus.Text = text;
        _launchStatus.Height = text.Length > 0 ? MeasureWrap(text, _launchStatus.Font, _launchStatus.Width) : 0;
        _launchStatus.Visible = text.Length > 0;
        int height = text.Length > 0 ? _launchStatus.Height + Brand.S(4) : 0;
        int delta = height - _launchStatusHeight;
        _launchStatusHeight = height;
        if (delta == 0) return;

        var page = _launchStatus.Parent;
        if (page == null) return;
        page.SuspendLayout();
        foreach (Control c in page.Controls)
            if (c != _launchStatus && c.Top >= _launchStatus.Top) c.Top += delta;
        page.ResumeLayout();
    }

    private void BuildUpdateSection()
    {
        SectionHeader("NOVA VERZIJA");
        RowLabel("Trenutna verzija");
        var version = new Label { AutoSize = false, Text = UpdateChecker.CurrentVersion ?? "nepoznata", ForeColor = Palette.Gray, BackColor = Palette.Black, Location = new Point(Brand.S(236), _y + Brand.S(4)), Size = new Size(ClientSize.Width - Brand.S(20) - Brand.S(236), Brand.S(22)), TextAlign = ContentAlignment.MiddleLeft };
        _stack.Controls.Add(version);
        _y += Brand.S(34);

        Toggle("Provjeravaj nove verzije", _engine.Settings.UpdateCheckEnabled, v =>
        {
            _engine.MutateSettings(s => s.UpdateCheckEnabled = v);
            UpdateCheckControls();
        });
        Caption("Jednom dnevno provjeri na GitHubu je li izašla nova verzija. Ako je, javi se jednom pop-upom, a gumb „Ažuriraj” ostaje u meniju. Ažuriraj preuzme novu verziju, zamijeni postojeću i ponovno pokrene aplikaciju — tracking se nastavlja.");
        Gap(6);

        _checkNow = new FlatButton { Text = "Provjeri sada", CornerRadius = 6, Font = Brand.Ui(9f, FontStyle.Bold), BackColor = Palette.Black, Size = new Size(Brand.S(120), Brand.S(28)), Location = new Point(Brand.S(20), _y) };
        _checkNow.Click += (_, _) => _engine.CheckForUpdate();
        _stack.Controls.Add(_checkNow);

        // Next to the button; the longest status ("Provjera nije uspjela…") wraps to two lines.
        int statusLeft = _checkNow.Right + Brand.S(10);
        _updateStatus = new Label { AutoSize = false, ForeColor = Palette.Gray.OverBlack(0.7), BackColor = Palette.Black, Font = Brand.Ui(8f), TextAlign = ContentAlignment.MiddleLeft, Location = new Point(statusLeft, _y - Brand.S(2)), Size = new Size(ClientSize.Width - Brand.S(20) - statusLeft, Brand.S(32)) };
        _stack.Controls.Add(_updateStatus);
        _y += Brand.S(32) + Brand.S(4);

        // "Ažuriraj na X" — only while a newer version is known; its row is always reserved
        // (the page layout is fixed), so nothing jumps when it appears.
        _installUpdate = new FlatButton { CornerRadius = 6, Font = Brand.Ui(9f, FontStyle.Bold), BackColor = Palette.Black, TextColor = Palette.Black, Fill = Palette.Yellow, Size = new Size(Brand.S(160), Brand.S(28)), Location = new Point(Brand.S(20), _y) };
        _installUpdate.Click += (_, _) => _engine.InstallUpdate();
        _stack.Controls.Add(_installUpdate);
        int installLeft = _installUpdate.Right + Brand.S(10);
        _installStatus = new Label { AutoSize = false, ForeColor = Color.Orange, BackColor = Palette.Black, Font = Brand.Ui(8f), TextAlign = ContentAlignment.MiddleLeft, Location = new Point(installLeft, _y - Brand.S(2)), Size = new Size(ClientSize.Width - Brand.S(20) - installLeft, Brand.S(32)) };
        _stack.Controls.Add(_installStatus);
        _y += Brand.S(32) + Brand.S(4);

        UpdateCheckControls();
        Gap(8);
    }

    /// <summary>"Provjeri sada" follows the toggle, the status follows the engine.</summary>
    private void UpdateCheckControls()
    {
        bool enabled = _engine.Settings.UpdateCheckEnabled && !_engine.UpdateInstall.IsBusy;
        _checkNow.Enabled = enabled;
        _checkNow.TextColor = enabled ? Palette.Yellow : Palette.Gray.With(0.4);
        _checkNow.Fill = enabled ? Palette.Yellow.With(0.12) : Color.Transparent;
        _checkNow.BorderColor = enabled ? Palette.Yellow.With(0.5) : Palette.White.OverBlack(0.2);
        _checkNow.BorderWidth = 1;
        _checkNow.Invalidate();
        _updateStatus.Text = _engine.UpdateStatus ?? "";

        var install = _engine.UpdateInstall;
        _installUpdate.Visible = _engine.AvailableUpdate != null;
        _installUpdate.Text = _engine.AvailableUpdate is { } update && install.Kind == UpdateInstallKind.Idle
            ? $"Ažuriraj na {update.Version}"
            : install.ButtonLabel;
        _installUpdate.Enabled = !install.IsBusy;
        _installUpdate.Invalidate();
        _installStatus.Text = install.IsFailed ? install.Message : "";
    }

    private void BuildDataSection()
    {
        SectionHeader("PODACI");
        var label = new Label { AutoSize = true, Text = "Lokacija logova", ForeColor = Palette.Gray, BackColor = Palette.Black, Location = new Point(Brand.S(20), _y) };
        _stack.Controls.Add(label);
        _y += label.Height + Brand.S(2);

        _logFolder = new TextBox { ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Palette.White.OverBlack(0.06), ForeColor = Palette.Gray, Font = Brand.Mono(8f), Location = new Point(Brand.S(20), _y), Width = ClientSize.Width - Brand.S(40), Multiline = true, Height = Brand.S(34) };
        _stack.Controls.Add(_logFolder);
        _y += _logFolder.Height + Brand.S(6);

        Caption("Ovdje se za svaki dan upisuje jedna JSON datoteka s unosima. Kad promijeniš lokaciju, postojeći logovi se premjeste u novi folder. Postavke i povijest ostaju u zadanom.");

        // Two lines are always reserved (the page layout is fixed), so nothing jumps.
        _logFolderStatus = new Label { AutoSize = false, ForeColor = Palette.Orange, BackColor = Palette.Black, Font = Brand.Ui(8f), Location = new Point(Brand.S(20), _y), Size = new Size(ClientSize.Width - Brand.S(40), Brand.S(32)) };
        _stack.Controls.Add(_logFolderStatus);
        _y += _logFolderStatus.Height + Brand.S(4);

        var choose = new FlatButton { Text = "Promijeni…", TextColor = Palette.Yellow, Fill = Palette.Yellow.With(0.12), BorderColor = Palette.Yellow.With(0.5), BorderWidth = 1, CornerRadius = 6, Font = Brand.Ui(9f, FontStyle.Bold), BackColor = Palette.Black, Size = new Size(Brand.S(110), Brand.S(28)), Location = new Point(Brand.S(20), _y) };
        choose.Click += (_, _) => ChooseLogFolder();
        _stack.Controls.Add(choose);

        _logFolderReset = new FlatButton { Text = "Vrati zadanu", CornerRadius = 6, Font = Brand.Ui(9f, FontStyle.Bold), BackColor = Palette.Black, Size = new Size(Brand.S(120), Brand.S(28)), Location = new Point(choose.Right + Brand.S(8), _y) };
        _logFolderReset.Click += (_, _) => _engine.SetLogFolder("");
        _stack.Controls.Add(_logFolderReset);

        var open = new FlatButton { Text = "Otvori folder", TextColor = Palette.Yellow, Fill = Palette.Yellow.With(0.12), BorderColor = Palette.Yellow.With(0.5), BorderWidth = 1, CornerRadius = 6, Font = Brand.Ui(9f, FontStyle.Bold), BackColor = Palette.Black, Size = new Size(Brand.S(120), Brand.S(28)), Location = new Point(ClientSize.Width - Brand.S(20) - Brand.S(120), _y) };
        open.Click += (_, _) => SummaryForm.OpenDataFolder();
        _stack.Controls.Add(open);
        _y += open.Height + Brand.S(16);

        UpdateLogFolderControls();
    }

    private void ChooseLogFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Odaberi folder za logove. Postojeći logovi će se premjestiti u njega.",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            InitialDirectory = Store.LogDirectory,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _engine.SetLogFolder(dialog.SelectedPath);
    }

    /// <summary>The path and the warning follow the engine; "Vrati zadanu" only when the user's
    /// own folder is in use.</summary>
    private void UpdateLogFolderControls()
    {
        bool custom = !string.IsNullOrEmpty(_engine.Settings.LogFolder);
        string path = custom ? _engine.Settings.LogFolder : Store.Directory;
        if (_logFolder.Text != path) _logFolder.Text = path; // keeps the selection while nothing changes
        _logFolderStatus.Text = _engine.LogFolderStatus ?? "";
        _logFolderReset.Enabled = custom;
        _logFolderReset.TextColor = custom ? Palette.Yellow : Palette.Gray.With(0.4);
        _logFolderReset.Fill = custom ? Palette.Yellow.With(0.12) : Color.Transparent;
        _logFolderReset.BorderColor = custom ? Palette.Yellow.With(0.5) : Palette.White.OverBlack(0.2);
        _logFolderReset.BorderWidth = 1;
        _logFolderReset.Invalidate();
    }

    /// <summary>Template for "Kopiraj AI prompt" in the day overview. The prompt is long, so
    /// it has its own tab: the editor takes most of the height, the placeholders that get
    /// replaced with the day's data are below it.</summary>
    private void BuildAiPromptSection()
    {
        SectionHeader("AI PROMPT");
        Caption("Gumb „Kopiraj AI prompt” u Pregledu dana kopira ovaj tekst s podacima prikazanog dana. Zalijepi ga AI agentu (npr. Claude Code) da upiše dan u Productive. Dopiši što god agent treba znati — tko je PM, gdje su tvoja pravila, kako želiš da te pita.");
        Gap(4);

        _aiPromptFrame = new Panel { BackColor = Palette.White.OverBlack(0.06), Padding = new Padding(Brand.S(6)), Location = new Point(Brand.S(20), _y), Size = new Size(ClientSize.Width - Brand.S(40), Brand.S(160)) };
        _aiPromptBox = new TextBox
        {
            Multiline = true,
            AcceptsReturn = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            BorderStyle = BorderStyle.None,
            BackColor = Palette.White.OverBlack(0.06),
            ForeColor = Palette.White,
            Font = Brand.Mono(8.5f),
            Dock = DockStyle.Fill,
            // The setting (shared with macOS/Linux) uses LF, a TextBox only breaks on CRLF.
            Text = AIPrompt.Template(_engine.Settings).Replace("\n", "\r\n"),
        };
        _aiPromptBox.TextChanged += (_, _) =>
        {
            _engine.MutateSettings(s => s.AiPrompt = AIPrompt.Stored(_aiPromptBox.Text));
            UpdateAiPromptControls();
        };
        _aiPromptFrame.Controls.Add(_aiPromptBox);
        _stack.Controls.Add(_aiPromptFrame);
        _y += _aiPromptFrame.Height + Brand.S(16);

        SectionHeader("OZNAKE");
        foreach (var (tag, info) in AIPrompt.Placeholders)
        {
            var tagLabel = new Label { AutoSize = false, Text = tag, ForeColor = Palette.White, BackColor = Palette.Black, Font = Brand.Mono(8.5f), Location = new Point(Brand.S(20), _y), Size = new Size(Brand.S(90), Brand.S(20)), TextAlign = ContentAlignment.MiddleLeft };
            var infoLabel = new Label { AutoSize = false, Text = info, ForeColor = Palette.Gray.OverBlack(0.7), BackColor = Palette.Black, Font = Brand.Ui(8f), Location = new Point(Brand.S(114), _y), Size = new Size(ClientSize.Width - Brand.S(20) - Brand.S(114), Brand.S(20)), TextAlign = ContentAlignment.MiddleLeft };
            _stack.Controls.Add(tagLabel);
            _stack.Controls.Add(infoLabel);
            _y += Brand.S(22);
        }
        Gap(6);

        _aiPromptReset = new FlatButton { Text = "Vrati zadani prompt", CornerRadius = 6, Font = Brand.Ui(9f, FontStyle.Bold), BackColor = Palette.Black, Size = new Size(Brand.S(160), Brand.S(28)), Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _aiPromptReset.Location = new Point(ClientSize.Width - Brand.S(20) - _aiPromptReset.Width, _y);
        _aiPromptReset.Click += (_, _) => _aiPromptBox.Text = AIPrompt.DefaultTemplate.Replace("\n", "\r\n");
        _stack.Controls.Add(_aiPromptReset);

        _aiPromptStatus = new Label { AutoSize = false, ForeColor = Palette.Gray.OverBlack(0.7), BackColor = Palette.Black, Font = Brand.Ui(8f), TextAlign = ContentAlignment.MiddleLeft, Location = new Point(Brand.S(20), _y), Size = new Size(_aiPromptReset.Left - Brand.S(30), Brand.S(28)) };
        _stack.Controls.Add(_aiPromptStatus);
        _y += Brand.S(28) + Brand.S(16);

        UpdateAiPromptControls();
    }

    /// <summary>Stretch the editor so the AI prompt page fills the window height (set by the
    /// tallest page); everything below the editor moves down with it.</summary>
    private void GrowAiPromptEditor(int contentHeight)
    {
        var page = _aiPromptFrame.Parent!;
        int bottom = page.Controls.Cast<Control>().Max(c => c.Bottom) + Brand.S(16);
        int grow = Math.Max(0, contentHeight - Brand.S(8) - bottom);
        if (grow == 0) return;
        int editorBottom = _aiPromptFrame.Bottom;
        foreach (Control c in page.Controls)
            if (c.Top >= editorBottom) c.Top += grow;
        _aiPromptFrame.Height += grow;
    }

    /// <summary>"Vrati zadani prompt" only when the user's own prompt is in use.</summary>
    private void UpdateAiPromptControls()
    {
        bool custom = !string.IsNullOrEmpty(_engine.Settings.AiPrompt);
        _aiPromptStatus.Text = custom ? "Koristi se tvoj prompt." : "Koristi se zadani prompt.";
        _aiPromptReset.Enabled = custom;
        _aiPromptReset.TextColor = custom ? Palette.Yellow : Palette.Gray.With(0.4);
        _aiPromptReset.Fill = custom ? Palette.Yellow.With(0.12) : Color.Transparent;
        _aiPromptReset.BorderColor = custom ? Palette.Yellow.With(0.5) : Palette.White.OverBlack(0.2);
        _aiPromptReset.BorderWidth = 1;
        _aiPromptReset.Invalidate();
    }

    // MARK: - Building blocks

    private void SectionHeader(string text)
    {
        var label = new TrackedLabel { Text = text, Font = Brand.Ui(8.5f, FontStyle.Bold), ForeColor = Palette.Yellow, Tracking = 1.5f, BackColor = Palette.Black, Location = new Point(Brand.S(20), _y) };
        _stack.Controls.Add(label);
        _y += label.Height + Brand.S(8);
    }

    private ComboBox LabeledCombo(string label, int[] values, int current, string suffix, Action<int> onChange)
    {
        var combo = LabeledComboRaw(label, values.Select(v => $"{v}{suffix}").ToArray(), Math.Max(0, Array.IndexOf(values, current)),
            i => onChange(values[i]));
        return combo;
    }

    private ComboBox LabeledComboRaw(string label, string[] items, int selectedIndex, Action<int> onChange)
    {
        RowLabel(label);

        var combo = DarkCombo(items, selectedIndex, new Point(Brand.S(236), _y),
            ClientSize.Width - Brand.S(20) - Brand.S(236),
            AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right);
        combo.SelectedIndexChanged += (_, _) => { if (combo.SelectedIndex >= 0) onChange(combo.SelectedIndex); };
        _stack.Controls.Add(combo);

        _y += Brand.S(34);
        return combo;
    }

    /// <summary>Hour + minute pickers on one row (the auto-stop time). Minutes step by 5,
    /// but a value written by the macOS build with any minute stays selectable.</summary>
    private (ComboBox Hour, ComboBox Minute) LabeledTimeCombos(string label, int hour, int minute, Action<int, int> onChange)
    {
        RowLabel(label);

        int left = Brand.S(236);
        int gap = Brand.S(8);
        int comboW = (ClientSize.Width - Brand.S(20) - left - gap) / 2;

        var hours = Enumerable.Range(0, 24).ToList();
        var minutes = Enumerable.Range(0, 12).Select(i => i * 5).ToList();
        minute = Math.Clamp(minute, 0, 59);
        if (!minutes.Contains(minute)) { minutes.Add(minute); minutes.Sort(); }

        var hourCombo = DarkCombo(hours.Select(h => h.ToString("D2")).ToArray(),
            hours.IndexOf(Math.Clamp(hour, 0, 23)), new Point(left, _y), comboW, AnchorStyles.Top | AnchorStyles.Left);
        var minuteCombo = DarkCombo(minutes.Select(m => m.ToString("D2")).ToArray(),
            minutes.IndexOf(minute), new Point(left + comboW + gap, _y), comboW, AnchorStyles.Top | AnchorStyles.Left);

        void Changed()
        {
            if (hourCombo.SelectedIndex < 0 || minuteCombo.SelectedIndex < 0) return;
            onChange(hours[hourCombo.SelectedIndex], minutes[minuteCombo.SelectedIndex]);
        }
        hourCombo.SelectedIndexChanged += (_, _) => Changed();
        minuteCombo.SelectedIndexChanged += (_, _) => Changed();

        _stack.Controls.Add(hourCombo);
        _stack.Controls.Add(minuteCombo);
        _y += Brand.S(34);
        return (hourCombo, minuteCombo);
    }

    private void RowLabel(string label)
    {
        var lbl = new Label { AutoSize = false, Text = label, ForeColor = Palette.White, BackColor = Palette.Black, Location = new Point(Brand.S(20), _y + Brand.S(4)), Size = new Size(Brand.S(210), Brand.S(22)), TextAlign = ContentAlignment.MiddleLeft };
        _stack.Controls.Add(lbl);
    }

    private static ComboBox DarkCombo(string[] items, int selectedIndex, Point location, int width, AnchorStyles anchor)
        => Dark.Combo(items, selectedIndex, location, width, anchor);

    private CheckBox Toggle(string text, bool value, Action<bool> onChange)
    {
        var box = new CheckBox
        {
            Text = text,
            Checked = value,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Palette.White,
            BackColor = Palette.Black,
            Font = Brand.Ui(9.5f),
            Location = new Point(Brand.S(20), _y),
        };
        box.FlatAppearance.CheckedBackColor = Palette.Yellow;
        box.CheckedChanged += (_, _) => onChange(box.Checked);
        _stack.Controls.Add(box);
        _y += box.Height + Brand.S(8);
        return box;
    }

    private Label Caption(string text)
    {
        var label = new Label { AutoSize = false, Text = text, ForeColor = Palette.Gray.OverBlack(0.7), BackColor = Palette.Black, Font = Brand.Ui(8f), Location = new Point(Brand.S(20), _y), Width = ClientSize.Width - Brand.S(40) };
        label.Height = MeasureWrap(text, label.Font, label.Width);
        _stack.Controls.Add(label);
        _y += label.Height + Brand.S(4);
        return label;
    }

    private void Gap(int px) => _y += Brand.S(px);

    private static int MeasureWrap(string text, Font font, int width)
        => TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak).Height + Brand.S(2);
}
