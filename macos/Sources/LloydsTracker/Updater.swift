import CryptoKit
import Foundation

/// Stanje „Ažuriraj” — isti tekstovi u pop-upu, meniju i postavkama.
enum UpdateInstallState: Equatable {
    case idle
    /// Udio preuzetog, 0…1.
    case downloading(Double)
    /// Nova verzija je spremna, app se gasi i pomoćna skripta je postavlja.
    case installing
    case failed(String)

    var isFailed: Bool {
        if case .failed = self { return true }
        return false
    }

    var isBusy: Bool {
        switch self {
        case .downloading, .installing: return true
        case .idle, .failed: return false
        }
    }

    /// Natpis gumba. Nakon greške gumb vodi na ručno preuzimanje sa stranice.
    var buttonLabel: String {
        switch self {
        case .idle: return "Ažuriraj"
        case .downloading(let p): return "Preuzimam… \(Int((p * 100).rounded())) %"
        case .installing: return "Ponovno pokrećem…"
        case .failed: return "Preuzmi ručno"
        }
    }
}

/// Ažuriranje jednim klikom: skine `.zip` iz GitHub releasea, provjeri ga (veličina,
/// SHA-256, verzija, potpis), raspakira pokraj aplikacije i pokrene mali `/bin/sh` koji
/// pričeka da se app ugasi, zamijeni `.app` novim i otvori ga s `--after-update`.
///
/// Datoteka koju skine app (a ne preglednik) nema `com.apple.quarantine`, pa nova verzija
/// prolazi bez „Open Anyway”. Do zamjene se postojeća app ne dira — svaka greška prije toga
/// ostavlja sve kako je bilo.
enum Updater {
    /// Argument kojim pomoćna skripta otvara novu verziju — `restoreSession` tad ne piše
    /// da je računalo bilo ugašeno.
    static let afterUpdateArgument = "--after-update"

    static var launchedAfterUpdate: Bool {
        CommandLine.arguments.contains(afterUpdateArgument)
    }

    struct Failure: LocalizedError {
        let message: String
        var errorDescription: String? { message }
    }

    /// Pripremi novu verziju i pokreni skriptu koja je postavi. Na uspjeh pozivatelj
    /// odmah ugasi aplikaciju (skripta čeka njen izlaz).
    static func prepare(
        _ update: AvailableUpdate,
        progress: @escaping @Sendable (Double) -> Void
    ) async throws {
        guard let asset = update.asset else {
            throw Failure(message: "Release nema datoteku \(UpdateChecker.assetName).")
        }
        let fm = FileManager.default
        let target = Bundle.main.bundleURL
        guard target.pathExtension == "app" else {
            throw Failure(message: "Aplikacija nije pokrenuta iz .app bundle-a.")
        }
        let parent = target.deletingLastPathComponent()
        guard fm.isWritableFile(atPath: parent.path) else {
            throw Failure(message: "Nemam pravo pisanja u \(parent.path).")
        }

        // Privremeni folder na istom disku kao app — zamjena je onda samo preimenovanje.
        let work = try fm.url(
            for: .itemReplacementDirectory, in: .userDomainMask, appropriateFor: target, create: true
        )
        do {
            let data = try await download(asset, progress: progress)
            let zip = work.appendingPathComponent(UpdateChecker.assetName)
            try data.write(to: zip)

            let extracted = work.appendingPathComponent("extracted", isDirectory: true)
            try run("/usr/bin/ditto", ["-x", "-k", zip.path, extracted.path])
            let newApp = extracted.appendingPathComponent(target.lastPathComponent)
            guard fm.fileExists(atPath: newApp.path) else {
                throw Failure(message: "U arhivi nema \(target.lastPathComponent).")
            }
            try verifyBundle(newApp, version: update.version)

            try launchSwapScript(newApp: newApp, target: target, work: work)
        } catch {
            try? fm.removeItem(at: work)
            throw error
        }
    }

    // MARK: - Koraci

    private static func download(
        _ asset: UpdateAsset,
        progress: @escaping @Sendable (Double) -> Void
    ) async throws -> Data {
        var request = URLRequest(url: asset.url, timeoutInterval: 60)
        request.setValue("LloydsTracker", forHTTPHeaderField: "User-Agent")
        let (bytes, response) = try await URLSession.shared.bytes(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else {
            throw Failure(message: "Preuzimanje nije uspjelo (HTTP \((response as? HTTPURLResponse)?.statusCode ?? 0)).")
        }
        var data = Data()
        data.reserveCapacity(asset.size)
        var reported = 0
        for try await byte in bytes {
            data.append(byte)
            // Javlja se svakih 64 KB, ne za svaki bajt.
            if data.count - reported >= 64 * 1024 {
                reported = data.count
                progress(min(1, Double(data.count) / Double(max(asset.size, 1))))
            }
        }
        progress(1)

        guard data.count == asset.size else {
            throw Failure(message: "Preuzeta datoteka nije cijela (\(data.count) od \(asset.size) B).")
        }
        if let expected = asset.sha256 {
            let actual = SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
            guard actual == expected else {
                throw Failure(message: "Preuzeta datoteka se ne poklapa s releaseom (SHA-256).")
            }
        }
        return data
    }

    /// Nova app mora biti ista aplikacija, najavljene verzije i s ispravnim potpisom.
    private static func verifyBundle(_ app: URL, version: String) throws {
        guard let info = NSDictionary(contentsOf: app.appendingPathComponent("Contents/Info.plist")),
              info["CFBundleIdentifier"] as? String == Bundle.main.bundleIdentifier else {
            throw Failure(message: "Preuzeta aplikacija nije Lloyds Tracker.")
        }
        guard info["CFBundleShortVersionString"] as? String == version else {
            throw Failure(message: "Preuzeta aplikacija nije verzija \(version).")
        }
        try run("/usr/bin/codesign", ["--verify", "--deep", "--strict", app.path])
    }

    /// Skripta je odvojen proces — ostaje živa kad se app ugasi. Čeka izlaz aplikacije
    /// (najdulje minutu), staru app makne u privremeni folder, novu stavi na njeno mjesto
    /// i otvori je. Ako zamjena ne uspije, stara se vraća.
    private static func launchSwapScript(newApp: URL, target: URL, work: URL) throws {
        let script = """
        pid="$1"; new="$2"; target="$3"; work="$4"
        i=0
        while kill -0 "$pid" 2>/dev/null; do
            i=$((i + 1))
            [ "$i" -gt 300 ] && exit 1
            sleep 0.2
        done
        if mv "$target" "$work/old.app"; then
            if ! mv "$new" "$target"; then
                mv "$work/old.app" "$target"
            fi
        fi
        open "$target" --args \(afterUpdateArgument)
        rm -rf "$work"
        """
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = [
            "-c", script, "lloyds-tracker-update",
            String(ProcessInfo.processInfo.processIdentifier), newApp.path, target.path, work.path,
        ]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
    }

    private static func run(_ tool: String, _ arguments: [String]) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: tool)
        process.arguments = arguments
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else {
            let name = (tool as NSString).lastPathComponent
            throw Failure(message: "\(name) nije uspio (kod \(process.terminationStatus)).")
        }
    }

    /// Kratka poruka za korisnika.
    static func message(_ error: Error) -> String {
        if let failure = error as? Failure { return failure.message }
        if error is URLError { return "Preuzimanje nije uspjelo (nema mreže?)." }
        return error.localizedDescription
    }
}
