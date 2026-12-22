import Foundation

enum EntryKind: String, Codable {
    case work
    case pause
}

struct Entry: Codable, Identifiable, Equatable {
    var id = UUID()
    var start: Date
    var end: Date
    var text: String
    var kind: EntryKind = .work

    var duration: TimeInterval { end.timeIntervalSince(start) }
}

enum PromptStyle: String, Codable, CaseIterable, Identifiable {
    case floating
    case fullscreen

    var id: String { rawValue }

    var label: String {
        switch self {
        case .floating: return "Floating panel (kut ekrana)"
        case .fullscreen: return "Cijeli ekran (preko svega)"
        }
    }
}

struct AppSettings: Codable, Equatable {
    var intervalMinutes: Int = 15
    var promptStyle: PromptStyle = .floating
    var soundEnabled: Bool = true
    /// Neaktivnost tipkovnice/miša dulje od praga → razdoblje se bilježi kao pauza.
    var idleDetectionEnabled: Bool = false
    var idleThresholdMinutes: Int = 5
    /// Zaključan ekran → razdoblje odsutnosti se bilježi kao pauza.
    var lockPauseEnabled: Bool = false
    /// Folder u koji se upisuju dnevni logovi (`2026-07-15.json`). Prazno = zadani folder,
    /// uz postavke (`Store.directory`).
    var logFolder: String = ""
    var historyLimit: Int = 15
    /// Kronološki pregled dana: susjedni unosi istog naziva (jedan završava kad drugi
    /// počinje) prikazuju se kao jedan unos.
    var mergeAdjacentEntries: Bool = true
    var launchAtLogin: Bool = false
    var showStartupReminder: Bool = true
    /// Automatsko zaustavljanje trackinga u zadano vrijeme — da tracking ne ostane
    /// pokrenut preko noći. Minutu prije iskoči upozorenje s opcijom produženja.
    var autoStopEnabled: Bool = true
    var autoStopHour: Int = 16
    var autoStopMinute: Int = 0
    /// Podsjetnik na početak radnog dana — iskoči u zadano vrijeme, a ako je računalo
    /// tad spavalo, čim se probudi. Laptop koji se ne gasi inače ostane bez podsjetnika,
    /// jer se onaj kod pokretanja aplikacije javlja samo kod paljenja računala.
    var workdayStartEnabled: Bool = true
    var workdayStartHour: Int = 8
    var workdayStartMinute: Int = 30
    /// Podsjetnik nudi i start od početka radnog dana — otvaranje laptopa u 9:30 se
    /// tako može upisati kao rad od 8:30 (jutro se nadoknadi).
    var workdayStartBackfillEnabled: Bool = true
    /// Subotom i nedjeljom ne iskače nijedan podsjetnik (ni u zadano vrijeme, ni kod
    /// pokretanja aplikacije). Tracking se i vikendom može pokrenuti ručno.
    var skipWeekendReminders: Bool = true
    /// Jednom dnevno provjeri na GitHubu postoji li nova verzija (samo javlja, ne instalira).
    var updateCheckEnabled: Bool = true
    /// Verzija za koju je pop-up o novoj verziji već prikazan — javlja se jednom po verziji,
    /// a dalje samo u meniju.
    var updateNotifiedVersion: String = ""
    /// Dan (dayKey) za koji je u podsjetniku kliknuto "Ne prikazuj danas" — tog dana ne
    /// iskače nijedan podsjetnik na početak dana, ni nakon restarta. Prazno = nije utišan.
    var startReminderMutedDay: String = ""
    /// Predložak za „Kopiraj AI prompt” u Pregledu dana (s oznakama `{datum}`, `{datoteka}`…).
    /// Prazno = zadani prompt (`AIPrompt.defaultTemplate`), pa poboljšanja zadanog stignu
    /// i onima koji ga nisu mijenjali.
    var aiPrompt: String = ""

    init() {}

