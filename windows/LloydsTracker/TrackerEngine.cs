using System.Globalization;
using System.Media;
using System.Windows.Forms;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace LloydsTracker;

public enum TrayState { Idle, Tracking, Paused, AwaitingReturn }

/// <summary>State, timer, prompt logic, idle/pauses — the direct port of the macOS
/// TrackerEngine. Runs entirely on the UI thread (WinForms timer), so no locking is
/// needed, mirroring the original @MainActor actor isolation.</summary>
public sealed class TrackerEngine : IDisposable
{
    // MARK: - Observable-equivalent state
    public bool IsTracking { get; private set; }
    public List<Entry> Entries { get; private set; } = new();
    public List<string> History { get; private set; } = new();
    public DateTime? PauseUntil { get; private set; }
    public DateTime? NextPromptAt { get; private set; }
    public DateTime? AwaitingReturnSince { get; private set; }
    /// <summary>The auto-stop time for the current session (null = off). Extensions from the
    /// warning change only this, never the setting.</summary>
    public DateTime? AutoStopAt { get; private set; }
    public string? LaunchAtLoginStatus { get; private set; }
    /// <summary>A newer version on GitHub (null = there is none, or no check has run yet).</summary>
    public AvailableUpdate? AvailableUpdate { get; private set; }
    /// <summary>Outcome of the last new-version check, shown in the settings.</summary>
    public string? UpdateStatus { get; private set; }
    /// <summary>"Ažuriraj": downloading / restarting / failed (pop-up, menu, settings).</summary>
    public UpdateInstallState UpdateInstall { get; private set; } = UpdateInstallState.Idle;
    /// <summary>A warning about the log folder for the settings (unavailable, logs not moved).</summary>
    public string? LogFolderStatus { get; private set; }
    public AppSettings Settings { get; private set; }

    /// <summary>Fired (UI thread) whenever state changes; the tray/popover re-read state.</summary>
    public event Action? Changed;

    public string CurrentDayKey { get; private set; }

    private DateTime? _sessionStart;
    private DateTime _lastCovered = DateTime.Now;
    /// <summary>End of the visible "regular" prompt's period; grows while it waits for an answer.
    /// null means there's no prompt that may be extended (e.g. pause / end-of-day).</summary>
    private DateTime? _activePromptEnd;
    /// <summary>Skipped periods that aren't adjacent to the next prompt (e.g. a pause in
    /// between) — carried forward as separate rows until they get filled in or the day ends.</summary>
    private readonly List<PromptSpan> _carriedSpans = new();
    /// <summary>An absence whose return prompt (work before the absence) hasn't been answered — if
    /// Stop or Pause closes it, the work before the absence is carried and the period starts at
    /// the return.</summary>
    private PromptRequest.PendingPause? _pendingReturn;
    /// <summary>The day is closed and the final prompt is still waiting for an answer — nothing
    /// more gets scheduled, and the day must not be closed a second time (a tick would otherwise
    /// loop the same prompt forever).</summary>
    public bool AwaitingFinalAnswer { get; private set; }
    private DateTime? _pausedSince;
    private readonly SessionMonitor _session = new();
    private readonly WinFormsTimer _timer;
    private readonly PromptController _prompt = new();
    private readonly StartupReminderController _startupReminder = new();
    private readonly AutoStopWarningController _autoStopWarning = new();
    private bool _autoStopWarningShown;
    /// <summary>How long before the automatic stop the warning pops up.</summary>
    private const double AutoStopLead = 60;
    /// <summary>Time of the last tick — a big gap until the next one means the computer slept.</summary>
    private DateTime? _lastTickAt;
    /// <summary>The gap between ticks after which we assume the computer slept (lid closed).</summary>
    private static readonly TimeSpan SleepGap = TimeSpan.FromMinutes(30);
    /// <summary>Ticks run every second — a bigger gap means the computer slept in between. A lock
    /// reported only after such a gap (lid closed right after locking, the event delivered on
    /// resume) happened at the latest at the last tick before the sleep.</summary>
    private static readonly TimeSpan LockTickGap = TimeSpan.FromSeconds(5);
    /// <summary>The day (dayKey) whose work-day-start reminder is done with — shown, or the
    /// day got started meanwhile. Kept in memory: after an app restart the launch reminder
    /// takes over the role anyway.</summary>
    private string? _workdayReminderDayKey;
    /// <summary>"Podsjeti za …" — when the snoozed reminder is due. Kept in memory: after an app
    /// restart the launch reminder pops up anyway (that's also a return to the computer).</summary>
    private DateTime? _reminderSnoozedUntil;
    /// <summary>During the snooze the screen was locked or the computer slept — coming back to the
    /// computer shows the reminder right away instead of waiting for the set time.</summary>
    private bool _reminderSnoozeAway;
    /// <summary>After a wake the return counts only after a few seconds — the lock event may arrive
    /// only after the resume, and the reminder must not pop up under the lock screen.</summary>
    private DateTime? _reminderReturnNotBefore;
    private readonly UpdatePopupController _updatePopup = new();
    /// <summary>First new-version check shortly after launch (so the app settles), then once a
    /// day; after a failed one (no network) again in an hour.</summary>
    private DateTime _nextUpdateCheckAt = DateTime.Now.AddSeconds(15);
    private bool _updateCheckInFlight;
    /// <summary>A new version whose pop-up waits for the prompt/reminder to go away.</summary>
    private AvailableUpdate? _pendingUpdatePopup;
    /// <summary>End of the final prompt's period while the day waits for the last answer — saved
    /// with the session.</summary>
    private DateTime? _finalEnd;
    /// <summary>The state last written to session.json (null = no file).</summary>
    private SavedSession? _savedSession;
    /// <summary>While the chosen log folder isn't available — when to check again whether it's back.</summary>
    private DateTime _nextLogFolderCheckAt = DateTime.MinValue;
    /// <summary>The interrupted session has been restored — until then a tick does nothing, so it
    /// doesn't overwrite session.json or offer a reminder before the session continues.</summary>
    private bool _launched;
    private bool _disposed;
    /// <summary>Hidden control used to marshal background-thread callbacks (SessionSwitch)
    /// back onto the UI thread.</summary>
    private readonly Control _marshal = new();

    /// <summary>Set by the view layer — opens the "Pregled dana" window on the given day (the end
    /// of the day opens it on the day just closed — yesterday after a final prompt left overnight,
    /// not today's empty day).</summary>
    public Action<DateTime> OpenSummary { get; set; } = _ => { };
    /// <summary>Quits the app (the tray context's Quit) — after an update has started the new version.</summary>
    public Action QuitApp { get; set; } = () => { };

    public double Interval => Settings.IntervalMinutes * 60.0;
    public bool IsPromptVisible => _prompt.IsVisible;

    public TrackerEngine()
    {
        Settings = Store.LoadSettings();
        History = Store.LoadHistory();
        CurrentDayKey = Store.DayKey(DateTime.Now);
        OpenLogFolder();

        // The setting and the real autostart can drift apart (the .exe moved or a new version
        // downloaded elsewhere, a copied settings.json, turned off in Task Manager) — so every
        // launch brings the autostart in line with the setting.
        LaunchAtLoginStatus = LaunchAtLogin.Sync(Settings.LaunchAtLogin);

        _ = _marshal.Handle; // force handle creation on the UI thread
        _session.Changed += OnSessionChanged;
        _session.PowerChanged += OnPowerChanged;

        _timer = new WinFormsTimer { Interval = 1000 };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        // Short delay so the app settles (tray icon, screens) before the pop-up.
        var startupDelay = new WinFormsTimer { Interval = 1000 };
        startupDelay.Tick += (_, _) =>
        {
            startupDelay.Stop();
            startupDelay.Dispose();
            Launch();
        };
        startupDelay.Start();
    }

    /// <summary>After launch: continue tracking that switching the computer off interrupted, and if
    /// there is none — the start-of-day reminder.</summary>
    private void Launch()
    {
        _launched = true;
        RestoreSession(DateTime.Now);
        ShowStartupReminderIfNeeded();
    }

    /// <summary>Launch reminder — only if enabled, the day isn't started yet (so tracking doesn't
    /// get forgotten) and the work hours are on. Before the work day starts it stays quiet — it
    /// pops up at the set time (CheckWorkdayStart).</summary>
    public void ShowStartupReminderIfNeeded()
    {
        var now = DateTime.Now;
        if (!Settings.ShowStartupReminder || IsTracking || _prompt.IsVisible || IsStartReminderMuted(now)) return;
        if (IsSkippedWeekend(now) || IsBeforeWorkday(now) || IsAfterWorkday(now)) return;
        PresentStartReminder(now);
    }

    // MARK: - Controls

