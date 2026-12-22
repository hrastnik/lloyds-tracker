use std::cell::{Cell, RefCell};
use std::collections::HashSet;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use chrono::{DateTime, Local};
use serde::de::DeserializeOwned;
use uuid::Uuid;

use crate::models::{AppSettings, Entry, SavedSession};
use crate::theme::Fmt;

/// JSON pohrana u `$XDG_DATA_HOME/LloydsTracker/` (praktički `~/.local/share/LloydsTracker/`).
/// Isti format kao macOS `~/Library/Application Support/LloydsTracker/` i Windows
/// `%APPDATA%\LloydsTracker\` — datoteke se mogu prenositi među portovima. Dnevni logovi mogu
/// biti i u folderu iz postavki (`AppSettings::log_folder`); postavke, povijest i sesija su
/// uvijek ovdje.
pub struct Store;

thread_local! {
    /// Folder u koji se trenutno upisuju dnevni logovi (None = zadani).
    static LOG_DIRECTORY: RefCell<Option<PathBuf>> = const { RefCell::new(None) };
    static LOG_FOLDER_UNAVAILABLE: Cell<bool> = const { Cell::new(false) };
}

impl Store {
    pub fn directory() -> PathBuf {
        let base = std::env::var_os("XDG_DATA_HOME")
            .map(PathBuf::from)
            .filter(|p| p.is_absolute())
            .unwrap_or_else(|| {
                let home = std::env::var_os("HOME").map(PathBuf::from).unwrap_or_default();
                home.join(".local").join("share")
            });
        let dir = base.join("LloydsTracker");
        let _ = fs::create_dir_all(&dir);
        dir
    }

    pub fn day_key(date: DateTime<Local>) -> String {
        Fmt::day_key(date)
    }

    pub fn day_path(key: &str) -> PathBuf {
        Self::log_directory().join(format!("{key}.json"))
    }

    pub fn load_day(key: &str) -> Vec<Entry> {
        // Nestali folder (odspojen disk) nije prazan dan — inače bi idući zapis, kad se disk
        // vrati, prebrisao cijeli dan samo novim unosom.
        if Self::has_custom_log_directory() && !Self::log_directory().is_dir() {
            Self::fall_back_to_default_folder();
        }
        let mut entries: Vec<Entry> = load(&Self::day_path(key)).unwrap_or_default();
        entries.sort_by_key(|e| e.start);
        entries
    }

    pub fn save_day(key: &str, entries: &[Entry]) {
        if Self::write_day(key, entries) || !Self::has_custom_log_directory() {
            return;
        }
        // U odabrani folder se ne može pisati — dan se spremi u zadani, a vrati se natrag
        // čim je folder opet dostupan (`use_log_folder`).
        Self::fall_back_to_default_folder();
        let both = merged(entries, &Self::load_day(key));
        Self::write_day(key, &both);
    }

    fn write_day(key: &str, entries: &[Entry]) -> bool {
        let mut sorted = entries.to_vec();
        sorted.sort_by_key(|e| e.start);
        match serde_json::to_string_pretty(&sorted) {
            Ok(json) => write_atomic(&Self::day_path(key), &json),
            Err(_) => false,
        }
    }

    // MARK: Folder s logovima

    /// Folder u koji se trenutno upisuju dnevni logovi — odabrani, ili zadani dok odabrani
    /// nije dostupan.
    pub fn log_directory() -> PathBuf {
        LOG_DIRECTORY
            .with_borrow(|d| d.clone())
            .unwrap_or_else(Self::directory)
    }

    fn has_custom_log_directory() -> bool {
        LOG_DIRECTORY.with_borrow(|d| d.is_some())
    }

    /// Odabrani folder nije dostupan (odspojen disk, obrisan, bez prava pisanja) — logovi
    /// privremeno idu u zadani.
    pub fn log_folder_unavailable() -> bool {
        LOG_FOLDER_UNAVAILABLE.get()
    }

    /// Prebaci logove na `path` (prazno = zadani folder) i preseli onamo one iz zadanog
    /// foldera — i kod promjene lokacije i kod povratka nedostupnog foldera. Vraća broj
    /// logova koji se nisu dali preseliti.
    pub fn use_log_folder(path: &str) -> usize {
        LOG_DIRECTORY.set(None);
        LOG_FOLDER_UNAVAILABLE.set(false);
        if path.is_empty() {
            return 0;
        }
        if !Self::is_writable_folder(path) {
            LOG_FOLDER_UNAVAILABLE.set(true);
            return 0;
        }
        LOG_DIRECTORY.set(Some(PathBuf::from(path)));
        Self::move_logs(&Self::directory(), Path::new(path))
    }