    /// Ručni decode s `decodeIfPresent` da stari `settings.json` (bez novih ključeva)
    /// ne padne cijeli na default — nedostajuća polja samo preuzmu svoj default.
    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let d = AppSettings()
        intervalMinutes = try c.decodeIfPresent(Int.self, forKey: .intervalMinutes) ?? d.intervalMinutes
        promptStyle = try c.decodeIfPresent(PromptStyle.self, forKey: .promptStyle) ?? d.promptStyle
        soundEnabled = try c.decodeIfPresent(Bool.self, forKey: .soundEnabled) ?? d.soundEnabled
        idleDetectionEnabled = try c.decodeIfPresent(Bool.self, forKey: .idleDetectionEnabled) ?? d.idleDetectionEnabled
        idleThresholdMinutes = try c.decodeIfPresent(Int.self, forKey: .idleThresholdMinutes) ?? d.idleThresholdMinutes
        lockPauseEnabled = try c.decodeIfPresent(Bool.self, forKey: .lockPauseEnabled) ?? d.lockPauseEnabled
        logFolder = try c.decodeIfPresent(String.self, forKey: .logFolder) ?? d.logFolder
        historyLimit = try c.decodeIfPresent(Int.self, forKey: .historyLimit) ?? d.historyLimit
        mergeAdjacentEntries = try c.decodeIfPresent(Bool.self, forKey: .mergeAdjacentEntries) ?? d.mergeAdjacentEntries
        launchAtLogin = try c.decodeIfPresent(Bool.self, forKey: .launchAtLogin) ?? d.launchAtLogin
        showStartupReminder = try c.decodeIfPresent(Bool.self, forKey: .showStartupReminder) ?? d.showStartupReminder
        autoStopEnabled = try c.decodeIfPresent(Bool.self, forKey: .autoStopEnabled) ?? d.autoStopEnabled
        autoStopHour = try c.decodeIfPresent(Int.self, forKey: .autoStopHour) ?? d.autoStopHour
        autoStopMinute = try c.decodeIfPresent(Int.self, forKey: .autoStopMinute) ?? d.autoStopMinute
        workdayStartEnabled = try c.decodeIfPresent(Bool.self, forKey: .workdayStartEnabled) ?? d.workdayStartEnabled
        workdayStartHour = try c.decodeIfPresent(Int.self, forKey: .workdayStartHour) ?? d.workdayStartHour
        workdayStartMinute = try c.decodeIfPresent(Int.self, forKey: .workdayStartMinute) ?? d.workdayStartMinute
        workdayStartBackfillEnabled = try c.decodeIfPresent(Bool.self, forKey: .workdayStartBackfillEnabled) ?? d.workdayStartBackfillEnabled
        skipWeekendReminders = try c.decodeIfPresent(Bool.self, forKey: .skipWeekendReminders) ?? d.skipWeekendReminders
        updateCheckEnabled = try c.decodeIfPresent(Bool.self, forKey: .updateCheckEnabled) ?? d.updateCheckEnabled
        updateNotifiedVersion = try c.decodeIfPresent(String.self, forKey: .updateNotifiedVersion) ?? d.updateNotifiedVersion
        startReminderMutedDay = try c.decodeIfPresent(String.self, forKey: .startReminderMutedDay) ?? d.startReminderMutedDay
        aiPrompt = try c.decodeIfPresent(String.self, forKey: .aiPrompt) ?? d.aiPrompt
    }
}

// MARK: - Odgoda podsjetnika

/// "Podsjeti za …" i "Ne prikazuj danas" u podsjetniku na početak dana.
enum ReminderSnooze {
    /// Odgoda se bira u koracima od 30 min.
    static let step: TimeInterval = 30 * 60
    /// Zadana odgoda je 1 h.
    static let defaultSteps = 2

    /// Koliko koraka stane tako da podsjetnik iskoči prije `limit` (kraj radnog dana ili
    /// ponoć) — u `limit` ili kasnije više ne bi iskočio. 0 = odgoda se ne nudi.
    static func maxSteps(now: Date, limit: Date) -> Int {
        let remaining = limit.timeIntervalSince(now)
        guard remaining > step else { return 0 }
        return Int((remaining / step).rounded(.up)) - 1
    }

    /// "30 min", "1 h", "1,5 h", "2 h" …
    static func label(steps: Int) -> String {
        let minutes = steps * 30
        if minutes < 60 { return "\(minutes) min" }
        return minutes % 60 == 0 ? "\(minutes / 60) h" : "\(minutes / 60),5 h"
    }

    /// Prvi idući dan u kojem se podsjetnik opet prikazuje — sutra, a uz "Preskoči vikende"
    /// prvi idući radni dan (u petak to je ponedjeljak).
    static func nextReminderDay(after now: Date, skipWeekends: Bool, calendar: Calendar = .current) -> Date {
        var day = calendar.date(byAdding: .day, value: 1, to: calendar.startOfDay(for: now))!
        while skipWeekends, [1, 7].contains(calendar.component(.weekday, from: day)) {
            day = calendar.date(byAdding: .day, value: 1, to: day)!
        }
        return day
    }