    /// <summary><paramref name="backfillFrom"/> (from the work-day-start reminder) moves the
    /// start of tracking back — a prompt right away asks about the morning's finished blocks, e.g.
    /// 8:30–9:45 for a start at 9:52 (the current block 9:45–10:00 goes to the next prompt).</summary>
    public void Start(DateTime? backfillFrom = null)
    {
        var now = DateTime.Now;
        CurrentDayKey = Store.DayKey(now);
        Entries = Store.LoadDay(CurrentDayKey);
        _sessionStart = now;
        _workdayReminderDayKey = CurrentDayKey;
        _startupReminder.Close();
        // A manual Start cancels both the snooze and "Ne prikazuj danas".
        ClearReminderSnooze();
        if (!string.IsNullOrEmpty(Settings.StartReminderMutedDay)) MutateSettings(s => s.StartReminderMutedDay = "");

        // The backfill only counts inside today — a safety rail so the start can never land in
        // yesterday (the first prompt would then ask about a 25 h period).
        var backfill = backfillFrom;
        if (backfill != null && Store.DayKey(backfill.Value) != CurrentDayKey) backfill = null;

        // Track from the start of the current interval (e.g. start at 9:56 with 15 min → from 9:45).
        // If an entry already exists past that, begin at the last entry's end — when backfilling
        // so the rest of the morning gets filled in, otherwise at the current 5-min block (to
        // avoid a duplicate record).
        var coverFrom = backfill ?? GridFloor(now, Interval);
        if (Entries.Count > 0)
        {
            // An entry entered in advance (ending after now) doesn't count — the first prompt covers it.
            var latestEnd = Entries.Select(e => e.End).Where(end => end <= now).DefaultIfEmpty(DateTime.MinValue).Max();
            if (latestEnd > coverFrom)
                coverFrom = backfill == null ? Max(GridFloor(now, 300), latestEnd) : latestEnd;
        }
        _lastCovered = Min(coverFrom, now);
        PauseUntil = null;
        _pausedSince = null;
        AwaitingReturnSince = null;
        _activePromptEnd = null;
        _carriedSpans.Clear();
        _pendingReturn = null;
        AwaitingFinalAnswer = false;
        _finalEnd = null;
        NextPromptAt = AlignedNextPrompt(now);
        _autoStopWarningShown = false;
        AutoStopAt = NextAutoStop(now);
        IsTracking = true;
        PersistSession();
        if (backfill != null)
            PromptPastBlocks(now, $"Nadoknada — na čemu si radio od {Fmt.Hhmm(_lastCovered)}?");
        RaiseChanged();
    }

    /// <summary>Asks right away about the finished blocks from _lastCovered to the start of the
    /// current block (a backfill after starting from an earlier time, continuing after the computer
    /// was off). The current block goes to the next prompt — if this one lives to its boundary, its
    /// period just grows.</summary>
    private void PromptPastBlocks(DateTime now, string note)
    {
        var blockStart = GridFloor(now, Interval);
        AbsorbManualEntries(blockStart);
        if ((blockStart - _lastCovered).TotalSeconds <= 60) return;
        _activePromptEnd = blockStart;
        Show(new PromptRequest { Start = _lastCovered, End = blockStart, Note = note, AllowSnooze = false });
    }

    public void Stop()
    {
        var now = DateTime.Now;
        // Stopping in the last minute before the auto-stop (from the warning or the tray menu)
        // still records the period up to the scheduled time — otherwise the day ends a minute
        // before the setting (e.g. 16:59:46 instead of 17:00).
        if (AutoStopAt is DateTime scheduled && scheduled > now && (scheduled - now).TotalSeconds <= AutoStopLead)
            Stop(scheduled);
        else
            Stop(now);
    }

    /// <summary><paramref name="endTime"/> is the end of the last period — for an automatic
    /// stop that's the scheduled time, not the moment the final prompt gets answered (which
    /// may well be the next morning). <paramref name="note"/> replaces the final prompt's default
    /// message.</summary>
    private void Stop(DateTime endTime, string? note = null)
    {
        if (!IsTracking || AwaitingFinalAnswer) return;
        var now = DateTime.Now;
        CancelAutoStop();
        if (PauseUntil != null) EndManualPause(endTime);
        _prompt.Close();
        _activePromptEnd = null;
        SettlePendingReturn();
        AbsorbManualEntries(endTime);

        var periodStart = _lastCovered;
        var periodEnd = endTime;
        // If the user is away (idle / locked screen), record the absence as a pause and ask
        // only about the work up to the moment they left — otherwise the whole absence would
        // end up as "work".
        if (AwaitingReturnSince is DateTime gapStart)
        {
            AwaitingReturnSince = null;
            var pauseStart = Max(gapStart, periodStart);
            if (endTime > pauseStart)
                Record(pauseStart, endTime, "Pauza (odsutnost)", EntryKind.Pause);
            periodEnd = pauseStart;
            _lastCovered = Max(_lastCovered, endTime);
        }

        bool hasPeriod = (periodEnd - periodStart).TotalSeconds > 60;
        if (hasPeriod || _carriedSpans.Count > 0)
        {
            // A prompt that stayed up overnight (laptop closed) gets answered tomorrow, while its
            // period was cut at the end of its own day — say so, or the entry looks wrong.
            bool overnight = Store.DayKey(endTime) != Store.DayKey(now);
            AwaitingFinalAnswer = true;
            _finalEnd = endTime;
            Show(new PromptRequest
            {
                Start = periodStart,
                // A prompt hanging only because of skipped rows has no period of its own.
                End = hasPeriod ? periodEnd : periodStart,
                IsFinal = true,
                Note = note ?? (overnight
                    ? $"Prompt je prenoćio — period je odrezan na kraj radnog dana ({Fmt.Hhmm(endTime)})."
                    : "Kraj dana — što si radio u zadnjem periodu?"),
                AllowSnooze = false
            });
            RaiseChanged();
        }
        else
        {
            FinalizeStop();
        }
    }

    private void FinalizeStop()
    {
        IsTracking = false;
        AwaitingFinalAnswer = false;
        _finalEnd = null;
        _carriedSpans.Clear();
        _pendingReturn = null;
        CancelAutoStop();
        NextPromptAt = null;
        _sessionStart = null;
        AwaitingReturnSince = null;
        PersistDay();
        PersistSession();
        RaiseChanged();
        OpenSummary(DateTime.TryParseExact(CurrentDayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var sessionDay) ? sessionDay : DateTime.Now);
    }

    public void Pause(int? minutes)
    {
        // While the final answer is pending the day is already closed — a pause would close the
        // final prompt and leave AwaitingFinalAnswer on for good (tracking gets stuck).
        if (!IsTracking || AwaitingFinalAnswer || PauseUntil != null) return;
        var now = DateTime.Now;
        _pausedSince = now;
        PauseUntil = minutes is int m ? now.AddMinutes(m) : DateTime.MaxValue;
        _prompt.Close();
        _activePromptEnd = null;
        SettlePendingReturn();
        bool hasPeriod = (now - _lastCovered).TotalSeconds > 60;
        if (hasPeriod || _carriedSpans.Count > 0)
        {
            Show(new PromptRequest
            {
                Start = _lastCovered,
                End = hasPeriod ? now : _lastCovered,
                Note = "Prije pauze — na čemu si radio?",
                AllowSnooze = false
            });
        }
        RaiseChanged();
    }

    public void Resume()
    {
        if (PauseUntil == null) return;
        EndManualPause(DateTime.Now);
    }

    /// <summary>A manually triggered prompt ("Zapiši sada") — asks about the period from the last
    /// record until now and offers the "nastavljam s" field, so the next prompt starts with that
    /// prefill. The prompting rhythm stays untouched: <see cref="NextPromptAt"/> doesn't move, and
    /// if the prompt outlives an interval boundary its period is simply extended (like a regular
    /// prompt's).</summary>
    public void ManualPrompt()
    {
        if (!CanPromptNow) return;
        if (_prompt.IsVisible)
        {
            _prompt.Focus();
            return;
        }
        var now = DateTime.Now;
        _activePromptEnd = now;
        Show(new PromptRequest
        {
            Start = _lastCovered,
            End = now,
            IsManual = true,
            Note = "Ručni zapis — spremi period do sada, pa (ako želiš) upiši čime nastavljaš.",
            AllowSnooze = false
        });
    }

    /// <summary>Brings the final prompt back to the front — "Otvori zadnji zapis" in the popover
    /// while the day waits for its last answer.</summary>
    public void FocusFinalPrompt()
    {
        if (!AwaitingFinalAnswer || !_prompt.IsVisible) return;
        _prompt.Focus();
    }

    /// <summary>Whether "Zapiši sada" currently makes sense (the popover hides it otherwise).</summary>
    public bool CanPromptNow
        => IsTracking && !AwaitingFinalAnswer && PauseUntil == null && AwaitingReturnSince == null;