    /// Folder postoji i u njega se stvarno može pisati (probni zapis — prava sama po sebi ne
    /// govore ništa o mrežnom disku ni o disku montiranom samo za čitanje). Ne stvara se:
    /// nepostojeći folder je najčešće odspojen disk.
    pub fn is_writable_folder(path: &str) -> bool {
        let folder = Path::new(path);
        folder.is_absolute() && folder.is_dir() && with_probe(folder, |_| true) == Some(true)
    }

    /// Isti folder, i kad je putanja drukčija (simbolički link, bind mount). `None` = u `a` se
    /// ne može pisati.
    pub fn is_same_folder(a: &Path, b: &Path) -> Option<bool> {
        with_probe(a, |name| b.join(name).exists())
    }

    /// Preseli dnevne logove. Dan koji na odredištu već postoji se spoji, ništa se ne
    /// prebriše; datoteka koja nije ispravan log ostaje gdje je. Vraća broj nepreseljenih.
    pub fn move_logs(source: &Path, target: &Path) -> usize {
        let Ok(dir) = fs::read_dir(source) else { return 0 };
        let mut logs: Vec<String> = dir
            .flatten()
            .filter_map(|e| e.file_name().into_string().ok())
            .filter(|name| is_log_name(name))
            .collect();
        logs.sort();
        if logs.is_empty() {
            return 0;
        }
        match Self::is_same_folder(target, source) {
            None => logs.len(),
            Some(true) => 0,
            Some(false) => logs
                .iter()
                .filter(|name| !move_log(&source.join(name), &target.join(name)))
                .count(),
        }
    }

    fn fall_back_to_default_folder() {
        eprintln!(
            "LloydsTracker: folder s logovima nije dostupan: {}",
            Self::log_directory().display()
        );
        LOG_DIRECTORY.set(None);
        LOG_FOLDER_UNAVAILABLE.set(true);
    }

    // MARK: Settings

    fn settings_path() -> PathBuf {
        Self::directory().join("settings.json")
    }

    pub fn load_settings() -> AppSettings {
        load(&Self::settings_path()).unwrap_or_default()
    }

    pub fn save_settings(settings: &AppSettings) {
        if let Ok(json) = serde_json::to_string_pretty(settings) {
            write_atomic(&Self::settings_path(), &json);
        }
    }

    // MARK: History

    fn history_path() -> PathBuf {
        Self::directory().join("history.json")
    }

    pub fn load_history() -> Vec<String> {
        load(&Self::history_path()).unwrap_or_default()
    }

    pub fn save_history(history: &[String]) {
        if let Ok(json) = serde_json::to_string_pretty(history) {
            write_atomic(&Self::history_path(), &json);
        }
    }

    // MARK: Sesija

    fn session_path() -> PathBuf {
        Self::directory().join("session.json")
    }

    pub fn load_session() -> Option<SavedSession> {
        load(&Self::session_path())
    }

    /// `None` briše datoteku — tracking nije u tijeku.
    pub fn save_session(session: Option<&SavedSession>) {
        match session {
            None => {
                let _ = fs::remove_file(Self::session_path());
            }
            Some(session) => {
                if let Ok(json) = serde_json::to_string_pretty(session) {
                    write_atomic(&Self::session_path(), &json);
                }
            }
        }
    }
}

// MARK: Selidba logova

/// Čita i piše umjesto `rename` — odredište je često na drugom disku.
fn move_log(source: &Path, target: &Path) -> bool {
    let Ok(mut data) = fs::read_to_string(source) else { return false };
    let Ok(entries) = serde_json::from_str::<Vec<Entry>>(&data) else { return false };
    match fs::read_to_string(target) {
        Err(e) if e.kind() == io::ErrorKind::NotFound => {}
        Err(_) => return false,
        Ok(s) => {
            let Ok(existing) = serde_json::from_str::<Vec<Entry>>(&s) else { return false };
            let Ok(both) = serde_json::to_string_pretty(&merged(&entries, &existing)) else { return false };
            data = both;
        }
    }
    // Original se briše tek kad je zapis na odredištu uspio.
    write_atomic(target, &data) && fs::remove_file(source).is_ok()
}

/// Unosi iz oba popisa; kod istog `id`-a vrijedi `entries`.
fn merged(entries: &[Entry], other: &[Entry]) -> Vec<Entry> {
    let ids: HashSet<_> = entries.iter().map(|e| e.id).collect();
    let mut both = entries.to_vec();
    both.extend(other.iter().filter(|e| !ids.contains(&e.id)).cloned());
    both.sort_by_key(|e| e.start);
    both
}