    /// Dan u tjednu u akuzativu, za "sljedeći put u ponedjeljak".
    static func weekdayAccusative(_ date: Date, calendar: Calendar = .current) -> String {
        let names = ["nedjelju", "ponedjeljak", "utorak", "srijedu", "četvrtak", "petak", "subotu"]
        return names[calendar.component(.weekday, from: date) - 1]
    }
}

/// Jedan blok (ili spojeni niz blokova) unutar prompt perioda, s pripadajućim opisom.
/// Prazan `text` znači da je blok preskočen — ne bilježi se, nego se vraća u sljedeći prompt.
struct PromptSegment {
    var start: Date
    var end: Date
    var text: String
}

/// Vremenski period bez opisa — preskočeni period koji se nosi dalje.
struct PromptSpan: Codable, Equatable {
    var start: Date
    var end: Date

    var duration: TimeInterval { end.timeIntervalSince(start) }
}

/// Trackanje u tijeku, spremljeno u `session.json` — da ga gašenje računala (ili izlaz iz
/// aplikacije) ne izgubi. Kod idućeg pokretanja se nastavi ili zatvori na kraju radnog dana.
struct SavedSession: Codable, Equatable {
    /// Zakazano automatsko zaustavljanje (s eventualnim produženjem).
    var autoStopAt: Date?
    /// Preskočeni periodi koji se nose u sljedeći prompt.
    var carried: [PromptSpan] = []
    var dayKey: String
    /// Dan je već zatvoren i zadnji prompt čeka odgovor — kraj njegovog perioda.
    var finalEnd: Date?
    var lastCovered: Date
}

struct PromptRequest {
    /// Odsutnost iza perioda povratnog prompta — pauza je već zapisana, `end` je trenutak
    /// povratka (od njega kreće sljedeći period, a ne od trenutka odgovora).
    struct PendingPause {
        var start: Date
        var end: Date
    }

    var start: Date
    /// Fiksni kraj perioda; nil znači "do trenutka odgovora".
    var end: Date?
    /// Preskočeni periodi koji nisu susjedni glavnom (npr. pauza između) — prikazuju se
    /// kao dodatni redovi iznad njega. Susjedne engine stopi u glavni period.
    var carried: [PromptSpan] = []
    var pauseAfter: PendingPause?
    var isFinal = false
    /// Ručno pokrenut prompt ("Zapiši sada") — uz period nudi i polje "nastavljam s".
    var isManual = false
    var note: String?
    var allowSnooze = true
}

/// Odgovor iz prompta. Segmenti bez teksta su preskočeni.
struct PromptResult {
    var segments: [PromptSegment]
    /// Ručni prompt: čime korisnik nastavlja — postaje pre-fill sljedećeg prompta.
    var nextUp: String?
}

// MARK: - Dnevni pregled (grupiranje)

struct GroupSummary: Identifiable {
    var id: String { text }
    var text: String
    var total: TimeInterval
    var ranges: [(start: Date, end: Date)]
}

/// Red kronološkog pregleda — jedan unos ili niz spojenih susjednih unosa istog naziva.
struct ChronoRow: Identifiable, Hashable {
    var ids: [UUID]
    var start: Date
    var end: Date
    var text: String
    var kind: EntryKind

    var id: UUID { ids[0] }
    var duration: TimeInterval { end.timeIntervalSince(start) }
    var isMerged: Bool { ids.count > 1 }
}

/// Stavka kronološkog pregleda: red s unosom ili rupa između dva unosa (nezabilježeno
/// vrijeme) — rupa se klikom popuni novim unosom.
enum TimelineItem: Identifiable {
    case row(ChronoRow)
    case gap(start: Date, end: Date)

    var id: String {
        switch self {
        case .row(let r): return r.id.uuidString
        case .gap(let s, _): return "gap-\(s.timeIntervalSince1970)"
        }
    }
}

enum Summarize {
    /// Redovi kronološkog pregleda s rupama između njih. Rupa je razmak od barem minute
    /// između kraja dosad najkasnijeg unosa i početka sljedećeg.
    static func timeline(_ rows: [ChronoRow]) -> [TimelineItem] {
        var items: [TimelineItem] = []
        var lastEnd: Date?
        for row in rows {
            if let last = lastEnd, row.start.timeIntervalSince(last) >= 60 {
                items.append(.gap(start: last, end: row.start))
            }
            items.append(.row(row))
            lastEnd = max(lastEnd ?? row.end, row.end)
        }
        return items
    }

