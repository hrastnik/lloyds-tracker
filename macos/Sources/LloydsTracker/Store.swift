import Foundation

/// JSON pohrana u ~/Library/Application Support/LloydsTracker/. Dnevni logovi mogu biti i u
/// folderu iz postavki (`AppSettings.logFolder`); postavke, povijest i sesija su uvijek ovdje.
enum Store {
    static var directory: URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        let dir = base.appendingPathComponent("LloydsTracker", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    private static let encoder: JSONEncoder = {
        let e = JSONEncoder()
        e.dateEncodingStrategy = .iso8601
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        return e
    }()

    private static let decoder: JSONDecoder = {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .iso8601
        return d
    }()

    static func dayKey(_ date: Date) -> String { Fmt.dayKey.string(from: date) }

    static func dayURL(_ key: String) -> URL {
        logDirectory.appendingPathComponent("\(key).json")
    }

    static func loadDay(_ key: String) -> [Entry] {
        // Nestali folder (odspojen disk) nije prazan dan — inače bi idući zapis, kad se disk
        // vrati, prebrisao cijeli dan samo novim unosom.
        if logDirectory != directory, !isFolder(logDirectory) { fallBackToDefaultFolder() }
        guard let entries = load([Entry].self, from: dayURL(key)) else { return [] }
        return entries.sorted { $0.start < $1.start }
    }

    static func saveDay(_ key: String, entries: [Entry]) {
        if writeDay(key, entries: entries) || logDirectory == directory { return }
        // U odabrani folder se ne može pisati — dan se spremi u zadani, a vrati se natrag
        // čim je folder opet dostupan (`useLogFolder`).
        fallBackToDefaultFolder()
        writeDay(key, entries: merged(entries, with: loadDay(key)))
    }

    @discardableResult
    private static func writeDay(_ key: String, entries: [Entry]) -> Bool {
        let sorted = entries.sorted { $0.start < $1.start }
        guard let data = try? encoder.encode(sorted) else { return false }
        return (try? data.write(to: dayURL(key), options: .atomic)) != nil
    }

    // MARK: Folder s logovima

    /// Folder u koji se trenutno upisuju dnevni logovi — odabrani, ili zadani dok odabrani
    /// nije dostupan.
    private(set) static var logDirectory = directory
    /// Odabrani folder nije dostupan (odspojen disk, obrisan, bez prava pisanja) — logovi
    /// privremeno idu u zadani.
    private(set) static var logFolderUnavailable = false

    /// Prebaci logove na `path` (prazno = zadani folder) i preseli onamo one iz zadanog
    /// foldera — i kod promjene lokacije i kod povratka nedostupnog foldera. Vraća broj
    /// logova koji se nisu dali preseliti.
    @discardableResult
    static func useLogFolder(_ path: String) -> Int {
        logDirectory = directory
        logFolderUnavailable = false
        guard !path.isEmpty else { return 0 }
        guard isWritableFolder(path) else {
            logFolderUnavailable = true
            return 0
        }
        logDirectory = URL(fileURLWithPath: path, isDirectory: true)
        return moveLogs(from: directory, to: logDirectory)
    }

    /// Folder postoji i u njega se stvarno može pisati (probni zapis — prava sama po sebi ne
    /// govore ništa o macOS zaštiti foldera ni o mrežnom disku). Ne stvara se: nepostojeći
    /// folder je najčešće odspojen disk.
    static func isWritableFolder(_ path: String) -> Bool {
        guard path.hasPrefix("/") else { return false }
        let folder = URL(fileURLWithPath: path, isDirectory: true)
        return isFolder(folder) && withProbe(in: folder) { _ in true } == true
    }

    /// Isti folder, i kad je putanja drukčija (simbolički link, velika/mala slova).
    static func isSameFolder(_ a: URL, _ b: URL) -> Bool? {
        withProbe(in: a) { name in
            FileManager.default.fileExists(atPath: b.appendingPathComponent(name).path)
        }
    }

    /// Preseli dnevne logove. Dan koji na odredištu već postoji se spoji, ništa se ne
    /// prebriše; datoteka koja nije ispravan log ostaje gdje je. Vraća broj nepreseljenih.
    @discardableResult
    static func moveLogs(from source: URL, to target: URL) -> Int {
        let names = (try? FileManager.default.contentsOfDirectory(atPath: source.path)) ?? []
        let logs = names.filter(isLogName).sorted()
        guard !logs.isEmpty else { return 0 }
        guard let same = isSameFolder(target, source) else { return logs.count }
        if same { return 0 }
        return logs.filter {
            !moveLog(from: source.appendingPathComponent($0), to: target.appendingPathComponent($0))
        }.count
    }

    private static func moveLog(from source: URL, to target: URL) -> Bool {
        guard var data = try? Data(contentsOf: source),
              let entries = try? decoder.decode([Entry].self, from: data) else { return false }
        if FileManager.default.fileExists(atPath: target.path) {
            guard let existing = try? decoder.decode([Entry].self, from: Data(contentsOf: target)),
                  let both = try? encoder.encode(merged(entries, with: existing)) else { return false }
            data = both
        }
        // Original se briše tek kad je zapis na odredištu uspio.
        do {
            try data.write(to: target, options: .atomic)
            try FileManager.default.removeItem(at: source)
            return true
        } catch {
            return false
        }
    }

    /// Unosi iz oba popisa; kod istog `id`-a vrijedi `entries`.
    private static func merged(_ entries: [Entry], with other: [Entry]) -> [Entry] {
        let ids = Set(entries.map(\.id))
        return (entries + other.filter { !ids.contains($0.id) }).sorted { $0.start < $1.start }
    }

    private static func fallBackToDefaultFolder() {
        NSLog("LloydsTracker: folder s logovima nije dostupan: %@", logDirectory.path)
        logDirectory = directory
        logFolderUnavailable = true
    }

    /// `2026-07-15.json`
    private static func isLogName(_ name: String) -> Bool {
        name.range(of: #"^[0-9]{4}-[0-9]{2}-[0-9]{2}\.json$"#, options: .regularExpression) != nil
    }

    private static func isFolder(_ url: URL) -> Bool {
        var isDirectory: ObjCBool = false
        return FileManager.default.fileExists(atPath: url.path, isDirectory: &isDirectory) && isDirectory.boolValue
    }

    /// Zapiše praznu probnu datoteku, pozove `body` s njezinim imenom i obriše je. nil = u
    /// folder se ne može pisati.
    private static func withProbe<T>(in folder: URL, _ body: (String) -> T) -> T? {
        let name = ".lloyds-tracker-\(UUID().uuidString)"
        let probe = folder.appendingPathComponent(name)
        guard (try? Data().write(to: probe)) != nil else { return nil }
        defer { try? FileManager.default.removeItem(at: probe) }
        return body(name)
    }

    // MARK: Settings

    private static var settingsURL: URL { directory.appendingPathComponent("settings.json") }

    static func loadSettings() -> AppSettings {
        load(AppSettings.self, from: settingsURL) ?? AppSettings()
    }

    static func saveSettings(_ settings: AppSettings) {
        guard let data = try? encoder.encode(settings) else { return }
        try? data.write(to: settingsURL, options: .atomic)
    }

    // MARK: History

    private static var historyURL: URL { directory.appendingPathComponent("history.json") }

    static func loadHistory() -> [String] {
        load([String].self, from: historyURL) ?? []
    }

    static func saveHistory(_ history: [String]) {
        guard let data = try? encoder.encode(history) else { return }
        try? data.write(to: historyURL, options: .atomic)
    }

    // MARK: Sesija

    private static var sessionURL: URL { directory.appendingPathComponent("session.json") }

    static func loadSession() -> SavedSession? {
        load(SavedSession.self, from: sessionURL)
    }

    /// nil briše datoteku — tracking nije u tijeku.
    static func saveSession(_ session: SavedSession?) {
        guard let session else {
            try? FileManager.default.removeItem(at: sessionURL)
            return
        }
        guard let data = try? encoder.encode(session) else { return }
        try? data.write(to: sessionURL, options: .atomic)
    }

    // MARK: Pokvarene datoteke

    /// Nepostojeća datoteka → nil. Datoteka koja se ne da pročitati ili dekodirati (krnja,
    /// ručno pokvarena, novija shema) se makne u stranu prije nego što vrati nil — inače bi je
    /// sljedeći zapis prebrisao praznim danom / defaultnim postavkama.
    private static func load<T: Decodable>(_ type: T.Type, from url: URL) -> T? {
        guard FileManager.default.fileExists(atPath: url.path) else { return nil }
        if let data = try? Data(contentsOf: url), let value = try? decoder.decode(T.self, from: data) {
            return value
        }
        quarantine(url)
        return nil
    }

    private static let corruptStamp: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyyMMdd-HHmmss"
        return f
    }()

    /// `2026-07-20.json` → `2026-07-20.json.corrupt-20260720-143000` (ne završava na
    /// `.json`, pa je app više ne čita ni ne prepisuje).
    private static func quarantine(_ url: URL) {
        let target = url.deletingLastPathComponent()
            .appendingPathComponent("\(url.lastPathComponent).corrupt-\(corruptStamp.string(from: Date()))")
        do {
            try FileManager.default.moveItem(at: url, to: target)
            NSLog("LloydsTracker: neispravan %@ premješten u %@", url.lastPathComponent, target.lastPathComponent)
        } catch {
            NSLog("LloydsTracker: neispravan %@ se ne da premjestiti: %@", url.lastPathComponent, "\(error)")
        }
    }
}