    public void Snooze(int minutes)
    {
        _prompt.Close();
        _activePromptEnd = null;
        // Snap to the 5-min grid so periods (and durations) stay aligned.
        var target = SnapToGrid(DateTime.Now.AddMinutes(minutes));
        NextPromptAt = Max(target, DateTime.Now.AddSeconds(60));
        RaiseChanged();
    }

    /// <summary>Nearest point on the 5-min grid (e.g. 10:17:40 → 10:20).</summary>
    private static DateTime SnapToGrid(DateTime date)
    {
        var hourStart = HourStart(date);
        const double step = 300;
        double offset = Math.Round((date - hourStart).TotalSeconds / step) * step;
        return hourStart.AddSeconds(offset);
    }

    /// <summary>Start of the grid block containing <paramref name="date"/> (e.g. 9:56 with step 900 → 9:45).</summary>
    private static DateTime GridFloor(DateTime date, double step)
    {
        var hourStart = HourStart(date);
        double elapsed = (date - hourStart).TotalSeconds;
        return hourStart.AddSeconds(Math.Floor(elapsed / step) * step);
    }

    /// <summary>Deletes one or more entries — a merged row in the chronological view covers
    /// several entries.</summary>
    public void DeleteEntries(IEnumerable<Guid> ids, string dayKey)
    {
        var set = ids.ToHashSet();
        if (dayKey == CurrentDayKey)
        {
            Entries.RemoveAll(e => set.Contains(e.Id));
            PersistDay();
            RaiseChanged();
        }
        else
        {
            var day = Store.LoadDay(dayKey);
            day.RemoveAll(e => set.Contains(e.Id));
            Store.SaveDay(dayKey, day);
            RaiseChanged();
        }
    }

    /// <summary>Corrects the entry (or entries) behind one row of the chronological view. If the
    /// times are unchanged, only the text and kind of every block in the row change (a merged row
    /// stays merged). If the times changed, the row becomes a <b>single</b> entry — the new range
    /// can't be split along the old block boundaries in any meaningful way — and the overlapping
    /// part of other entries is cut away.</summary>
    public void UpdateEntries(
        ChronoRow row, string dayKey, string text, DateTime start, DateTime end, EntryKind kind)
    {
        string clean = text.Trim();
        if (clean.Length == 0 || end <= start) return;
        var ids = row.Ids.ToHashSet();
        bool timesChanged = Math.Abs((start - row.Start).TotalSeconds) > 1
            || Math.Abs((end - row.End).TotalSeconds) > 1;

        void Apply(List<Entry> day)
        {
            if (timesChanged)
            {
                day.RemoveAll(e => ids.Contains(e.Id));
                Summarize.Carve(day, start, end);
                day.Add(new Entry(start, end, clean, kind) { Id = row.Ids[0] });
            }
            else
            {
                foreach (var e in day.Where(e => ids.Contains(e.Id)))
                {
                    e.Text = clean;
                    e.Kind = kind;
                }
            }
            day.Sort((a, b) => a.Start.CompareTo(b.Start));
        }

        if (dayKey == CurrentDayKey)
        {
            Apply(Entries);
            Store.SaveDay(CurrentDayKey, Entries);
            AbsorbManualEntries();
        }
        else
        {
            var day = Store.LoadDay(dayKey);
            Apply(day);
            Store.SaveDay(dayKey, day);
        }
        // History (the next prompt's prefill) follows the current day only — fixing
        // yesterday's entry mustn't become the suggestion for what you're doing now.
        if (kind == EntryKind.Work && clean != row.Text && dayKey == CurrentDayKey)
            PushHistory(clean);
        RaiseChanged();
    }

    /// <summary>An entry added by hand from the chronological view (e.g. filling a gap). The
    /// overlapping part of existing entries is cut away — the new entry takes precedence.</summary>
    public void AddEntry(string dayKey, string text, DateTime start, DateTime end, EntryKind kind)
    {
        string clean = text.Trim();
        if (clean.Length == 0 || end <= start) return;

        void Apply(List<Entry> day)
        {
            Summarize.Carve(day, start, end);
            day.Add(new Entry(start, end, clean, kind));
            day.Sort((a, b) => a.Start.CompareTo(b.Start));
        }

        if (dayKey == CurrentDayKey)
        {
            Apply(Entries);
            Store.SaveDay(CurrentDayKey, Entries);
            AbsorbManualEntries();
        }
        else
        {
            var day = Store.LoadDay(dayKey);
            Apply(day);
            Store.SaveDay(dayKey, day);
        }
        if (kind == EntryKind.Work && dayKey == CurrentDayKey) PushHistory(clean);
        RaiseChanged();
    }

    /// <summary>Next prompt aligned to the hour (e.g. 15 min → :00, :15, :30, :45).
    /// An interval that doesn't divide the hour (20, 45) resets each full hour.</summary>
    private DateTime AlignedNextPrompt(DateTime date)
    {
        var hourStart = HourStart(date);
        double elapsed = (date - hourStart).TotalSeconds;
        var next = hourStart.AddSeconds((Math.Floor(elapsed / Interval) + 1) * Interval);
        var nextHour = hourStart.AddSeconds(3600);
        return Min(next, nextHour);
    }

    // MARK: - Automatic stop

    /// <summary>Next stop at the configured time of day; if that time has already passed
    /// today, it's scheduled for tomorrow (e.g. start at 20:00 with auto-stop 16:00).</summary>
    private DateTime? NextAutoStop(DateTime after)
    {
        if (!Settings.AutoStopEnabled) return null;
        int hour = Math.Clamp(Settings.AutoStopHour, 0, 23);
        int minute = Math.Clamp(Settings.AutoStopMinute, 0, 59);
        var target = new DateTime(after.Year, after.Month, after.Day, hour, minute, 0, after.Kind);
        return target > after ? target : target.AddDays(1);
    }

    private void CancelAutoStop()
    {
        AutoStopAt = null;
        _autoStopWarningShown = false;
        _autoStopWarning.Close();
    }

    /// <summary>Extend today's stop — counted from the scheduled time (16:00 + 30 → 16:30).
    /// The setting is untouched, so tomorrow the configured time applies again.</summary>
    public void ExtendAutoStop(int minutes)
    {
        if (AutoStopAt is not DateTime current) return;
        _autoStopWarning.Close();
        _autoStopWarningShown = false;
        AutoStopAt = Max(current, DateTime.Now).AddMinutes(minutes);
        RaiseChanged();
    }

    /// <summary>End of the work day for a session that stayed up overnight — null while the
    /// session is still inside its own day.
    ///
    /// The laptop gets closed with a prompt open and the answer comes tomorrow: without this rail
    /// the period would run all night and end up as a multi-hour entry dated yesterday. The cut is
    /// the time from the "Automatsko zaustavljanje" section on the session's day, and work already
    /// recorded past it (extensions from the warning, or the auto-stop being off) is respected.</summary>
    private DateTime? OvernightCutoff(DateTime now)
    {
        if (Store.DayKey(now) == CurrentDayKey) return null;
        // A session that legitimately crosses into the new day (start at 20:00 with auto-stop at
        // 16:00 → the stop is scheduled for tomorrow) isn't interrupted — while the computer is
        // running; sleeping across midnight is caught in Tick (SleepGap).
        if (Settings.AutoStopEnabled && AutoStopAt is DateTime stopAt && stopAt > now) return null;
        return SessionDayCutoff();
    }

    /// <summary>The end of the work day on the session's day — see OvernightCutoff; a session the
    /// computer being switched off interrupted uses it too.</summary>
    private DateTime? SessionDayCutoff()
    {
        if (!DateTime.TryParseExact(CurrentDayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var sessionDay))
            return null;
        int hour = Math.Clamp(Settings.AutoStopHour, 0, 23);
        int minute = Math.Clamp(Settings.AutoStopMinute, 0, 59);
        var configured = new DateTime(
            sessionDay.Year, sessionDay.Month, sessionDay.Day, hour, minute, 0, DateTimeKind.Local);
        // Work recorded past the configured time too (auto-stop off, work after midnight) isn't
        // moved backwards — such a day closes at its own boundary, midnight.
        if (configured > _lastCovered) return configured;
        var dayEnd = new DateTime(
            sessionDay.Year, sessionDay.Month, sessionDay.Day, 0, 0, 0, DateTimeKind.Local).AddDays(1);
        return Max(dayEnd, _lastCovered);
    }

    private void ShowAutoStopWarning(DateTime stopAt)
    {
        _autoStopWarningShown = true;
        _updatePopup.Close();
        if (Settings.SoundEnabled) SystemSounds.Asterisk.Play();
        _autoStopWarning.Show(stopAt, AutoStopLead,
            onExtend: ExtendAutoStop,
            onStopNow: Stop,
            onDismiss: () => { });
    }

    // MARK: - Start of the work day

