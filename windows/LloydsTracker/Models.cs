using System.Text.Json.Serialization;

namespace LloydsTracker;

public enum EntryKind
{
    Work,
    Pause
}

/// <summary>One recorded block of the day. Serialized to match the macOS JSON schema:
/// { id, start, end, text, kind } with ISO-8601 UTC timestamps.</summary>
public sealed class Entry
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [JsonPropertyName("start")]
    public DateTime Start { get; set; }

    [JsonPropertyName("end")]
    public DateTime End { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("kind")]
    public EntryKind Kind { get; set; } = EntryKind.Work;

    [JsonIgnore]
    public double Duration => Fmt.Seconds(Start, End);

    public Entry() { }

    public Entry(DateTime start, DateTime end, string text, EntryKind kind = EntryKind.Work)
    {
        Start = start;
        End = end;
        Text = text;
        Kind = kind;
    }
}

public enum PromptStyle
{
    Floating,
    Fullscreen
}

internal static class PromptStyleExtensions
{
    public static string Label(this PromptStyle style) => style switch
    {
        PromptStyle.Floating => "Floating panel (kut ekrana)",
        PromptStyle.Fullscreen => "Cijeli ekran (preko svega)",
        _ => style.ToString()
    };
}

/// <summary>Persisted settings — property order is alphabetical to match the
/// macOS encoder's sortedKeys output.</summary>
public sealed class AppSettings
{
    /// <summary>Template for "Kopiraj AI prompt" in the day overview (with placeholders
    /// <c>{datum}</c>, <c>{datoteka}</c>…). Empty = the default prompt
    /// (<see cref="AIPrompt.DefaultTemplate"/>), so improvements to the default reach those
    /// who never changed it.</summary>
    [JsonPropertyName("aiPrompt")]
    public string AiPrompt { get; set; } = "";

    /// <summary>Automatic stop of tracking at a set time of day — so tracking never stays
    /// on overnight. A minute before, a warning pops up offering a same-day extension.</summary>
    [JsonPropertyName("autoStopEnabled")]
    public bool AutoStopEnabled { get; set; } = true;

    [JsonPropertyName("autoStopHour")]
    public int AutoStopHour { get; set; } = 16;

    [JsonPropertyName("autoStopMinute")]
    public int AutoStopMinute { get; set; } = 0;

    [JsonPropertyName("historyLimit")]
    public int HistoryLimit { get; set; } = 15;

    /// <summary>Keyboard/mouse inactivity beyond the threshold → the period is recorded as a pause.</summary>
    [JsonPropertyName("idleDetectionEnabled")]
    public bool IdleDetectionEnabled { get; set; } = false;

    [JsonPropertyName("idleThresholdMinutes")]
    public int IdleThresholdMinutes { get; set; } = 5;

    [JsonPropertyName("intervalMinutes")]
    public int IntervalMinutes { get; set; } = 15;

    [JsonPropertyName("launchAtLogin")]
    public bool LaunchAtLogin { get; set; } = false;

    /// <summary>Locked screen → the absence period is recorded as a pause.</summary>
    [JsonPropertyName("lockPauseEnabled")]
    public bool LockPauseEnabled { get; set; } = false;

    /// <summary>The folder the daily logs (2026-07-15.json) are written to. Empty = the default
    /// folder, next to the settings (Store.Directory).</summary>
    [JsonPropertyName("logFolder")]
    public string LogFolder { get; set; } = "";

    /// <summary>Chronological day view: adjacent entries with the same text (one ending
    /// where the next begins) are shown as a single entry.</summary>
    [JsonPropertyName("mergeAdjacentEntries")]
    public bool MergeAdjacentEntries { get; set; } = true;

    [JsonPropertyName("promptStyle")]
    public PromptStyle PromptStyle { get; set; } = PromptStyle.Floating;

    [JsonPropertyName("showStartupReminder")]
    public bool ShowStartupReminder { get; set; } = true;

    /// <summary>No reminder pops up on Saturday or Sunday (neither at the set time nor at app
    /// launch). Tracking can still be started manually on the weekend.</summary>
    [JsonPropertyName("skipWeekendReminders")]
    public bool SkipWeekendReminders { get; set; } = true;

