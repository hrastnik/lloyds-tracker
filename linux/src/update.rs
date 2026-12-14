use std::time::Duration;

use serde::Deserialize;

/// Nova verzija objavljena na GitHubu.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AvailableUpdate {
    pub version: String,
    /// Release stranica s .zip / .exe / .tar.gz za preuzimanje.
    pub url: String,
    /// Datoteka ovog sustava u releaseu — iz nje se app sama ažurira (`Updater`). None =
    /// release je nema, pa ostaje samo ručno preuzimanje sa stranice.
    pub asset: Option<UpdateAsset>,
}

/// Datoteka u GitHub releaseu: odakle se skida i čime se provjerava da je stigla cijela.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UpdateAsset {
    pub url: String,
    pub size: u64,
    /// SHA-256 u hex obliku (GitHub `digest` "sha256:…"); None ako ga API ne vrati.
    pub sha256: Option<String>,
}

/// Provjera nove verzije preko GitHub API-ja (zadnji release). Klikom na „Ažuriraj”
/// `Updater` skine datoteku ovog sustava i zamijeni aplikaciju.
pub struct UpdateChecker;

impl UpdateChecker {
    /// Ime Linux datoteke u releaseu (vidi `.github/workflows/release.yml` i `build.sh`).
    pub const ASSET_NAME: &'static str = "lloyds-tracker-linux-x86_64.tar.gz";

    pub const LATEST_RELEASE_API: &'static str =
        "https://api.github.com/repos/hrastnik/lloyds-tracker/releases/latest";
    /// Ako odgovor nema `html_url`, vodi na zadnji release.
    pub const LATEST_RELEASE_PAGE: &'static str =
        "https://github.com/hrastnik/lloyds-tracker/releases/latest";

    /// Verzija ove aplikacije iz `Cargo.toml` (release CI u nju upiše verziju iz taga).
    /// Za razliku od macOS-a (`swift run` nema Info.plist) uvijek je poznata.
    pub fn current_version() -> &'static str {
        env!("CARGO_PKG_VERSION")
    }

    /// Zadnji objavljeni release — verzija bez "v" (tag `v1.7.0` → "1.7.0"). Blokira do
    /// 15 s, pa se zove s pomoćnog threada (vidi `main.rs`).
    pub fn fetch_latest() -> Result<AvailableUpdate, String> {
        #[derive(Deserialize)]
        struct Asset {
            name: String,
            size: u64,
            digest: Option<String>,
            browser_download_url: String,
        }
        #[derive(Deserialize)]
        struct Release {
            tag_name: String,
            html_url: Option<String>,
            #[serde(default)]
            assets: Vec<Asset>,
        }

        let agent: ureq::Agent = ureq::Agent::config_builder()
            .timeout_global(Some(Duration::from_secs(15)))
            .user_agent("LloydsTracker")
            .build()
            .into();
        let mut response = agent
            .get(Self::LATEST_RELEASE_API)
            .header("Accept", "application/vnd.github+json")
            .call()
            .map_err(|e| e.to_string())?;
        if response.status() != 200 {
            return Err(format!("HTTP {}", response.status()));
        }
        let body = response.body_mut().read_to_string().map_err(|e| e.to_string())?;
        let release: Release = serde_json::from_str(&body).map_err(|e| e.to_string())?;

        let tag = release.tag_name;
        let version = tag.strip_prefix('v').unwrap_or(&tag).to_string();
        let asset = release.assets.into_iter().find(|a| a.name == Self::ASSET_NAME).map(|a| UpdateAsset {
            url: a.browser_download_url,
            size: a.size,
            sha256: Self::sha256_from_digest(a.digest.as_deref()),
        });
        Ok(AvailableUpdate {
            version,
            url: release.html_url.unwrap_or_else(|| Self::LATEST_RELEASE_PAGE.to_string()),
            asset,
        })
    }

    /// "sha256:ab12…" → "ab12…"; drugi algoritmi (ili ništa) → None.
    pub fn sha256_from_digest(digest: Option<&str>) -> Option<String> {
        digest?.strip_prefix("sha256:").map(str::to_ascii_lowercase)
    }

    /// Usporedba po brojevima ("1.10.0" je novija od "1.9.2"); dio koji nedostaje je 0.
    pub fn is_newer(a: &str, b: &str) -> bool {
        let (pa, pb) = (parts(a), parts(b));
        for i in 0..pa.len().max(pb.len()) {
            let x = pa.get(i).copied().unwrap_or(0);
            let y = pb.get(i).copied().unwrap_or(0);
            if x != y {
                return x > y;
            }
        }
        false
    }

    /// Release stranica u zadanom pregledniku (kao "Otvori folder s podacima").
    pub fn open_page(url: &str) {
        let _ = gtk4::gio::AppInfo::launch_default_for_uri(url, None::<&gtk4::gio::AppLaunchContext>);
    }
}