    /// Unosi koji se preklapaju s rasponom (bez onih koje upravo ispravljamo).
    static func overlapping(_ entries: [Entry], start: Date, end: Date, excluding ids: Set<UUID> = []) -> [Entry] {
        entries.filter { !ids.contains($0.id) && $0.start < end && $0.end > start }
    }

    /// Novi/ispravljeni unos "pobjeđuje": ostali unosi se skrate, razdvoje ili maknu tako
    /// da ništa ne pokriva `start…end` — inače bi se isto vrijeme brojalo dvaput.
    static func carve(_ day: inout [Entry], start: Date, end: Date, excluding ids: Set<UUID> = []) {
        var out: [Entry] = []
        for e in day {
            guard !ids.contains(e.id), e.start < end, e.end > start else {
                out.append(e)
                continue
            }
            if e.start < start {
                var head = e
                head.end = start
                out.append(head)
            }
            if e.end > end {
                var tail = e
                // Ako je i glava ostala, rep je novi unos (ne smiju dijeliti id).
                if e.start < start { tail.id = UUID() }
                tail.start = end
                out.append(tail)
            }
        }
        day = out
    }

    /// Dijelovi `start…end` koje ne pokriva nijedan unos. Automatski unosi (odgovor na
    /// prompt, pauza, odsutnost) pune samo njih — ručno dodan ili ispravljen unos iz
    /// pregleda dana ima prednost i ništa se ne broji dvaput.
    static func uncovered(_ entries: [Entry], start: Date, end: Date) -> [(start: Date, end: Date)] {
        var parts: [(start: Date, end: Date)] = []
        var cursor = start
        for e in entries.sorted(by: { $0.start < $1.start }) where e.end > cursor && e.start < end {
            if e.start > cursor { parts.append((cursor, e.start)) }
            cursor = max(cursor, e.end)
            if cursor >= end { break }
        }
        if cursor < end { parts.append((cursor, end)) }
        return parts
    }

    /// Prijedlog raspona za "Dodaj unos": od kraja zadnjeg unosa (ili početka radnog
    /// dana ako ih nema) u trajanju jednog intervala, unutar istog dana. Danas najkasnije
    /// do sada (popunjavanje do sad je najčešće) — osim kad zadnji unos već seže u
    /// budućnost (upisan unaprijed), tad se prijedlog nastavlja na njega.
    static func suggestedRange(_ entries: [Entry], day: Date, settings: AppSettings, now: Date = Date()) -> (start: Date, end: Date) {
        let cal = Calendar.current
        let dayStart = cal.startOfDay(for: day)
        var dayEnd = Fmt.at(day, hour: 23, minute: 59)
        let last = entries.map(\.end).max()
        if cal.isDate(now, inSameDayAs: day) {
            let cutoff = cal.dateInterval(of: .minute, for: now)?.start ?? now
            if (last ?? .distantPast) < cutoff { dayEnd = min(dayEnd, cutoff) }
        }
        let interval = TimeInterval(settings.intervalMinutes * 60)
        let workday = Fmt.at(day, hour: settings.workdayStartHour, minute: settings.workdayStartMinute)
        let base = last ?? min(workday, dayEnd.addingTimeInterval(-interval))
        let start = max(dayStart, min(base, dayEnd.addingTimeInterval(-60)))
        let end = min(start.addingTimeInterval(interval), dayEnd)
        return (start, end)
    }


    /// Kronološki popis unosa. Uz `merging` susjedni unosi istog naziva i vrste, gdje
    /// jedan završava kad drugi počinje, čine jedan red (14:45–15:00 + 15:00–15:15 →
    /// 14:45–15:15). Spajaju se samo neposredni susjedi, pa pauza ili drugi opis između
    /// prekida niz.
    static func chronology(_ entries: [Entry], merging: Bool) -> [ChronoRow] {
        var rows: [ChronoRow] = []
        for e in entries.sorted(by: { $0.start < $1.start }) {
            let text = e.text.trimmingCharacters(in: .whitespacesAndNewlines)
            if merging, var last = rows.last,
               last.kind == e.kind,
               last.text == text,
               abs(e.start.timeIntervalSince(last.end)) <= 1 {
                last.ids.append(e.id)
                last.end = max(last.end, e.end)
                rows[rows.count - 1] = last
            } else {
                rows.append(ChronoRow(ids: [e.id], start: e.start, end: e.end, text: text, kind: e.kind))
            }
        }
        return rows
    }