    [JsonPropertyName("soundEnabled")]
    public bool SoundEnabled { get; set; } = true;

    /// <summary>The day (dayKey) on which "Ne prikazuj danas" was clicked in the reminder — no
    /// start-of-day reminder pops up that day, not even after a restart. Empty = not muted.</summary>
    [JsonPropertyName("startReminderMutedDay")]
    public string StartReminderMutedDay { get; set; } = "";

    /// <summary>Once a day, ask GitHub whether a new version exists (it only notifies, never
    /// installs).</summary>
    [JsonPropertyName("updateCheckEnabled")]
    public bool UpdateCheckEnabled { get; set; } = true;

    /// <summary>The version whose new-version pop-up has already been shown — it pops up once
    /// per version, after that only the menu shows it.</summary>
    [JsonPropertyName("updateNotifiedVersion")]
    public string UpdateNotifiedVersion { get; set; } = "";

    /// <summary>The reminder also offers a start from the beginning of the work day —
    /// opening the laptop at 9:30 can then be recorded as work from 8:30 (the morning is
    /// backfilled).</summary>
    [JsonPropertyName("workdayStartBackfillEnabled")]
    public bool WorkdayStartBackfillEnabled { get; set; } = true;

    /// <summary>Reminder for the start of the work day — pops up at the set time, or, if the
    /// computer was asleep then, as soon as it wakes. A machine that's never shut down would
    /// otherwise get no reminder, since the launch one only fires when the computer boots.</summary>
    [JsonPropertyName("workdayStartEnabled")]
    public bool WorkdayStartEnabled { get; set; } = true;

    [JsonPropertyName("workdayStartHour")]
    public int WorkdayStartHour { get; set; } = 8;

    [JsonPropertyName("workdayStartMinute")]
    public int WorkdayStartMinute { get; set; } = 30;

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}

// MARK: - Reminder snooze

/// <summary>"Podsjeti za …" and "Ne prikazuj danas" in the start-of-day reminder (mirrors the
/// macOS ReminderSnooze).</summary>
internal static class ReminderSnooze
{
    /// <summary>The snooze is chosen in steps of 30 min.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromMinutes(30);
    /// <summary>The default snooze is 1 h.</summary>
    public const int DefaultSteps = 2;

    /// <summary>How many steps fit so that the reminder pops up before <paramref name="limit"/>
    /// (end of the work day or midnight) — at <paramref name="limit"/> or later it would no longer
    /// pop up. 0 = no snooze on offer.</summary>
    public static int MaxSteps(DateTime now, DateTime limit)
    {
        var remaining = limit - now;
        if (remaining <= Step) return 0;
        return (int)Math.Ceiling(remaining / Step) - 1;
    }

    /// <summary>"30 min", "1 h", "1,5 h", "2 h" …</summary>
    public static string Label(int steps)
    {
        int minutes = steps * 30;
        if (minutes < 60) return $"{minutes} min";
        return minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60},5 h";
    }

    /// <summary>The next day the reminder shows again — tomorrow, and with "Preskoči vikende" the
    /// next working day (on Friday that's Monday).</summary>
    public static DateTime NextReminderDay(DateTime now, bool skipWeekends)
    {
        var day = now.Date.AddDays(1);
        while (skipWeekends && day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            day = day.AddDays(1);
        return day;
    }

    /// <summary>The weekday in the accusative, for "sljedeći put u ponedjeljak".</summary>
    public static string WeekdayAccusative(DateTime date) => date.DayOfWeek switch
    {
        DayOfWeek.Sunday => "nedjelju",
        DayOfWeek.Monday => "ponedjeljak",
        DayOfWeek.Tuesday => "utorak",
        DayOfWeek.Wednesday => "srijedu",
        DayOfWeek.Thursday => "četvrtak",
        DayOfWeek.Friday => "petak",
        _ => "subotu",
    };
}

/// <summary>One block (or merged run of blocks) inside a prompt period, with its text.
/// An empty <paramref name="Text"/> means the block was skipped — it isn't recorded, it
/// goes back into the next prompt.</summary>
public readonly record struct PromptSegment(DateTime Start, DateTime End, string Text);