// MARK: - Ažuriranje

/// Stanje „Ažuriraj” — isti tekstovi u pop-upu, meniju u traci i postavkama.
#[derive(Debug, Clone, PartialEq)]
pub enum UpdateInstallState {
    Idle,
    /// Udio preuzetog, 0…1.
    Downloading(f64),
    /// Nova verzija je postavljena, app se gasi i pomoćna skripta je pokreće.
    Installing,
    Failed(String),
}

impl UpdateInstallState {
    pub fn is_busy(&self) -> bool {
        matches!(self, Self::Downloading(_) | Self::Installing)
    }

    pub fn is_failed(&self) -> bool {
        matches!(self, Self::Failed(_))
    }

    /// Natpis gumba. Nakon greške gumb vodi na ručno preuzimanje sa stranice.
    pub fn button_label(&self) -> String {
        match self {
            Self::Idle => "Ažuriraj".into(),
            Self::Downloading(p) => format!("Preuzimam… {} %", (p * 100.0).round() as i64),
            Self::Installing => "Ponovno pokrećem…".into(),
            Self::Failed(_) => "Preuzmi ručno".into(),
        }
    }
}

/// Ažuriranje jednim klikom (kao macOS i Windows `Updater`): skine `.tar.gz` iz GitHub
/// releasea, provjeri ga (veličina, SHA-256), raspakira pokraj binaryja i novi binary
/// preimenuje preko trenutnog — Linux to dopušta i dok trenutni radi. Ikona i `.desktop`
/// se ne mijenjaju, pa `install.sh` ne treba. Novu verziju pokreće mali `sh` tek kad se
/// ova ugasi: GTK aplikacija je jedinstvena (D-Bus ime), pa bi je ranije pokretanje samo
/// probudilo.
pub struct Updater;

impl Updater {
    /// GTK odbija nepoznate argumente (`--after-update` na macOS-u i Windowsu), pa nova
    /// verzija ovo dobije kao varijablu okruženja — `restore_session` tad ne piše da je
    /// računalo bilo ugašeno.
    pub const AFTER_UPDATE_ENV: &'static str = "LLOYDS_TRACKER_AFTER_UPDATE";

    pub fn launched_after_update() -> bool {
        std::env::var_os(Self::AFTER_UPDATE_ENV).is_some()
    }

    /// Skine, provjeri i postavi novu verziju te pokrene skriptu koja je otvori nakon
    /// izlaza ove. Blokira (preuzimanje), pa se zove s pomoćnog threada; na uspjeh se app
    /// odmah gasi.
    pub fn install(update: &AvailableUpdate, progress: impl Fn(f64)) -> Result<(), String> {
        let asset = update
            .asset
            .as_ref()
            .ok_or_else(|| format!("Release nema datoteku {}.", UpdateChecker::ASSET_NAME))?;
        let exe = std::env::current_exe().map_err(|_| "Ne znam gdje je aplikacija.".to_string())?;
        let dir = exe.parent().ok_or("Ne znam gdje je aplikacija.")?.to_path_buf();

        // Privremeni folder pokraj binaryja — isti disk, pa je zamjena samo preimenovanje.
        let work = dir.join(format!(".lloyds-tracker-update-{}", std::process::id()));
        std::fs::create_dir_all(&work)
            .map_err(|_| format!("Nemam pravo pisanja u {}.", dir.display()))?;
        let result = Self::download(asset, &progress).and_then(|data| Self::swap(&data, &work, &exe));
        let _ = std::fs::remove_dir_all(&work);
        result?;
        Self::relaunch(&exe)
    }

    fn download(asset: &UpdateAsset, progress: &impl Fn(f64)) -> Result<Vec<u8>, String> {
        use std::io::Read;

        let agent: ureq::Agent = ureq::Agent::config_builder()
            .timeout_global(Some(Duration::from_secs(120)))
            .user_agent("LloydsTracker")
            .build()
            .into();
        let mut response = agent
            .get(&asset.url)
            .call()
            .map_err(|_| "Preuzimanje nije uspjelo (nema mreže?).".to_string())?;
        if response.status() != 200 {
            return Err(format!("Preuzimanje nije uspjelo (HTTP {}).", response.status()));
        }
        let mut reader = response.body_mut().with_config().limit(256 * 1024 * 1024).reader();
        let mut data = Vec::with_capacity(asset.size as usize);
        let mut buffer = [0u8; 64 * 1024];
        loop {
            let read = reader
                .read(&mut buffer)
                .map_err(|_| "Preuzimanje nije uspjelo (nema mreže?).".to_string())?;
            if read == 0 {
                break;
            }
            data.extend_from_slice(&buffer[..read]);
            progress((data.len() as f64 / asset.size.max(1) as f64).min(1.0));
        }
        progress(1.0);

        if data.len() as u64 != asset.size {
            return Err(format!("Preuzeta datoteka nije cijela ({} od {} B).", data.len(), asset.size));
        }
        if let Some(expected) = &asset.sha256 {
            let actual: String = ring::digest::digest(&ring::digest::SHA256, &data)
                .as_ref()
                .iter()
                .map(|b| format!("{b:02x}"))
                .collect();
            if &actual != expected {
                return Err("Preuzeta datoteka se ne poklapa s releaseom (SHA-256).".into());
            }
        }
        Ok(data)
    }