    /// Grupira work unose po tekstu, spaja susjedne intervale istog teksta.
    static func groups(from entries: [Entry]) -> [GroupSummary] {
        let work = entries.filter { $0.kind == .work }.sorted { $0.start < $1.start }
        var byText: [String: GroupSummary] = [:]
        var order: [String] = []

        for e in work {
            let key = e.text.trimmingCharacters(in: .whitespacesAndNewlines)
            if var g = byText[key] {
                if let last = g.ranges.last, e.start.timeIntervalSince(last.end) < 90 {
                    g.ranges[g.ranges.count - 1].end = max(last.end, e.end)
                } else {
                    g.ranges.append((e.start, e.end))
                }
                g.total += e.duration
                byText[key] = g
            } else {
                byText[key] = GroupSummary(text: key, total: e.duration, ranges: [(e.start, e.end)])
                order.append(key)
            }
        }
        return order.compactMap { byText[$0] }.sorted { $0.total > $1.total }
    }

    static func workTotal(_ entries: [Entry]) -> TimeInterval {
        entries.filter { $0.kind == .work }.reduce(0) { $0 + $1.duration }
    }

    static func pauseTotal(_ entries: [Entry]) -> TimeInterval {
        entries.filter { $0.kind == .pause }.reduce(0) { $0 + $1.duration }
    }

    static func clipboardText(for date: Date, entries: [Entry]) -> String {
        var out = "LLOYDS TRACKER — \(Fmt.dayTitle.string(from: date))\n"
        out += "Ukupno rad: \(Fmt.dur(workTotal(entries)))"
        let pauses = pauseTotal(entries)
        if pauses > 0 { out += " · Pauze: \(Fmt.dur(pauses))" }
        out += "\n\n"
        for g in groups(from: entries) {
            out += "\(Fmt.dur(g.total)) — \(g.text)\n"
            let ranges = g.ranges.map { "\(Fmt.hhmm($0.start))–\(Fmt.hhmm($0.end))" }.joined(separator: " · ")
            out += "    \(ranges)\n"
        }
        return out
    }

    static func csv(entries: [Entry]) -> String {
        let iso = ISO8601DateFormatter()
        var out = "start,end,minutes,text,kind\n"
        for e in entries.sorted(by: { $0.start < $1.start }) {
            let text = "\"" + e.text.replacingOccurrences(of: "\"", with: "\"\"") + "\""
            let minutes = Int((e.duration / 60).rounded())
            out += "\(iso.string(from: e.start)),\(iso.string(from: e.end)),\(minutes),\(text),\(e.kind.rawValue)\n"
        }
        return out
    }
}

// MARK: - AI prompt

/// „Kopiraj AI prompt” u Pregledu dana: predložak iz postavki s oznakama zamijenjenim
/// podacima prikazanog dana — za AI agenta (npr. Claude Code) koji iz toga upiše dan u
/// Productive. Isti predložak i iste oznake na sva tri porta.
enum AIPrompt {
    static let defaultTemplate = [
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
    ].joined(separator: "\n")

    /// Oznake s opisom za postavke, redom kojim se prikazuju.
    static let placeholders: [(tag: String, info: String)] = [
        ("{dan}", "dan u tjednu, npr. „ponedjeljak”"),
        ("{datum}", "datum, npr. „14.12.2026.”"),
        ("{datoteka}", "putanja do JSON datoteke tog dana"),
    ]

    /// Predložak koji vrijedi — vlastiti iz postavki ili zadani.
    static func template(_ settings: AppSettings) -> String {
        settings.aiPrompt.isEmpty ? defaultTemplate : settings.aiPrompt
    }

    /// Tekst iz editora u postavku: zadani (ili prazan) tekst se sprema kao "".
    static func stored(_ text: String) -> String {
        text == defaultTemplate ? "" : text
    }

    /// Popunjen prompt.
    static func render(_ template: String, date: Date, file: String) -> String {
        let title = Fmt.dayTitle.string(from: date)  // "ponedjeljak, 14.12.2026."
        let parts = title.components(separatedBy: ", ")
        return template
            .replacingOccurrences(of: "{dan}", with: parts.first ?? title)
            .replacingOccurrences(of: "{datum}", with: parts.last ?? title)
            .replacingOccurrences(of: "{datoteka}", with: file)
    }
}