    /// <summary>Start of the work day on <paramref name="date"/> (null when the reminder is off).</summary>
    private DateTime? WorkdayStart(DateTime date)
    {
        if (!Settings.WorkdayStartEnabled) return null;
        int hour = Math.Clamp(Settings.WorkdayStartHour, 0, 23);
        int minute = Math.Clamp(Settings.WorkdayStartMinute, 0, 59);
        return new DateTime(date.Year, date.Month, date.Day, hour, minute, 0, date.Kind);
    }

    /// <summary>Saturday or Sunday with "Preskoči vikende" on — no reminder pops up then.
    /// Fixed Sat/Sun on every port (macOS deliberately doesn't use the region-dependent
    /// <c>isDateInWeekend</c>), so all three behave the same.</summary>
    private bool IsSkippedWeekend(DateTime date)
        => Settings.SkipWeekendReminders
            && date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    /// <summary>The work day is over — the auto-stop time (end of the work day) has passed. No
    /// reminder pops up then: switching the computer on or waking the laptop in the evening isn't
    /// the start of a work day. Without auto-stop there's no set end, and an auto-stop before the
    /// start of the work day (work past midnight) doesn't bound the day — no limit in either case.</summary>
    private bool IsAfterWorkday(DateTime date)
        => Settings.AutoStopEnabled && WorkdayBounded && date.Hour * 60 + date.Minute >= AutoStopMinuteOfDay;

    /// <summary>The work day hasn't started yet — switching the computer on at 7:45 with the day
    /// starting at 8:30 offers no start, the reminder pops up only at 8:30. Same as IsAfterWorkday:
    /// work past midnight (auto-stop before the start of the work day) isn't bounded.</summary>
    private bool IsBeforeWorkday(DateTime date)
    {
        if (WorkdayStart(date) is not DateTime start) return false;
        if (Settings.AutoStopEnabled && !WorkdayBounded) return false;
        return date < start;
    }

    /// <summary>The end of the work day (auto-stop) is after its start — the day doesn't cross
    /// midnight.</summary>
    private bool WorkdayBounded
        => AutoStopMinuteOfDay > Math.Clamp(Settings.WorkdayStartHour, 0, 23) * 60 + Math.Clamp(Settings.WorkdayStartMinute, 0, 59);

    private int AutoStopMinuteOfDay
        => Math.Clamp(Settings.AutoStopHour, 0, 23) * 60 + Math.Clamp(Settings.AutoStopMinute, 0, 59);

    /// <summary>The time the reminder offers to backfill from ("Start od 8:30") — null when the
    /// option is off, when the work day hasn't started yet, or when not even one whole interval has
    /// passed, so the backfill wouldn't differ from starting now. What's already recorded today
    /// (e.g. the morning before a manual Stop) isn't offered again — then the start is the end of
    /// the last entry.</summary>
    private DateTime? BackfillStart(DateTime now)
    {
        if (!Settings.WorkdayStartBackfillEnabled) return null;
        if (WorkdayStart(now) is not DateTime workday) return null;
        var start = workday;
        if (CurrentDayKey == Store.DayKey(now) && Entries.Count > 0)
            start = Max(start, Entries.Select(e => e.End).Where(end => end <= now).DefaultIfEmpty(start).Max());
        return start < GridFloor(now, Interval) ? start : null;
    }

    /// <summary>The times the reminder's ‹ › step the start through: from the start of the work
    /// day, then along the interval grid, and the last one is the start of the current
    /// interval — where a start without backfill begins too, so a separate "from now" isn't needed
    /// (at 9:42 with 15 min: 8:30 … 9:15, 9:30). Empty → no backfill.</summary>
    private List<DateTime> BackfillOptions(DateTime now)
    {
        var options = new List<DateTime>();
        if (BackfillStart(now) is not DateTime start) return options;
        var current = GridFloor(now, Interval);
        options.Add(start);
        // A start off the grid (today's last entry ending at 12:03) continues along the grid (12:15 …).
        for (var t = GridFloor(start, Interval).AddSeconds(Interval); t < current; t = t.AddSeconds(Interval))
            options.Add(t);
        options.Add(current);
        return options;
    }

    /// <summary>The reminder at the set time: pops up when the work day begins, or — if the
    /// computer was asleep then — as soon as it wakes and is unlocked (the timer keeps ticking
    /// after a resume, so the next tick catches it). Fires once a day.</summary>
    private void CheckWorkdayStart(DateTime now)
    {
        if (!Settings.WorkdayStartEnabled || IsTracking || _session.IsLocked) return;
        // A snoozed reminder pops up at its own time (CheckSnoozedReminder), and a muted day has no
        // reminder.
        if (_reminderSnoozedUntil != null || IsStartReminderMuted(now)) return;
        if (_prompt.IsVisible || IsSkippedWeekend(now) || IsAfterWorkday(now)) return;
        if (WorkdayStart(now) is not DateTime start || now < start) return;

        // An open reminder waits for an answer as long as it takes, so it may be from yesterday
        // (it stayed up overnight) or from before the work day started, when the backfill wasn't
        // on offer yet. It carries a stale title and offer, and it also blocks today's reminder —
        // replace it with a fresh one; if it isn't stale, leave it alone.
        bool playSound = Settings.SoundEnabled;
        if (_startupReminder.IsVisible)
        {
            var shownAt = _startupReminder.ShownAt ?? DateTime.MinValue;
            bool fromPreviousDay = Store.DayKey(shownAt) != Store.DayKey(now);
            bool backfillAppeared = _startupReminder.ShownBackfillFrom == null && BackfillStart(now) != null;
            if (!fromPreviousDay && !backfillAppeared) return;
            // A window from today is already on screen and its sound has played — only its offer
            // changes, so it goes without a sound.
            if (!fromPreviousDay) playSound = false;
            _startupReminder.Close();
        }
        else if (_workdayReminderDayKey == Store.DayKey(now)) return;
        // Unlike the launch reminder, this one easily pops up while you're away from the screen
        // (e.g. the moment the laptop wakes), so it comes with a sound.
        if (playSound) SystemSounds.Asterisk.Play();
        PresentStartReminder(now);
    }

    /// <summary>An open reminder with a backfill gets a fresh offer of starts when a new interval
    /// begins — see <see cref="StartupReminderController.UpdateStartOptions"/>. A window left up
    /// overnight carries yesterday's title, so it's left alone (CheckWorkdayStart replaces it).</summary>
    private void RefreshStartReminderOptions(DateTime now)
    {
        if (!_startupReminder.IsVisible || _startupReminder.ShownBackfillFrom == null) return;
        if (_startupReminder.ShownAt is not DateTime shownAt || Store.DayKey(shownAt) != Store.DayKey(now)) return;
        _startupReminder.UpdateStartOptions(BackfillOptions(now));
    }

    /// <summary>Shared pop-up for both reminders (app launch and start of the work day).</summary>
    private void PresentStartReminder(DateTime now)
    {
        // A reminder shown before the work day starts doesn't use up today's slot — it still pops
        // up at the set time (e.g. launch at 7:00 with a work day starting at 8:30).
        if (WorkdayStart(now) is DateTime start && now >= start)
            _workdayReminderDayKey = Store.DayKey(now);
        _updatePopup.Close();
        _startupReminder.Show(Fmt.DayTitle(now), BackfillOptions(now),
            snoozeLimit: SnoozeLimit,
            nextReminderNote: NextReminderNote,
            // If the window stayed up overnight the chosen time is yesterday's — Start() drops it
            // and starts from now, so the day never begins yesterday.
            onStart: from => Start(from),
            onSnooze: SnoozeStartReminder,
            onMuteToday: MuteStartReminderToday);
    }

    /// <summary>The reminder closed without a Start — if the work day has already started, today's
    /// reminder at the set time is done with (from then on the snooze or the muted day applies).
    /// Otherwise a reminder opened before the work day started (launch at 7:50, work day at 8:00)
    /// and closed after it would pop up again right away, with a sound.</summary>
    private void StartReminderDismissed()
    {
        var now = DateTime.Now;
        if (WorkdayStart(now) is DateTime start && now >= start)
            _workdayReminderDayKey = Store.DayKey(now);
    }

    // MARK: - Reminder snooze

    /// <summary>"Podsjeti za …" (and Esc) — the reminder shows again after
    /// <paramref name="duration"/>, or earlier if the user comes back to the computer meanwhile
    /// (CheckSnoozedReminder). null = no snooze on offer any more (the end of the work day is too
    /// close), so the window just closes.</summary>
    private void SnoozeStartReminder(TimeSpan? duration)
    {
        StartReminderDismissed();
        ClearReminderSnooze();
        if (duration is TimeSpan d) _reminderSnoozedUntil = DateTime.Now + d;
    }