/// `2026-07-15.json`
fn is_log_name(name: &str) -> bool {
    name.strip_suffix(".json").is_some_and(|day| {
        day.len() == 10
            && day
                .bytes()
                .enumerate()
                .all(|(i, b)| if i == 4 || i == 7 { b == b'-' } else { b.is_ascii_digit() })
    })
}

/// Zapiše praznu probnu datoteku, pozove `body` s njezinim imenom i obriše je. `None` = u
/// folder se ne može pisati.
fn with_probe<T>(folder: &Path, body: impl FnOnce(&str) -> T) -> Option<T> {
    let name = format!(".lloyds-tracker-{}", Uuid::new_v4());
    let probe = folder.join(&name);
    fs::write(&probe, "").ok()?;
    let result = body(&name);
    let _ = fs::remove_file(&probe);
    Some(result)
}

// MARK: Pokvarene datoteke

/// Nepostojeća datoteka → `None`. Datoteka koja se ne da pročitati ili dekodirati (krnja,
/// ručno pokvarena, novija shema) se makne u stranu prije nego što vrati `None` — inače bi je
/// sljedeći zapis prebrisao praznim danom / defaultnim postavkama.
fn load<T: DeserializeOwned>(path: &Path) -> Option<T> {
    match fs::read_to_string(path) {
        Err(e) if e.kind() == io::ErrorKind::NotFound => None,
        Ok(s) => match serde_json::from_str(&s) {
            Ok(value) => Some(value),
            Err(_) => {
                quarantine(path);
                None
            }
        },
        Err(_) => {
            quarantine(path);
            None
        }
    }
}

/// `2026-07-20.json` → `2026-07-20.json.corrupt-20260720-143000` (ne završava na `.json`,
/// pa je app više ne čita ni ne prepisuje).
fn quarantine(path: &Path) {
    let mut name = path.file_name().unwrap_or_default().to_os_string();
    name.push(format!(".corrupt-{}", Local::now().format("%Y%m%d-%H%M%S")));
    let target = path.with_file_name(name);
    match fs::rename(path, &target) {
        Ok(()) => eprintln!(
            "LloydsTracker: neispravan {} premješten u {}",
            path.display(),
            target.display()
        ),
        Err(e) => eprintln!(
            "LloydsTracker: neispravan {} se ne da premjestiti: {e}",
            path.display()
        ),
    }
}

