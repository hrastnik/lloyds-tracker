import Foundation

/// Nova verzija objavljena na GitHubu.
struct AvailableUpdate: Equatable {
    var version: String
    /// Release stranica s .zip / .exe / .tar.gz za preuzimanje.
    var url: URL
    /// Datoteka ovog sustava u releaseu — iz nje se app sama ažurira (`Updater`). nil =
    /// release je nema, pa ostaje samo ručno preuzimanje sa stranice.
    var asset: UpdateAsset?
}

/// Datoteka u GitHub releaseu: odakle se skida i čime se provjerava da je stigla cijela.
struct UpdateAsset: Equatable {
    var url: URL
    var size: Int
    /// SHA-256 u hex obliku (GitHub `digest` "sha256:…"); nil ako ga API ne vrati.
    var sha256: String?
}

/// Provjera nove verzije preko GitHub API-ja (zadnji release). Klikom na „Ažuriraj”
/// `Updater` skine datoteku ovog sustava i zamijeni aplikaciju.
enum UpdateChecker {
    /// Ime macOS datoteke u releaseu (vidi `.github/workflows/release.yml`).
    static let assetName = "LloydsTracker-macOS-arm64.zip"

    static let latestReleaseAPI = URL(string: "https://api.github.com/repos/hrastnik/lloyds-tracker/releases/latest")!
    /// Ako odgovor nema `html_url`, vodi na zadnji release.
    static let latestReleasePage = URL(string: "https://github.com/hrastnik/lloyds-tracker/releases/latest")!

    /// Verzija ove aplikacije iz Info.plista; nil kad se pokreće izvan .app bundle-a
    /// (`swift run`), pa se tad i ne provjerava.
    static var currentVersion: String? {
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String
    }

    /// Zadnji objavljeni release — verzija bez "v" (tag `v1.7.0` → "1.7.0").
    static func fetchLatest() async throws -> AvailableUpdate {
        var request = URLRequest(url: latestReleaseAPI, timeoutInterval: 15)
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        request.setValue("LloydsTracker", forHTTPHeaderField: "User-Agent")
        let (data, response) = try await URLSession.shared.data(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else {
            throw URLError(.badServerResponse)
        }
        struct Asset: Decodable {
            let name: String
            let size: Int
            let digest: String?
            let browser_download_url: URL
        }
        struct Release: Decodable {
            let tag_name: String
            let html_url: URL?
            let assets: [Asset]?
        }
        let release = try JSONDecoder().decode(Release.self, from: data)
        let tag = release.tag_name
        let version = tag.hasPrefix("v") ? String(tag.dropFirst()) : tag
        let asset = release.assets?.first { $0.name == assetName }.map {
            UpdateAsset(url: $0.browser_download_url, size: $0.size, sha256: sha256(fromDigest: $0.digest))
        }
        return AvailableUpdate(version: version, url: release.html_url ?? latestReleasePage, asset: asset)
    }

    /// "sha256:ab12…" → "ab12…"; drugi algoritmi (ili ništa) → nil.
    static func sha256(fromDigest digest: String?) -> String? {
        guard let digest, digest.hasPrefix("sha256:") else { return nil }
        return String(digest.dropFirst("sha256:".count)).lowercased()
    }

    /// Usporedba po brojevima ("1.10.0" je novija od "1.9.2"); dio koji nedostaje je 0.
    static func isNewer(_ a: String, than b: String) -> Bool {
        let pa = parts(a), pb = parts(b)
        for i in 0..<max(pa.count, pb.count) {
            let x = i < pa.count ? pa[i] : 0
            let y = i < pb.count ? pb[i] : 0
            if x != y { return x > y }
        }
        return false
    }

    private static func parts(_ version: String) -> [Int] {
        version.split(separator: ".").map { Int($0.prefix { $0.isNumber }) ?? 0 }
    }
}