    /// <summary>"Ne prikazuj danas" — until the end of the day no start-of-day reminder pops up,
    /// not even after an app restart. Cancelled by Start or "Poništi" in the menu.</summary>
    private void MuteStartReminderToday()
    {
        StartReminderDismissed();
        ClearReminderSnooze();
        MutateSettings(s => s.StartReminderMutedDay = Store.DayKey(DateTime.Now));
    }

    /// <summary>"Poništi" in the menu — brings today's reminders back, but doesn't show the pop-up
    /// right away. If the app was restarted meanwhile, today's slot isn't marked as done, so
    /// without StartReminderDismissed the reminder would pop up on the very next tick.</summary>
    public void UnmuteStartReminder()
    {
        StartReminderDismissed();
        MutateSettings(s => s.StartReminderMutedDay = "");
    }

    public bool IsStartReminderMutedToday => IsStartReminderMuted(DateTime.Now);

    private bool IsStartReminderMuted(DateTime date) => Settings.StartReminderMutedDay == Store.DayKey(date);

    private void ClearReminderSnooze()
    {
        _reminderSnoozedUntil = null;
        _reminderSnoozeAway = false;
    }

    /// <summary>A snoozed reminder pops up at the set time or as soon as the user comes back to the
    /// computer (unlock or wake after a lock/sleep during the snooze) — whichever comes first. If
    /// the screen is locked then, it waits for the unlock.</summary>
    private void CheckSnoozedReminder(DateTime now)
    {
        if (_reminderSnoozedUntil is not DateTime until) return;
        // The snooze holds only for the day it was set on; tracking or reminders switched off
        // cancel it.
        if (IsTracking || IsStartReminderMuted(now) || Store.DayKey(now) != Store.DayKey(until)
            || !(Settings.ShowStartupReminder || Settings.WorkdayStartEnabled))
        {
            ClearReminderSnooze();
            return;
        }
        bool returned = _reminderSnoozeAway && !_session.IsLocked
            && now >= (_reminderReturnNotBefore ?? DateTime.MinValue)
            && IdleMonitor.IdleSeconds() < 5;
        if (now < until && !returned) return;
        if (_session.IsLocked || _prompt.IsVisible || _startupReminder.IsVisible) return;
        ClearReminderSnooze();
        if (IsSkippedWeekend(now) || IsAfterWorkday(now)) return;
        if (Settings.SoundEnabled) SystemSounds.Asterisk.Play();
        PresentStartReminder(now);
    }

    /// <summary>The latest time the snooze may reach: the end of the work day (auto-stop), and
    /// without it midnight — after that the reminder doesn't pop up anyway.</summary>
    private DateTime SnoozeLimit(DateTime now)
    {
        var midnight = now.Date.AddDays(1);
        if (!Settings.AutoStopEnabled || !WorkdayBounded) return midnight;
        return now.Date.AddMinutes(AutoStopMinuteOfDay);
    }

    /// <summary>The text next to "Ne prikazuj danas": "sljedeći put sutra u 08:30" (on Friday with
    /// weekends skipped "u ponedjeljak"). Without the reminder at the set time tomorrow's pops up
    /// at launch, so there's no time.</summary>
    private string NextReminderNote(DateTime now)
    {
        var day = ReminderSnooze.NextReminderDay(now, Settings.SkipWeekendReminders);
        string when = day == now.Date.AddDays(1) ? "sutra" : $"u {ReminderSnooze.WeekdayAccusative(day)}";
        return WorkdayStart(day) is DateTime start ? $"sljedeći put {when} u {Fmt.Hhmm(start)}" : $"sljedeći put {when}";
    }

    // MARK: - Interrupted session

    /// <summary>Tracking state in session.json — written only when it changes, deleted when
    /// tracking stops.</summary>
    private void PersistSession()
    {
        var current = IsTracking ? new SavedSession
        {
            AutoStopAt = AutoStopAt,
            Carried = _carriedSpans.ToList(),
            DayKey = CurrentDayKey,
            FinalEnd = AwaitingFinalAnswer ? _finalEnd : null,
            LastCovered = _lastCovered,
        } : null;
        if (current == null ? _savedSession == null : current.SameAs(_savedSession)) return;
        _savedSession = current;
        Store.SaveSession(current);
    }

    /// <summary>Tracking interrupted by switching the computer off (or quitting the app). If the
    /// same day's work hours are still on, tracking simply continues and asks about the missed time
    /// right away. If the end of the work day has passed meanwhile, the day closes at the end of the
    /// work day and the final prompt asks about the blocks since the last entry — as if the computer
    /// had been on.</summary>
    private void RestoreSession(DateTime now)
    {
        if (Store.LoadSession() is not SavedSession saved) return;
        // A session "from the future" (the clock was set back meanwhile) isn't continued.
        if (string.CompareOrdinal(saved.DayKey, Store.DayKey(now)) > 0 || saved.LastCovered > now)
        {
            Store.SaveSession(null);
            return;
        }
        _savedSession = saved;
        CurrentDayKey = saved.DayKey;
        Entries = Store.LoadDay(saved.DayKey);
        _lastCovered = saved.LastCovered;
        _carriedSpans.Clear();
        _carriedSpans.AddRange(saved.Carried);
        AutoStopAt = saved.AutoStopAt;
        _sessionStart = saved.LastCovered;
        IsTracking = true;
        RaiseChanged();

        if (saved.FinalEnd is DateTime finalEnd)
        {
            // The day was closed with the final prompt unanswered — ask again.
            Stop(finalEnd);
            return;
        }
        string OffNote(DateTime end)
        {
            string day = Store.DayKey(end) == Store.DayKey(now) ? "" : $" ({Fmt.DayTitle(end)})";
            return $"Računalo je bilo ugašeno — tracking je zaustavljen u {Fmt.Hhmm(end)}{day}. Što si radio od zadnjeg zapisa?";
        }
        if (saved.DayKey != Store.DayKey(now))
        {
            // A session from some past day: the end is its scheduled stop if that fell on the same
            // day, otherwise the end of the work day from the settings (as for a prompt left overnight).
            var end = saved.AutoStopAt is DateTime scheduled && Store.DayKey(scheduled) == saved.DayKey
                ? scheduled
                : SessionDayCutoff() ?? _lastCovered;
            Stop(end, OffNote(end));
            return;
        }
        if (AutoStopAt is DateTime stopAt && now >= stopAt)
        {
            Stop(stopAt, OffNote(stopAt));
            return;
        }
        // The work hours are still on — tracking goes on.
        _workdayReminderDayKey = CurrentDayKey;
        NextPromptAt = AlignedNextPrompt(now);
        string reason = Updater.LaunchedAfterUpdate ? "Aplikacija je ažurirana" : "Računalo je bilo ugašeno";
        PromptPastBlocks(now, $"{reason} — tracking se nastavlja. Na čemu si radio od {Fmt.Hhmm(_lastCovered)}?");
        RaiseChanged();
    }

    // MARK: - New version

    private void CheckForUpdateIfDue(DateTime now)
    {
        if (!Settings.UpdateCheckEnabled || _updateCheckInFlight || now < _nextUpdateCheckAt) return;
        CheckForUpdate();
    }

    /// <summary>Asks GitHub for the latest release — from the tick loop and manually ("Provjeri
    /// sada" in the settings).</summary>
    public void CheckForUpdate()
    {
        if (_updateCheckInFlight) return;
        if (UpdateChecker.CurrentVersion is not string current)
        {
            UpdateStatus = "Verzija nije poznata.";
            _nextUpdateCheckAt = DateTime.MaxValue;
            RaiseChanged();
            return;
        }
        _updateCheckInFlight = true;
        UpdateStatus = "Provjeravam…";
        RaiseChanged();
        RunUpdateCheck(current);
    }

    /// <summary>The request runs off the UI thread; its result is handled back on it. async void,
    /// so nothing may escape — an unhandled exception here would take the whole app down.</summary>
    private async void RunUpdateCheck(string current)
    {
        try
        {
            AvailableUpdate? latest = null;
            try
            {
                latest = await UpdateChecker.FetchLatestAsync();
            }
            catch (Exception)
            {
                // No network, timeout, rate limit, unexpected JSON — retried in an hour.
            }
            // The await resumes on the UI thread (WinForms SynchronizationContext); the hop is
            // only a safety net in case the check was started without one.
            if (_disposed) return;
            if (_marshal.InvokeRequired)
                _marshal.BeginInvoke(new Action(() => FinishUpdateCheck(latest, current)));
            else
                FinishUpdateCheck(latest, current);
        }
        catch (Exception)
        {
            _updateCheckInFlight = false;
        }
    }