    /// Raspakira arhivu i novi binary preimenuje preko trenutnog (atomarno).
    fn swap(data: &[u8], work: &std::path::Path, exe: &std::path::Path) -> Result<(), String> {
        let archive = work.join(UpdateChecker::ASSET_NAME);
        std::fs::write(&archive, data).map_err(|_| "Ne mogu spremiti preuzetu datoteku.".to_string())?;
        let status = std::process::Command::new("tar")
            .arg("-xzf")
            .arg(&archive)
            .arg("-C")
            .arg(work)
            .status()
            .map_err(|_| "Nema programa tar.".to_string())?;
        if !status.success() {
            return Err("Arhiva se ne da raspakirati.".into());
        }
        // Arhiva ima jedan folder istog imena (`build.sh`), u njemu binary.
        let folder = UpdateChecker::ASSET_NAME.trim_end_matches(".tar.gz");
        let new_bin = work.join(folder).join("lloyds-tracker");
        if !new_bin.is_file() {
            return Err("U arhivi nema programa lloyds-tracker.".into());
        }
        std::fs::rename(&new_bin, exe).map_err(|_| format!("Ne mogu zamijeniti {}.", exe.display()))
    }

    /// Odvojen `sh` čeka da se ova instanca ugasi (najdulje minutu) i pokrene novu verziju.
    fn relaunch(exe: &std::path::Path) -> Result<(), String> {
        let script = r#"i=0
while kill -0 "$1" 2>/dev/null; do
    i=$((i + 1))
    [ "$i" -gt 300 ] && exit 1
    sleep 0.2
done
exec "$2""#;
        std::process::Command::new("sh")
            .arg("-c")
            .arg(script)
            .arg("lloyds-tracker-update")
            .arg(std::process::id().to_string())
            .arg(exe)
            .env(Self::AFTER_UPDATE_ENV, "1")
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .map(|_| ())
            .map_err(|_| "Nova verzija se ne može pokrenuti.".into())
    }
}

/// Svaki dio su samo vodeće znamenke ("2-beta" → 2), inače 0. Prazni dijelovi se
/// preskaču, kao Swiftov `split(separator:)`.
fn parts(version: &str) -> Vec<u64> {
    version
        .split('.')
        .filter(|p| !p.is_empty())
        .map(|p| {
            let digits: String = p.chars().take_while(char::is_ascii_digit).collect();
            digits.parse().unwrap_or(0)
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::UpdateChecker;

    #[test]
    fn digest_and_button_labels() {
        use super::UpdateInstallState;
        assert_eq!(UpdateChecker::sha256_from_digest(Some("sha256:AB12")), Some("ab12".into()));
        assert_eq!(UpdateChecker::sha256_from_digest(Some("md5:ab12")), None);
        assert_eq!(UpdateChecker::sha256_from_digest(None), None);
        assert_eq!(UpdateInstallState::Idle.button_label(), "Ažuriraj");
        assert_eq!(UpdateInstallState::Downloading(0.404).button_label(), "Preuzimam… 40 %");
        assert!(UpdateInstallState::Installing.is_busy());
        assert!(UpdateInstallState::Failed("x".into()).is_failed());
    }

    #[test]
    fn is_newer_compares_numerically() {
        assert!(UpdateChecker::is_newer("1.10.0", "1.9.2"));
        assert!(UpdateChecker::is_newer("1.7.0", "1.6.0"));
        assert!(UpdateChecker::is_newer("2", "1.9.9"));
        assert!(UpdateChecker::is_newer("1.6.1", "1.6"));
        assert!(!UpdateChecker::is_newer("1.6.0", "1.6.0"));
        assert!(!UpdateChecker::is_newer("1.6", "1.6.0"));
        assert!(!UpdateChecker::is_newer("1.9.2", "1.10.0"));
        assert!(!UpdateChecker::is_newer("1.6.0", "1.7.0"));
        // Dio su samo vodeće znamenke.
        assert!(UpdateChecker::is_newer("1.7.0-beta", "1.6.9"));
        assert!(!UpdateChecker::is_newer("1.6.0-beta", "1.6.0"));
    }
}