/// Upis preko temp datoteke + rename, da pad usred pisanja ne ostavi krnji JSON.
/// Neuspjeh samo vrati `false` — tracker nikad ne smije pasti zbog zapisa na disk.
fn write_atomic(path: &Path, contents: &str) -> bool {
    let tmp = path.with_extension("json.tmp");
    let written = fs::write(&tmp, contents).and_then(|()| fs::rename(&tmp, path)).is_ok();
    if !written {
        let _ = fs::remove_file(&tmp);
    }
    written
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::EntryKind;
    use chrono::{Duration, TimeZone};

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("lloyds-store-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn names(dir: &Path) -> Vec<String> {
        let mut v: Vec<String> = fs::read_dir(dir)
            .unwrap()
            .map(|e| e.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        v.sort();
        v
    }

    #[test]
    fn corrupt_file_is_moved_aside() {
        let dir = temp_dir("corrupt");
        let day = dir.join("2026-10-03.json");

        // Nepostojeći → None, ništa se ne stvara.
        assert!(load::<Vec<Entry>>(&day).is_none());
        assert!(names(&dir).is_empty());

        // Ispravan → učita se, ostaje gdje je.
        fs::write(&day, "[]").unwrap();
        assert_eq!(load::<Vec<Entry>>(&day).map(|v| v.len()), Some(0));
        assert_eq!(names(&dir), ["2026-10-03.json"]);

        // Pokvaren → None + premješten, sadržaj sačuvan; sljedeći zapis ga ne dira.
        fs::write(&day, "[{\"broken\": ").unwrap();
        assert!(load::<Vec<Entry>>(&day).is_none());
        let files = names(&dir);
        assert_eq!(files.len(), 1);
        assert!(files[0].starts_with("2026-10-03.json.corrupt-"), "{files:?}");
        assert_eq!(fs::read_to_string(dir.join(&files[0])).unwrap(), "[{\"broken\": ");
        write_atomic(&day, "[]");
        assert_eq!(names(&dir).len(), 2);

        // Prazna datoteka i "null" su isto pokvareni (app ih nikad ne piše).
        let settings = dir.join("settings.json");
        fs::write(&settings, "").unwrap();
        assert!(load::<AppSettings>(&settings).is_none());
        let history = dir.join("history.json");
        fs::write(&history, "null").unwrap();
        assert!(load::<Vec<String>>(&history).is_none());
        let files = names(&dir);
        assert!(files.iter().any(|f| f.starts_with("settings.json.corrupt-")), "{files:?}");
        assert!(files.iter().any(|f| f.starts_with("history.json.corrupt-")), "{files:?}");

        let _ = fs::remove_dir_all(&dir);
    }

    fn entry(text: &str, hour: i64) -> Entry {
        let start = Local.with_ymd_and_hms(2026, 1, 1, 8, 0, 0).unwrap() + Duration::hours(hour);
        Entry::new(start, start + Duration::minutes(15), text.to_string(), EntryKind::Work)
    }

    fn write_log(dir: &Path, day: &str, entries: &[Entry]) {
        assert!(write_atomic(&dir.join(format!("{day}.json")), &serde_json::to_string(entries).unwrap()));
    }

    fn texts(path: &Path) -> Vec<String> {
        let entries: Vec<Entry> = serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap();
        entries.into_iter().map(|e| e.text).collect()
    }

    #[test]
    fn logs_move_and_merge() {
        let root = temp_dir("move");
        let (a, b) = (root.join("a"), root.join("b č"));
        fs::create_dir_all(&a).unwrap();
        fs::create_dir_all(&b).unwrap();
        let shared = entry("staro", 2);
        let mut edited = shared.clone();
        edited.text = "novo".into();
        write_log(&a, "2026-01-01", &[entry("jedan", 1), edited]);
        write_log(&b, "2026-01-01", &[shared, entry("tri", 3)]);
        write_log(&a, "2026-01-02", &[entry("sam", 1)]);
        fs::write(a.join("2026-01-03.json"), "krnje").unwrap();
        fs::write(a.join("settings.json"), "{}").unwrap();

        // Isti folder preko drugog puta — ništa se ne smije obrisati.
        let link = root.join("link");
        std::os::unix::fs::symlink(&a, &link).unwrap();
        assert_eq!(Store::move_logs(&a, &link), 0);
        assert_eq!(names(&a).len(), 4);

        // Neispravan log ostaje i broji se; postavke se ne diraju; isti dan se spoji.
        assert_eq!(Store::move_logs(&a, &b), 1);
        assert_eq!(names(&a), ["2026-01-03.json", "settings.json"]);
        assert_eq!(names(&b), ["2026-01-01.json", "2026-01-02.json"]);
        assert_eq!(texts(&b.join("2026-01-01.json")), ["jedan", "novo", "tri"]);

        // Odredište ne postoji → ništa se ne seli.
        assert_eq!(Store::move_logs(&b, &root.join("nema")), 2);
        assert_eq!(names(&b).len(), 2);
        assert!(!Store::is_writable_folder(root.join("nema").to_str().unwrap()));
        assert!(!Store::is_writable_folder("relativno"));

        let _ = fs::remove_dir_all(&root);
    }

    /// Jedini test koji dira `XDG_DATA_HOME` (vrijedi za cijeli proces).
    #[test]
    fn unavailable_folder_falls_back_and_returns() {
        let root = temp_dir("fallback");
        std::env::set_var("XDG_DATA_HOME", &root);
        let default = Store::directory();
        assert!(default.starts_with(&root));
        let chosen = root.join("disk");
        fs::create_dir_all(&chosen).unwrap();

        Store::save_day("2026-01-01", &[entry("jedan", 1)]);
        assert_eq!(Store::use_log_folder(chosen.to_str().unwrap()), 0);
        assert_eq!(names(&chosen), ["2026-01-01.json"]);
        assert!(names(&default).is_empty());

        // Disk nestane: zapis ide u zadani folder, a nestali se ne stvara.
        let unplugged = root.join("odspojen");
        fs::rename(&chosen, &unplugged).unwrap();
        Store::save_day("2026-01-01", &[entry("dva", 2)]);
        assert!(Store::log_folder_unavailable());
        assert_eq!(names(&default), ["2026-01-01.json"]);
        assert!(!chosen.exists());

        // Vrati se: dan se spoji s onim na disku.
        fs::rename(&unplugged, &chosen).unwrap();
        assert_eq!(Store::use_log_folder(chosen.to_str().unwrap()), 0);
        assert!(!Store::log_folder_unavailable());
        assert_eq!(texts(&chosen.join("2026-01-01.json")), ["jedan", "dva"]);
        assert!(names(&default).is_empty());

        // Natrag na zadani.
        assert_eq!(Store::use_log_folder(""), 0);
        assert_eq!(Store::move_logs(&chosen, &Store::log_directory()), 0);
        assert_eq!(names(&default), ["2026-01-01.json"]);

        let _ = fs::remove_dir_all(&root);
    }
}