    private void FinishUpdateCheck(AvailableUpdate? latest, string current)
    {
        if (_disposed) return;
        try
        {
            if (latest == null)
            {
                _nextUpdateCheckAt = DateTime.Now.AddHours(1);
                // The check was turned off while the request was in flight.
                if (Settings.UpdateCheckEnabled)
                    UpdateStatus = "Provjera nije uspjela (nema mreže?). Pokušat ću opet za sat.";
            }
            else
            {
                _nextUpdateCheckAt = DateTime.Now.AddHours(24);
                HandleLatest(latest, current);
            }
        }
        catch (Exception)
        {
            // Never let a failure in handling the answer escape onto the message loop.
        }
        finally
        {
            _updateCheckInFlight = false;
        }
        RaiseChanged();
    }

    private void HandleLatest(AvailableUpdate latest, string current)
    {
        // The check was turned off while the request was in flight.
        if (!Settings.UpdateCheckEnabled) return;
        if (!UpdateChecker.IsNewer(latest.Version, current))
        {
            AvailableUpdate = null;
            UpdateStatus = "Imaš najnoviju verziju.";
            return;
        }
        AvailableUpdate = latest;
        UpdateStatus = $"Dostupna je verzija {latest.Version}.";
        if (Settings.UpdateNotifiedVersion != latest.Version)
        {
            _pendingUpdatePopup = latest;
            ShowPendingUpdatePopup();
        }
    }

    /// <summary>The pop-up isn't pushed over the prompt, the reminder or the warning (they share
    /// the screen corners), nor onto a locked screen — it waits for them to go away, and the
    /// tick tries again.</summary>
    private void ShowPendingUpdatePopup()
    {
        if (_pendingUpdatePopup is not { } update || _session.IsLocked || _prompt.IsVisible
            || _startupReminder.IsVisible || _autoStopWarning.IsVisible) return;
        _pendingUpdatePopup = null;
        MutateSettings(s => s.UpdateNotifiedVersion = update.Version);
        _updatePopup.Show(update, UpdateChecker.CurrentVersion ?? "", this);
    }

    /// <summary>"Ažuriraj": downloads the new version, swaps it in, starts it and quits (tracking
    /// resumes in the new instance through RestoreSession). After a failure the same button
    /// leads to the manual download page.</summary>
    public async void InstallUpdate()
    {
        if (AvailableUpdate is not { } update || UpdateInstall.IsBusy) return;
        if (UpdateInstall.IsFailed)
        {
            OpenUpdatePage();
            return;
        }
        UpdateInstall = new UpdateInstallState(UpdateInstallKind.Downloading);
        RaiseChanged();
        // Created on the UI thread, so reports arrive on it.
        var progress = new Progress<double>(fraction =>
        {
            if (_disposed || UpdateInstall.Kind != UpdateInstallKind.Downloading) return;
            UpdateInstall = new UpdateInstallState(UpdateInstallKind.Downloading, fraction);
            RaiseChanged();
        });
        try
        {
            await Updater.InstallAsync(update, progress);
            UpdateInstall = new UpdateInstallState(UpdateInstallKind.Installing);
            RaiseChanged();
            PersistSession();
            QuitApp();
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            UpdateInstall = new UpdateInstallState(UpdateInstallKind.Failed, Message: Updater.Message(ex));
            RaiseChanged();
        }
    }