/// <summary>A period with no description — a skipped period carried forward. Saved with the
/// session (SavedSession), keys alphabetical like every other file.</summary>
public readonly record struct PromptSpan(
    [property: JsonPropertyName("start"), JsonPropertyOrder(1)] DateTime Start,
    [property: JsonPropertyName("end"), JsonPropertyOrder(0)] DateTime End)
{
    [JsonIgnore]
    public double Duration => Fmt.Seconds(Start, End);
}

/// <summary>Tracking in progress, saved to session.json — so switching the computer off (or
/// quitting the app) doesn't lose it. On the next launch it continues or closes at the end of the
/// work day. Properties are alphabetical, like every other file (macOS writes sortedKeys).</summary>
public sealed class SavedSession
{
    /// <summary>The scheduled automatic stop (with any extension).</summary>
    [JsonPropertyName("autoStopAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? AutoStopAt { get; set; }

    /// <summary>Skipped periods carried into the next prompt.</summary>
    [JsonPropertyName("carried")]
    public List<PromptSpan> Carried { get; set; } = new();

    [JsonPropertyName("dayKey")]
    public string DayKey { get; set; } = "";

    /// <summary>The day is already closed and the final prompt waits for an answer — the end of
    /// its period.</summary>
    [JsonPropertyName("finalEnd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? FinalEnd { get; set; }

    [JsonPropertyName("lastCovered")]
    public DateTime LastCovered { get; set; }

    /// <summary>Value equality — the engine rewrites session.json only when the state changes.</summary>
    public bool SameAs(SavedSession? other)
        => other != null && AutoStopAt == other.AutoStopAt && DayKey == other.DayKey
            && FinalEnd == other.FinalEnd && LastCovered == other.LastCovered
            && Carried.SequenceEqual(other.Carried);
}

public sealed class PromptRequest
{
    /// <summary>The absence after a return prompt's period — the pause is already recorded;
    /// <c>End</c> is the moment of return (the next period starts there, not at the answer).</summary>
    public readonly record struct PendingPause(DateTime Start, DateTime End);

    /// <summary>Start/End are settable because the engine merges adjacent carried periods
    /// into the main one just before showing the prompt (see TrackerEngine.Show).</summary>
    public DateTime Start { get; set; }
    /// <summary>Fixed end of the period; null means "until the moment of answering".</summary>
    public DateTime? End { get; set; }
    /// <summary>Skipped periods that aren't adjacent to the main one (e.g. a pause in
    /// between) — shown as extra rows above it. Adjacent ones the engine merges in.</summary>
    public IReadOnlyList<PromptSpan> Carried { get; set; } = Array.Empty<PromptSpan>();
    public PendingPause? PauseAfter { get; init; }
    public bool IsFinal { get; init; }
    /// <summary>A manually triggered prompt ("Zapiši sada") — offers the "nastavljam s"
    /// field next to the period.</summary>
    public bool IsManual { get; init; }
    public string? Note { get; init; }
    public bool AllowSnooze { get; init; } = true;
}

/// <summary>The prompt's answer. Segments with no text were skipped.</summary>
public sealed class PromptResult
{
    public IReadOnlyList<PromptSegment> Segments { get; init; } = Array.Empty<PromptSegment>();
    /// <summary>Manual prompt: what the user continues with — becomes the next prompt's prefill.</summary>
    public string? NextUp { get; init; }
}

// MARK: - Daily summary (grouping)

public sealed class GroupSummary
{
    public string Text { get; set; } = "";
    public double Total { get; set; }
    public List<(DateTime Start, DateTime End)> Ranges { get; set; } = new();
}

/// <summary>One row of the chronological view — a single entry, or a run of merged
/// adjacent entries with the same text.</summary>
public sealed class ChronoRow
{
    public List<Guid> Ids { get; set; } = new();
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public string Text { get; set; } = "";
    public EntryKind Kind { get; set; }

    public double Duration => Fmt.Seconds(Start, End);
    public bool IsMerged => Ids.Count > 1;
}

/// <summary>An item of the chronological view: a row with an entry, or a gap between two
/// entries (unrecorded time) — clicking a gap fills it with a new entry.</summary>
public sealed class TimelineItem
{
    public ChronoRow? Row { get; init; }
    public DateTime GapStart { get; init; }
    public DateTime GapEnd { get; init; }
}

internal static class Summarize
{
    /// <summary>Chronological rows with the gaps between them. A gap is at least a minute
    /// between the end of the latest entry so far and the start of the next one.</summary>
    public static List<TimelineItem> Timeline(IEnumerable<ChronoRow> rows)
    {
        var items = new List<TimelineItem>();
        DateTime? lastEnd = null;
        foreach (var row in rows)
        {
            if (lastEnd is DateTime last && (row.Start - last).TotalSeconds >= 60)
                items.Add(new TimelineItem { GapStart = last, GapEnd = row.Start });
            items.Add(new TimelineItem { Row = row });
            lastEnd = lastEnd is DateTime l ? Max(l, row.End) : row.End;
        }
        return items;
    }

    /// <summary>Entries overlapping the range (excluding the ones being corrected).</summary>
    public static List<Entry> Overlapping(IEnumerable<Entry> entries, DateTime start, DateTime end, ICollection<Guid>? excluding = null)
        => entries.Where(e => (excluding == null || !excluding.Contains(e.Id)) && e.Start < end && e.End > start).ToList();

    /// <summary>The new/corrected entry "wins": other entries are trimmed, split or removed so
    /// that nothing covers <c>start…end</c> — otherwise the same time would count twice.</summary>
    public static void Carve(List<Entry> day, DateTime start, DateTime end, ICollection<Guid>? excluding = null)
    {
        var result = new List<Entry>();
        foreach (var e in day)
        {
            if ((excluding != null && excluding.Contains(e.Id)) || !(e.Start < end && e.End > start))
            {
                result.Add(e);
                continue;
            }
            if (e.Start < start)
                result.Add(new Entry(e.Start, start, e.Text, e.Kind) { Id = e.Id });
            if (e.End > end)
                // If the head stayed too, the tail is a new entry (they can't share an id).
                result.Add(new Entry(end, e.End, e.Text, e.Kind) { Id = e.Start < start ? Guid.NewGuid() : e.Id });
        }
        day.Clear();
        day.AddRange(result);
    }

    /// <summary>The parts of <c>start…end</c> not covered by any entry. Automatic entries (prompt
    /// answer, pause, absence) fill only those — an entry added or corrected by hand in the day
    /// view takes precedence and nothing counts twice.</summary>
    public static List<(DateTime Start, DateTime End)> Uncovered(IEnumerable<Entry> entries, DateTime start, DateTime end)
    {
        var parts = new List<(DateTime Start, DateTime End)>();
        var cursor = start;
        foreach (var e in entries.OrderBy(x => x.Start))
        {
            if (e.End <= cursor || e.Start >= end) continue;
            if (e.Start > cursor) parts.Add((cursor, e.Start));
            cursor = Max(cursor, e.End);
            if (cursor >= end) break;
        }
        if (cursor < end) parts.Add((cursor, end));
        return parts;
    }

    /// <summary>Suggested range for "Dodaj unos": from the end of the last entry (or the
    /// workday start if there are none), one interval long, within the same day. Today no later
    /// than now (filling up to now is the common case) — unless the last entry already reaches into
    /// the future (entered in advance); then the suggestion continues from it.</summary>
    public static (DateTime Start, DateTime End) SuggestedRange(IEnumerable<Entry> entries, DateTime day, AppSettings settings, DateTime? now = null)
    {
        var current = now ?? DateTime.Now;
        var dayStart = day.Date;
        var dayEnd = dayStart.AddDays(1).AddMinutes(-1);
        var list = entries.ToList();
        DateTime? last = list.Count > 0 ? list.Max(e => e.End) : null;
        if (current.Date == dayStart)
        {
            var cutoff = current.Date.AddHours(current.Hour).AddMinutes(current.Minute);
            if ((last ?? DateTime.MinValue) < cutoff) dayEnd = Min(dayEnd, cutoff);
        }
        var workday = Fmt.At(day, settings.WorkdayStartHour, settings.WorkdayStartMinute);
        var baseTime = last ?? Min(workday, dayEnd.AddMinutes(-settings.IntervalMinutes));
        var start = Max(dayStart, Min(baseTime, dayEnd.AddMinutes(-1)));
        var end = Min(start.AddMinutes(settings.IntervalMinutes), dayEnd);
        return (start, end);
    }

    /// <summary>Chronological list of entries. With <paramref name="merging"/>, adjacent
    /// entries of the same text and kind — where one ends as the next begins — form a single
    /// row (14:45–15:00 + 15:00–15:15 → 14:45–15:15). Only immediate neighbours merge, so a
    /// pause or a different description breaks the run.</summary>
    public static List<ChronoRow> Chronology(IEnumerable<Entry> entries, bool merging)
    {
        var rows = new List<ChronoRow>();
        foreach (var e in entries.OrderBy(x => x.Start))
        {
            string text = e.Text.Trim();
            var last = rows.Count > 0 ? rows[^1] : null;
            if (merging && last != null && last.Kind == e.Kind && last.Text == text
                && Math.Abs((e.Start - last.End).TotalSeconds) <= 1)
            {
                last.Ids.Add(e.Id);
                last.End = Max(last.End, e.End);
            }
            else
            {
                rows.Add(new ChronoRow
                {
                    Ids = new List<Guid> { e.Id },
                    Start = e.Start,
                    End = e.End,
                    Text = text,
                    Kind = e.Kind,
                });
            }
        }
        return rows;
    }

    /// <summary>Groups work entries by text, merging adjacent ranges of the same text.</summary>
    public static List<GroupSummary> Groups(IEnumerable<Entry> entries)
    {
        var work = entries.Where(e => e.Kind == EntryKind.Work).OrderBy(e => e.Start).ToList();
        var byText = new Dictionary<string, GroupSummary>();
        var order = new List<string>();

        foreach (var e in work)
        {
            string key = e.Text.Trim();
            if (byText.TryGetValue(key, out var g))
            {
                if (g.Ranges.Count > 0)
                {
                    var last = g.Ranges[^1];
                    if ((e.Start - last.End).TotalSeconds < 90)
                        g.Ranges[^1] = (last.Start, Max(last.End, e.End));
                    else
                        g.Ranges.Add((e.Start, e.End));
                }
                else
                {
                    g.Ranges.Add((e.Start, e.End));
                }
                g.Total += e.Duration;
            }
            else
            {
                byText[key] = new GroupSummary
                {
                    Text = key,
                    Total = e.Duration,
                    Ranges = new List<(DateTime, DateTime)> { (e.Start, e.End) }
                };
                order.Add(key);
            }
        }

        return order.Select(k => byText[k]).OrderByDescending(g => g.Total).ToList();
    }

    public static double WorkTotal(IEnumerable<Entry> entries)
        => entries.Where(e => e.Kind == EntryKind.Work).Sum(e => e.Duration);

    public static double PauseTotal(IEnumerable<Entry> entries)
        => entries.Where(e => e.Kind == EntryKind.Pause).Sum(e => e.Duration);

    public static string ClipboardText(DateTime date, IReadOnlyList<Entry> entries)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("LLOYDS TRACKER — ").Append(Fmt.DayTitle(date)).Append('\n');
        sb.Append("Ukupno rad: ").Append(Fmt.Dur(WorkTotal(entries)));
        double pauses = PauseTotal(entries);
        if (pauses > 0) sb.Append(" · Pauze: ").Append(Fmt.Dur(pauses));
        sb.Append("\n\n");
        foreach (var g in Groups(entries))
        {
            sb.Append(Fmt.Dur(g.Total)).Append(" — ").Append(g.Text).Append('\n');
            string ranges = string.Join(" · ", g.Ranges.Select(r => $"{Fmt.Hhmm(r.Start)}–{Fmt.Hhmm(r.End)}"));
            sb.Append("    ").Append(ranges).Append('\n');
        }
        return sb.ToString();
    }

    public static string Csv(IReadOnlyList<Entry> entries)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("start,end,minutes,text,kind\n");
        foreach (var e in entries.OrderBy(x => x.Start))
        {
            string text = "\"" + e.Text.Replace("\"", "\"\"") + "\"";
            // Half away from zero like macOS `.rounded()` — Math.Round's default (to even)
            // would write 2.5 min as 2.
            int minutes = (int)Math.Round(e.Duration / 60, MidpointRounding.AwayFromZero);
            sb.Append(Iso(e.Start)).Append(',')
              .Append(Iso(e.End)).Append(',')
              .Append(minutes).Append(',')
              .Append(text).Append(',')
              .Append(e.Kind == EntryKind.Work ? "work" : "pause").Append('\n');
        }
        return sb.ToString();
    }

    // Invariant: in a custom format ':' is the culture's time separator, and the culture's
    // calendar picks the year (th-TH would write 2569).
    private static string Iso(DateTime d)
        => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime Max(DateTime a, DateTime b) => a >= b ? a : b;
    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;
}

// MARK: - AI prompt

/// <summary>"Kopiraj AI prompt" in the day overview: the template from settings with its
/// placeholders replaced by the shown day's data — for an AI agent (e.g. Claude Code) that
/// logs the day in Productive from it. Same template and placeholders on all three ports.</summary>
internal static class AIPrompt
{
    public static readonly string DefaultTemplate = string.Join("\n", new[]
    {
        "Upiši moj radni dan u Productive: {dan}, {datum}",
        "",
        "Radim u Lloyds Digitalu. Sate službeno vodimo u Productiveu, a tijekom dana ih bilježim u Lloyds Trackeru. Tvoj zadatak je prebaciti taj dan iz trackera u Productive na odgovarajuće projekte, servise i taskove.",
        "",
        "PODACI IZ TRACKERA",
        "Unosi za taj dan su u JSON datoteci: {datoteka}",
        "Svaki unos ima start i end (ISO 8601 u UTC-u, pretvori ih u lokalno vrijeme), text (opis) i kind (work = rad, pause = pauza).",
        "",
        "PRISTUP PRODUCTIVEU",
        "Koristi Productive MCP konektor ako ga imaš. Ako ga nemaš, traži od mene Personal API token i reci mi kako do njega:",
        "1. Otvori https://app.productive.io/16706-lloyds-digital/settings/api-integrations",
        "2. Klikni „Generate new token”, upiši ime (npr. „Lloyds Tracker”) i odaberi „Read / Write” (s „Read only” se sati ne mogu upisati).",
        "3. Klikni „Generate” i kopiraj token ikonom za kopiranje pokraj njega.",
        "API: https://api.productive.io/api/v2, organizacija 16706. Token nikamo ne zapisuj. Na koga se upisuje, saznaj iz Productivea (trenutni korisnik).",
        "",
        "POSTUPAK",
        "1. Pogledaj što je za taj dan već upisano i ništa ne dupliciraj.",
        "2. Pogledaj na kojim sam projektima i koji su budžeti otvoreni. Mjesečni budžeti (npr. Maintenance) svaki mjesec dobiju nove ID-eve, pa ih traži po imenu.",
        "3. Složi plan upisa. Prije ikakvog upisa me pitaj sve što ti nije jasno: nejasan opis, projekt koji ne nalaziš, dva moguća servisa. Uz svako pitanje napiši svoj prijedlog, da mogu samo odgovoriti „ok”.",
        "4. Kad potvrdim, upiši prvo jedan unos i provjeri ga, pa onda ostale.",
        "5. Na kraju provjeri zbroj dana.",
        "6. Javi mi kratko što je upisano (projekt, servis, task, trajanje). Ako ima stavki u koje ni ja nisam siguran, napiši mi kratku poruku za PM-a koju mogu poslati na Slack. Poruka neka bude kratka, bez stvari koje se podrazumijevaju.",
        "",
        "PRAVILA UPISA",
        "- Radni dan je 7 h. Kraći dan dopuni Raznim, a na duljem prvo skrati Razno. Dan s putovanjem upiši cijeli, kakav jest. Državni praznik se ne upisuje.",
        "- Sve što taj dan ide na isti servis i task spoji u jedan unos, a opise spoji u bilješku. Upisuje se samo trajanje, bez vremena početka i kraja.",
        "- Ne upisuju se pauze, kavica, marenda ni „Ništa”.",
        "- Razno, mailovi, poruke, organizacija i ispunjavanje Productivea idu na interni servis mog tima. Ako ne znaš koji je to, pitaj.",
        "- Sastanci idu na servis za sastanke ili vođenje projekta tog budžeta, a rad na razvojni servis.",
        "- Interni rad koji nije vezan uz klijenta (procesi, alati, edukacija, pomoć kolegi) ide na interne servise tima.",
        "- Novi potencijalni klijent ili priprema za sastanak bez projekta ide na interni servis za sastanke s klijentima. Ime klijenta stavi u bilješku, da se može prebaciti.",
        "- Sigurnosni incident ili pad servera koji nije vezan uz jednog klijenta upiši interno, uz napomenu u bilješci.",
        "- Ako servis odbije upis (zaključan, ugašen, task obavezan), probaj najbliži servis istog budžeta (npr. razvojni servis s taskom „Meetings”) i zabilježi to za poruku PM-u.",
        "- Zatvoren budžet ne preusmjeravaj na drugog klijenta; javi PM-u.",
        "- Ako nisam član projekta, napiši mi kratku poruku za PM-a tog projekta da me doda na projekt (ime projekta i zašto mi treba). Ako ne znaš tko je PM, poruka ide Dori.",
        "- Odobrene unose ne mijenjaj. Ako na odobrenom danu fali stvarni rad, dodaj ga povrh (dan smije preći 7 h) i javi PM-u.",
        "- Unose koje je PM obrisao ne vraćaj, to je namjerno.",
        "- Ako je {datum} danas, upiši samo ono što je u trackeru.",
        "",
        "PM-OVI",
        "- Dora, Marko Angelovski i Marjan Pijak: PM-ovi. Otvaraju budžete, dodaju ljude na projekte, odobravaju sate i znaju sami ispraviti i odobriti dan.",
        "- Vedrana Ružić: PM, uglavnom za legacy projekte.",
        "Pitanja o budžetu ili servisu idu PM-u tog projekta. Ako ne znaš tko je to, pitaj Doru. Nove mjesečne budžete PM-ovi otvaraju sami, to ne treba spominjati.",
        "",
        "AKO TI DAM NOVO PRAVILO",
        "Ako ti tijekom razgovora objasnim gdje nešto ide (npr. „X uvijek ide na projekt Y”), na kraju mi predloži kratku rečenicu koju mogu dopisati u ovaj prompt (Lloyds Tracker → Postavke → AI prompt), da drugi put ne moraš pitati.",
        "",
        "MOJE NAPOMENE",
        "(Ovdje dopiši svoj tim, projekte i stalna mapiranja.)",
    });

    /// <summary>Placeholders with their description for the settings, in display order.</summary>
    public static readonly (string Tag, string Info)[] Placeholders =
    {
        ("{dan}", "dan u tjednu, npr. „ponedjeljak”"),
        ("{datum}", "datum, npr. „14.12.2026.”"),
        ("{datoteka}", "putanja do JSON datoteke tog dana"),
    };

    /// <summary>The template in effect — the user's own from settings, or the default.</summary>
    public static string Template(AppSettings settings)
        => string.IsNullOrEmpty(settings.AiPrompt) ? DefaultTemplate : settings.AiPrompt;

    /// <summary>Editor text → setting: the default (or empty) text is stored as "".
    /// The TextBox works with CRLF, the setting (shared with macOS/Linux) with LF.</summary>
    public static string Stored(string text)
    {
        text = text.Replace("\r\n", "\n");
        return text == DefaultTemplate ? "" : text;
    }

    /// <summary>The filled-in prompt.</summary>
    public static string Render(string template, DateTime date, string file)
    {
        string title = Fmt.DayTitle(date); // "ponedjeljak, 14.12.2026."
        int comma = title.IndexOf(", ", StringComparison.Ordinal);
        string day = comma >= 0 ? title[..comma] : title;
        string dateText = comma >= 0 ? title[(comma + 2)..] : title;
        return template
            .Replace("{dan}", day)
            .Replace("{datum}", dateText)
            .Replace("{datoteka}", file);
    }
}