    /// <summary>The new version's release page — the manual download when updating fails.</summary>
    public void OpenUpdatePage()
    {
        string url = AvailableUpdate?.Url ?? UpdateChecker.LatestReleasePage;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // No default browser — nothing else to do.
        }
    }

    // MARK: - Tick loop

    private void Tick()
    {
        if (!_launched) return;
        var now = DateTime.Now;
        var previousTick = _lastTickAt;
        _lastTickAt = now;
        CheckLogFolder(now);
        PersistSession();
        CheckSnoozedReminder(now);
        CheckWorkdayStart(now);
        RefreshStartReminderOptions(now);
        CheckForUpdateIfDue(now);
        ShowPendingUpdatePopup();
        RollOverIdleDay(now);
        // The day is closed and the final prompt is pending — nothing more gets scheduled.
        if (!IsTracking || AwaitingFinalAnswer) return;

        // A session started after the stop time (the stop is scheduled only for one of the
        // following days) may cross midnight only while the computer is running. If it slept
        // across the day boundary (lid closed in the evening), the day closes at the moment it
        // fell asleep — otherwise the whole night (and the morning until tomorrow's stop) would
        // be work in yesterday's day.
        if (previousTick is DateTime lastTick && now - lastTick >= SleepGap
            && Store.DayKey(now) != CurrentDayKey
            && AutoStopAt is DateTime scheduledStop && Store.DayKey(scheduledStop) != CurrentDayKey)
        {
            Stop(Max(lastTick, _lastCovered));
            return;
        }

        // Before anything else — the auto-stop applies while paused or awaiting a return too.
        if (Settings.AutoStopEnabled && AutoStopAt is DateTime stopAt)
        {
            if (now >= stopAt)
            {
                Stop(stopAt);
                return;
            }
            if (!_autoStopWarningShown && (stopAt - now).TotalSeconds <= AutoStopLead)
                ShowAutoStopWarning(stopAt);
        }

        // The safety rail for a session that stayed up overnight (laptop closed, often with a
        // prompt open): the period must not stretch into the new day.
        if (OvernightCutoff(now) is DateTime cutoff)
        {
            Stop(cutoff);
            return;
        }

        if (PauseUntil is DateTime until)
        {
            if (now >= until) EndManualPause(now);
            return;
        }

        if (AwaitingReturnSince is DateTime gapStart)
        {
            if (!_session.IsLocked && IdleMonitor.IdleSeconds() < 5)
                HandleReturn(gapStart, now);
            return;
        }

        if (_prompt.IsVisible)
        {
            // An unanswered prompt outlived the interval boundary — instead of opening a
            // second prompt, extend the existing one's period (accumulated time).
            if (NextPromptAt is DateTime boundary && now >= boundary && _activePromptEnd != null)
            {
                if (AbsenceStart(now) is DateTime since)
                {
                    // The user walked away from the open prompt (e.g. lunch) — the absence must
                    // not be added to the period as work. The prompt closes and we wait for the
                    // return, as if the boundary had found a locked screen: on return a prompt
                    // up to the start of the absence pops up, and the absence goes in as a pause.
                    _prompt.Close();
                    _activePromptEnd = null;
                    AwaitingReturnSince = Max(since, _lastCovered);
                    RaiseChanged();
                }
                else
                {
                    ExtendActivePrompt(boundary);
                }
            }
            return;
        }
        if (NextPromptAt is DateTime next && now >= next)
            AttemptPrompt(now);
    }

    /// <summary>Start of the absence if the user isn't at the computer right now (locked screen or
    /// idle above the threshold, per settings), otherwise null.</summary>
    private DateTime? AbsenceStart(DateTime now)
    {
        if (Settings.LockPauseEnabled && _session.IsLocked) return _session.LockedAt ?? now;
        double idle = IdleMonitor.IdleSeconds();
        if (Settings.IdleDetectionEnabled && idle >= Settings.IdleThresholdMinutes * 60.0)
            return now.AddSeconds(-idle);
        return null;
    }

    private void AttemptPrompt(DateTime now)
    {
        if (AbsenceStart(now) is DateTime since)
        {
            AwaitingReturnSince = Max(since, _lastCovered);
            RaiseChanged();
        }
        else
        {
            // The period's end is the scheduled (aligned) prompt time, not the moment of
            // answering — entries stay exactly on the 5-min grid and late answers spill
            // into the next period.
            var end = NextPromptAt ?? now;
            AbsorbManualEntries(end);
            // A manual entry covered (almost) the whole period — nothing to ask; the rest goes
            // into the next boundary's period.
            if ((end - _lastCovered).TotalSeconds < 60 && _carriedSpans.Count == 0)
            {
                NextPromptAt = AlignedNextPrompt(end);
                return;
            }
            _activePromptEnd = end;
            Show(new PromptRequest
            {
                Start = _lastCovered,
                End = end,
                AllowSnooze = Settings.PromptStyle == PromptStyle.Floating
            });
            // Next boundary at which this prompt extends (instead of opening a new one).
            NextPromptAt = AlignedNextPrompt(end);
        }
    }

    /// <summary>Extend the visible prompt to the next interval boundary and advance the next one.</summary>
    private void ExtendActivePrompt(DateTime boundary)
    {
        _activePromptEnd = boundary;
        _prompt.Extend(boundary);
        NextPromptAt = AlignedNextPrompt(boundary);
        RaiseChanged();
    }

    private void HandleReturn(DateTime gapStart, DateTime now)
    {
        AwaitingReturnSince = null;
        int gapMinutes = Math.Max(1, (int)((now - gapStart).TotalSeconds / 60));

        if ((gapStart - _lastCovered).TotalSeconds > 60)
        {
            // The absence is recorded right away (a pause up to the return), and the prompt asks
            // only about the work before it — the time from return to answer is already a new period.
            if (now > gapStart)
            {
                Record(gapStart, now, "Pauza (odsutnost)", EntryKind.Pause);
                PersistDay();
            }
            var pending = new PromptRequest.PendingPause(gapStart, Max(now, gapStart));
            _pendingReturn = pending;
            Show(new PromptRequest
            {
                Start = _lastCovered,
                End = gapStart,
                PauseAfter = pending,
                Note = $"Bio si odsutan ~{gapMinutes} min — to razdoblje je označeno kao pauza.",
                AllowSnooze = false
            });
        }
        else
        {
            if (now > gapStart)
            {
                Record(Max(gapStart, _lastCovered), now, "Pauza (odsutnost)", EntryKind.Pause);
                PersistDay();
            }
            _lastCovered = now;
            NextPromptAt = AlignedNextPrompt(now);
        }
        RaiseChanged();
    }

    private void EndManualPause(DateTime now)
    {
        if (_pausedSince is DateTime since)
        {
            // If the prompt before the pause was skipped, that period isn't adjacent to whatever
            // comes next (the pause sits between) — it gets carried forward as a separate row.
            Carry(new PromptSpan(_lastCovered, since));
            if (now > since)
                Record(Max(since, _lastCovered), now, "Pauza", EntryKind.Pause);
        }
        _pausedSince = null;
        PauseUntil = null;
        _lastCovered = Max(_lastCovered, now);
        NextPromptAt = AlignedNextPrompt(now);
        PersistDay();
        RaiseChanged();
    }

    // MARK: - Prompt

    private void Show(PromptRequest request)
    {
        // Skipped periods come along with every prompt. Those adjacent to the main period merge
        // into it (one period that can be split with `✂`), the rest are shown as separate rows
        // above it.
        var carried = new List<PromptSpan>(_carriedSpans);
        while (carried.Count > 0 && Math.Abs((request.Start - carried[^1].End).TotalSeconds) <= 1)
        {
            var last = carried[^1];
            request.Start = last.Start;
            // A prompt with no period of its own (only skipped rows) takes the merged period's
            // end — otherwise it would stay degenerate and that time would be lost.
            request.End = Max(request.End ?? last.End, last.End);
            carried.RemoveAt(carried.Count - 1);
        }
        request.Carried = carried;

        if (Settings.SoundEnabled) SystemSounds.Asterisk.Play();
        // Same screen corner — the prompt takes precedence, the version notice stays in the menu.
        _updatePopup.Close();
        _prompt.Show(
            request,
            Settings.PromptStyle,
            History,
            onSubmit: result => HandleSubmit(request, result),
            onSnooze: () => Snooze(5));
    }

    /// <summary>Adds a skipped period to the list carried into the next prompt; adjacent ones merge.
    /// The part filled in the meantime by a manual entry isn't asked about again.</summary>
    private void Carry(PromptSpan span)
    {
        foreach (var part in Summarize.Uncovered(Entries, span.Start, span.End))
        {
            if ((part.End - part.Start).TotalSeconds <= 60) continue;
            if (_carriedSpans.Count > 0 && Math.Abs((part.Start - _carriedSpans[^1].End).TotalSeconds) <= 1)
            {
                var last = _carriedSpans[^1];
                _carriedSpans[^1] = new PromptSpan(last.Start, Max(last.End, part.End));
            }
            else
            {
                _carriedSpans.Add(new PromptSpan(part.Start, part.End));
            }
        }
    }

    /// <summary>An automatic entry (prompt answer, pause, absence) — written only into time not yet
    /// covered by an entry, so a manual entry from the day view takes precedence.</summary>
    private void Record(DateTime start, DateTime end, string text, EntryKind kind)
    {
        foreach (var part in Summarize.Uncovered(Entries, start, end))
            if ((part.End - part.Start).TotalSeconds > 5)
                Entries.Add(new Entry(part.Start, part.End, text, kind));
    }

    /// <summary>The return prompt was closed without an answer (Stop, Pause, auto-stop). The pause
    /// for the absence is already recorded; the work before it is carried as a separate row and
    /// the period starts at the return — otherwise the absence would end up in the next prompt
    /// as work.</summary>
    private void SettlePendingReturn()
    {
        if (_pendingReturn is not PromptRequest.PendingPause pending) return;
        _pendingReturn = null;
        Carry(new PromptSpan(_lastCovered, pending.Start));
        _lastCovered = Max(_lastCovered, pending.End);
    }

    /// <summary>After a manual entry/correction in today's day: time that is now covered isn't asked
    /// about again. <c>_lastCovered</c> skips over entries that continue from it (at most up to
    /// <paramref name="upTo"/>, default now), and carried skipped periods are trimmed by the filled
    /// part. An entry may reach into the future (entered in advance) — so this also runs before every
    /// prompt and the end of day, once the clock reaches time that is already entered.</summary>
    private void AbsorbManualEntries(DateTime? upTo = null)
    {
        if (!IsTracking) return;
        var now = upTo ?? DateTime.Now;
        bool advanced = true;
        while (advanced)
        {
            advanced = false;
            foreach (var e in Entries)
            {
                if ((e.Start - _lastCovered).TotalSeconds > 1) continue;
                var end = Min(e.End, now);
                if (end > _lastCovered)
                {
                    _lastCovered = end;
                    advanced = true;
                }
            }
        }
        var spans = _carriedSpans.ToList();
        _carriedSpans.Clear();
        foreach (var span in spans) Carry(span);
    }

    /// <summary>A segment with no text was <b>skipped</b> — it isn't recorded. If it sits at the end
    /// of the period, <c>_lastCovered</c> stays where it was, so the same period pops up in the next
    /// prompt (extended by a new interval). A skipped period followed by recorded time is carried
    /// forward as a separate row.</summary>
    private void HandleSubmit(PromptRequest request, PromptResult result)
    {
        var now = DateTime.Now;
        // Extended end (if the prompt waited across boundaries) takes precedence over the original.
        var effectiveEnd = _activePromptEnd ?? request.End;
        _activePromptEnd = null;
        // Every skipped period shown came back in the answer — the list is rebuilt from scratch.
        _carriedSpans.Clear();

        var segments = result.Segments.OrderBy(s => s.Start).ToList();
        var texts = segments.Select(s => s.Text.Trim()).ToList();

        // A tail of empty segments in the main period just "uncovers" time backwards.
        var coveredEnd = effectiveEnd ?? (segments.Count > 0 ? segments[^1].End : request.Start);
        int lastFilled = segments.Count - 1;
        while (lastFilled >= 0 && texts[lastFilled].Length == 0
               && segments[lastFilled].Start >= request.Start)
        {
            coveredEnd = segments[lastFilled].Start;
            lastFilled--;
        }

        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if ((seg.End - seg.Start).TotalSeconds <= 5) continue;
            if (texts[i].Length == 0)
            {
                if (i <= lastFilled) Carry(new PromptSpan(seg.Start, seg.End));
            }
            else
            {
                Record(seg.Start, seg.End, texts[i], EntryKind.Work);
                // Chronological order → last segment ends up as history[0] (prefill for the next prompt).
                PushHistory(texts[i]);
            }
        }
        // "Nastavljam s" from a manual prompt isn't recorded as an entry, it only goes into the
        // history — which makes it the next prompt's prefill.
        if (result.NextUp?.Trim() is string nextUp && nextUp.Length > 0) PushHistory(nextUp);

        if (request.PauseAfter is PromptRequest.PendingPause pending)
        {
            // The pause for the absence was recorded on return; skipped work before it isn't
            // adjacent to what follows, so it gets carried forward separately. The next period
            // starts at the return.
            _pendingReturn = null;
            Carry(new PromptSpan(coveredEnd, Min(pending.Start, effectiveEnd ?? pending.Start)));
            _lastCovered = Max(_lastCovered, pending.End);
        }
        else
        {
            _lastCovered = Max(_lastCovered, coveredEnd);
        }
        PersistDay();

        if (request.IsFinal)
        {
            // The day is closed — there's no later prompt to ask about skipped periods.
            FinalizeStop();
        }
        else if (PauseUntil == null)
        {
            NextPromptAt = AlignedNextPrompt(Max(now, _lastCovered));
            RaiseChanged();
        }
    }

    private void PushHistory(string text)
    {
        string t = text.Trim();
        if (t.Length == 0) return;
        History.RemoveAll(h => h == t);
        History.Insert(0, t);
        if (History.Count > Settings.HistoryLimit)
            History = History.Take(Settings.HistoryLimit).ToList();
        Store.SaveHistory(History);
    }

    /// <summary>Without tracking "today" follows the clock — otherwise after midnight the popover
    /// would show yesterday's entries until Start. A session (and a final prompt still waiting for
    /// an answer) keeps its day to the end.</summary>
    private void RollOverIdleDay(DateTime now)
    {
        string today = Store.DayKey(now);
        if (IsTracking || today == CurrentDayKey) return;
        CurrentDayKey = today;
        Entries = Store.LoadDay(today);
        RaiseChanged();
    }

    private void PersistDay()
    {
        Entries.Sort((a, b) => a.Start.CompareTo(b.Start));
        Store.SaveDay(CurrentDayKey, Entries);
    }

    // MARK: - Log folder

    /// <summary>A new location of the daily logs from the settings (empty = the default one). The
    /// existing logs move along.</summary>
    public void SetLogFolder(string path)
    {
        if (path.Length == 0 || Store.IsSameFolder(Store.Directory, path) == true) path = "";
        if (path == Settings.LogFolder) return;
        if (path.Length > 0 && !Store.IsWritableFolder(path))
        {
            LogFolderStatus = "U odabrani folder se ne može pisati — lokacija nije promijenjena.";
            RaiseChanged();
            return;
        }
        string previous = Store.LogDirectory;
        bool previousUnavailable = Store.LogFolderUnavailable;
        MutateSettings(s => s.LogFolder = path);
        OpenLogFolder(previous);
        if (previousUnavailable && LogFolderStatus == null)
            LogFolderStatus = "Prijašnji folder nije dostupan, pa logovi iz njega nisu premješteni.";
        RaiseChanged();
    }

    /// <summary>Open the folder from the settings and load the day from it.
    /// <paramref name="previous"/> is the folder the logs move from when the location changes; the
    /// ones in the default folder always move anyway.</summary>
    private void OpenLogFolder(string? previous = null)
    {
        int left = Store.UseLogFolder(Settings.LogFolder);
        if (previous != null && previous != Store.Directory)
            left += Store.MoveLogs(previous, Store.LogDirectory);
        Entries = Store.LoadDay(CurrentDayKey);
        LogFolderStatus = left > 0
            ? $"Nije se dalo premjestiti sve logove (preostalo: {left}) — ostali su u starom folderu."
            : null;
        RefreshLogFolderStatus();
    }

    /// <summary>An unavailable folder (unplugged disk) is checked every 30 s; once it's back, the
    /// logs that meanwhile went to the default folder move into it. Until then the day isn't
    /// reloaded — it's complete in memory, while the default folder only has what was written after
    /// the folder went away.</summary>
    private void CheckLogFolder(DateTime now)
    {
        if (!Store.LogFolderUnavailable) return;
        string? before = LogFolderStatus;
        if (now >= _nextLogFolderCheckAt)
        {
            _nextLogFolderCheckAt = now.AddSeconds(30);
            if (Store.IsWritableFolder(Settings.LogFolder)) OpenLogFolder();
        }
        RefreshLogFolderStatus();
        if (LogFolderStatus != before) RaiseChanged();
    }

    private void RefreshLogFolderStatus()
    {
        if (Store.LogFolderUnavailable)
            LogFolderStatus = "Folder nije dostupan — logovi se privremeno spremaju u zadani, a premjestit će se čim se folder vrati.";
    }

    // MARK: - Settings

    /// <summary>Mutate settings and persist — mirrors the Swift `settings` didSet.</summary>
    public void MutateSettings(Action<AppSettings> mutate)
    {
        var old = Settings.Clone();
        mutate(Settings);
        Store.SaveSettings(Settings);
        SettingsChanged(old);
        RaiseChanged();
    }

    private void SettingsChanged(AppSettings old)
    {
        if (old.IntervalMinutes != Settings.IntervalMinutes && IsTracking && PauseUntil == null)
            NextPromptAt = AlignedNextPrompt(DateTime.Now);

        if (old.HistoryLimit != Settings.HistoryLimit && History.Count > Settings.HistoryLimit)
        {
            History = History.Take(Settings.HistoryLimit).ToList();
            Store.SaveHistory(History);
        }

        if (old.LaunchAtLogin != Settings.LaunchAtLogin)
            LaunchAtLoginStatus = LaunchAtLogin.Apply(Settings.LaunchAtLogin);

        // Changing the time / toggle drops any extension granted for today.
        if (old.AutoStopEnabled != Settings.AutoStopEnabled
            || old.AutoStopHour != Settings.AutoStopHour
            || old.AutoStopMinute != Settings.AutoStopMinute)
        {
            _autoStopWarning.Close();
            _autoStopWarningShown = false;
            AutoStopAt = IsTracking ? NextAutoStop(DateTime.Now) : null;
        }

        if (old.UpdateCheckEnabled != Settings.UpdateCheckEnabled)
        {
            if (Settings.UpdateCheckEnabled)
            {
                _nextUpdateCheckAt = DateTime.Now;
            }
            else
            {
                AvailableUpdate = null;
                _pendingUpdatePopup = null;
                UpdateStatus = null;
                _updatePopup.Close();
            }
        }

        if (old.WorkdayStartEnabled != Settings.WorkdayStartEnabled
            || old.WorkdayStartHour != Settings.WorkdayStartHour
            || old.WorkdayStartMinute != Settings.WorkdayStartMinute
            || old.SkipWeekendReminders != Settings.SkipWeekendReminders
            || old.AutoStopEnabled != Settings.AutoStopEnabled
            || old.AutoStopHour != Settings.AutoStopHour
            || old.AutoStopMinute != Settings.AutoStopMinute)
        {
            // The new time applies from the next start of the work day: if today's has already
            // passed, it stays quiet today — otherwise the pop-up would appear the moment an
            // earlier hour gets dialled in the settings (or "Preskoči vikende" is turned off on
            // a weekend, or auto-stop is moved later in the evening, so the end of the work day
            // is no longer past).
            var now = DateTime.Now;
            bool started = WorkdayStart(now) is DateTime start && now >= start;
            _workdayReminderDayKey = started ? Store.DayKey(now) : null;
        }
    }

    // MARK: - UI helpers

    public TrayState State
    {
        get
        {
            if (!IsTracking) return TrayState.Idle;
            if (PauseUntil != null) return TrayState.Paused;
            if (AwaitingReturnSince != null) return TrayState.AwaitingReturn;
            return TrayState.Tracking;
        }
    }

    public string StatusText
    {
        get
        {
            if (!IsTracking) return "Nije pokrenuto";
            if (AwaitingFinalAnswer) return "Kraj dana — čeka zadnji zapis";
            if (PauseUntil is DateTime until)
                return until == DateTime.MaxValue ? "Pauzirano do nastavka" : $"Pauzirano do {Fmt.Hhmm(until)}";
            if (AwaitingReturnSince is DateTime since)
                return $"Odsutan od {Fmt.Hhmm(since)} — čekam povratak";
            return "Trackam";
        }
    }

    /// <summary>"Auto-stop u 16:00" — null when off or when tracking isn't running.</summary>
    public string? AutoStopText
    {
        get
        {
            if (!IsTracking || AutoStopAt is not DateTime at) return null;
            bool today = at.Date == DateTime.Now.Date;
            return today ? $"Auto-stop u {Fmt.Hhmm(at)}" : $"Auto-stop sutra u {Fmt.Hhmm(at)}";
        }
    }

    /// <summary>SessionSwitch may arrive on a background thread — hop to the UI thread
    /// before touching any UI-observing state.</summary>
    private void OnSessionChanged()
    {
        if (_marshal.IsHandleCreated && _marshal.InvokeRequired)
            _marshal.BeginInvoke(new Action(ApplySessionChange));
        else
            ApplySessionChange();
    }

    private void ApplySessionChange()
    {
        // Sleep isn't work: a lock seen only after a tick gap dates from the last tick.
        if (_session.IsLocked && _session.LockedAt is DateTime lockedAt
            && _lastTickAt is DateTime lastTick && lockedAt - lastTick > LockTickGap)
            _session.BackdateLock(lastTick);
        if (_session.IsLocked && _reminderSnoozedUntil != null) _reminderSnoozeAway = true;
        Changed?.Invoke();
    }

    /// <summary>Sleep (lid closed) without a lock is leaving the computer too.</summary>
    private void OnPowerChanged(bool suspending)
    {
        if (_marshal.IsHandleCreated && _marshal.InvokeRequired)
            _marshal.BeginInvoke(new Action(() => ApplyPowerChange(suspending)));
        else
            ApplyPowerChange(suspending);
    }

    private void ApplyPowerChange(bool suspending)
    {
        if (suspending)
        {
            if (_reminderSnoozedUntil != null) _reminderSnoozeAway = true;
        }
        else _reminderReturnNotBefore = DateTime.Now.AddSeconds(5);
    }

    private void RaiseChanged() => Changed?.Invoke();

    private static DateTime HourStart(DateTime d) => new(d.Year, d.Month, d.Day, d.Hour, 0, 0, d.Kind);
    private static DateTime Max(DateTime a, DateTime b) => a >= b ? a : b;
    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Dispose();
        _session.Dispose();
        _prompt.Close();
        _autoStopWarning.Close();
        _updatePopup.Close();
        _marshal.Dispose();
    }
}
