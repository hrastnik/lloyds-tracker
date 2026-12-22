use std::path::Path;

use chrono::{DateTime, Datelike, Duration, Local, Timelike};
use uuid::Uuid;

use crate::autostart::LaunchAtLogin;
use crate::idle::IdleMonitor;
use crate::models::{
    AppSettings, ChronoRow, Entry, EntryKind, PendingPause, PromptRequest, PromptResult, PromptSpan, ReminderSnooze,
    SavedSession, PromptStyle, Summarize,
};
use crate::session::SessionMonitor;
use crate::store::Store;
use crate::theme::Fmt;
use crate::update::{AvailableUpdate, UpdateChecker, UpdateInstallState, Updater};

/// Koliko prije automatskog zaustavljanja iskoči upozorenje.
const AUTO_STOP_LEAD: f64 = 60.0;

/// Rupa između tickova (minute) nakon koje smatramo da je računalo spavalo (poklopac zatvoren).
const SLEEP_GAP_MINUTES: i64 = 30;

/// Tick je svake sekunde — veća rupa znači da je računalo u međuvremenu spavalo. Zaključavanje
/// uhvaćeno tek nakon takve rupe (poklopac zatvoren odmah nakon zaključavanja, ili zaključan
/// ekran kod buđenja) dogodilo se najkasnije kod zadnjeg ticka prije spavanja.
const LOCK_TICK_GAP_SECONDS: i64 = 5;

/// Trenutak zaključavanja uhvaćenog u ovom ticku — vidi `LOCK_TICK_GAP_SECONDS`.
fn lock_moment(previous_tick: Option<DateTime<Local>>, now: DateTime<Local>) -> DateTime<Local> {
    match previous_tick {
        Some(t) if now - t > Duration::seconds(LOCK_TICK_GAP_SECONDS) => t,
        _ => now,
    }
}

/// Rupa između tickova nakon koje odgođen podsjetnik računa da je korisnik bio odsutan
/// (računalo spavalo). Namjerno veća od `LOCK_TICK_GAP_SECONDS`: kratki zastoj glavne
/// petlje dok netko radi ne smije podsjetnik prikazati prije vremena.
const SNOOZE_SLEEP_GAP_SECONDS: i64 = 60;

/// Prva provjera nove verzije malo nakon pokretanja (da se app slegne), dalje jednom
/// dnevno; nakon neuspjele (nema mreže) opet za sat.
const UPDATE_FIRST_CHECK_DELAY: i64 = 15;
const UPDATE_CHECK_INTERVAL: i64 = 24 * 3600;
const UPDATE_RETRY_INTERVAL: i64 = 3600;

/// Stanje ikone u traci — pandan macOS SF Symbolima (`clock` / `clock.fill` /
/// `pause.circle.fill` / `moon.zzz.fill`) i Windows `TrayState`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum TrayState {
    Idle,
    Tracking,
    Paused,
    AwaitingReturn,
}

/// Pauza do zadanog vremena ili do ručnog nastavka. Swift ovdje koristi
/// `Date.distantFuture` kao sentinel; u Rustu je jasnije kao varijanta.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum PauseUntil {
    Until(DateTime<Local>),
    Indefinite,
}

/// Ono što engine traži od UI sloja. Engine nikad ne zove prozore izravno — vraća efekte
/// koje aplikacija primijeni **nakon** što otpusti `RefCell` posudbu. Bez toga bi svaki
/// callback iz prozora natrag u engine srušio program na dvostrukoj posudbi.
#[derive(Debug, Clone)]
pub enum Effect {
    ShowPrompt {
        request: PromptRequest,
        style: PromptStyle,
        history: Vec<String>,
    },
    ClosePrompt,
    /// Produži period vidljivog prompta do nove granice (skupno vrijeme).
    ExtendPrompt(DateTime<Local>),
    /// Vrati već otvoreni prompt u prvi plan — "Zapiši sada" dok prompt visi.
    FocusPrompt,
    ShowStartupReminder {
        day_title: String,
        start_options: Vec<DateTime<Local>>,
    },
    CloseStartupReminder,
    /// Svježa ponuda početaka za otvoreni podsjetnik — vidi
    /// `StartupReminder::update_start_options`.
    UpdateStartupReminderOptions(Vec<DateTime<Local>>),
    ShowAutoStopWarning {
        stop_at: DateTime<Local>,
        lead: f64,
    },
    CloseAutoStopWarning,
    /// Pitaj GitHub za zadnji release (na pomoćnom threadu) i rezultat vrati u
    /// [`TrackerEngine::on_update_checked`].
    CheckForUpdate,
    ShowUpdatePopup {
        update: AvailableUpdate,
        current_version: String,
    },
    CloseUpdatePopup,
    /// Release stranica nove verzije u pregledniku.
    OpenUpdatePage(String),
    /// Skini i postavi novu verziju (na pomoćnom threadu); napredak stiže u
    /// [`TrackerEngine::on_update_progress`], ishod u [`TrackerEngine::on_update_installed`].
    InstallUpdate(AvailableUpdate),
    /// Ugasi aplikaciju — nova verzija je postavljena i čeka izlaz ove.
    Quit,
    /// Pregled dana na zadanom danu — kraj dana ga otvara na dan koji je upravo zatvoren (nakon
    /// zadnjeg prompta koji je prenoćio to je jučer, ne današnji prazan dan).
    OpenSummary(DateTime<Local>),
    PlaySound,
}

pub struct TrackerEngine {
    // MARK: Javno stanje (UI ga čita nakon svakog poziva)
    pub is_tracking: bool,
    pub entries: Vec<Entry>,
    pub history: Vec<String>,
    pub pause_until: Option<PauseUntil>,
    pub next_prompt_at: Option<DateTime<Local>>,
    pub awaiting_return_since: Option<DateTime<Local>>,
    pub launch_at_login_status: Option<String>,
    /// Vrijeme automatskog zaustavljanja za trenutnu sesiju (None = isključeno).
    /// Produženja iz upozorenja mijenjaju samo ovo, ne i postavku.
    pub auto_stop_at: Option<DateTime<Local>>,
    pub settings: AppSettings,
    pub current_day_key: String,
    /// Novija verzija na GitHubu (None = nema je ili provjera nije rađena).
    pub available_update: Option<AvailableUpdate>,
    /// Ishod zadnje provjere nove verzije, za prikaz u postavkama.
    pub update_status: Option<String>,
    /// „Ažuriraj”: preuzimanje / ponovno pokretanje / greška (pop-up, traka, postavke).
    pub update_install: UpdateInstallState,
    /// Upozorenje o folderu s logovima za postavke (nedostupan, nepreseljeni logovi).
    pub log_folder_status: Option<String>,

    // MARK: Interno
    last_covered: DateTime<Local>,
    /// Kraj perioda vidljivog "običnog" prompta; produžuje se dok čeka odgovor.
    /// None znači da nema prompta koji se smije produžiti (npr. pauza/kraj dana).
    active_prompt_end: Option<DateTime<Local>>,
    /// Preskočeni periodi koji nisu susjedni sljedećem promptu (npr. između je pauza) —
    /// nose se dalje kao zasebni redovi dok se ne popune ili dok dan ne završi.
    carried_spans: Vec<PromptSpan>,
    /// Odsutnost čiji povratni prompt (rad prije odsutnosti) još nije odgovoren — ako ga
    /// zatvori Stop ili Pauza, rad prije odsutnosti se nosi dalje, a period kreće od povratka.
    pending_return: Option<PendingPause>,
    /// Dan je zatvoren, a zadnji prompt još čeka odgovor — više se ništa ne zakazuje, a
    /// dan se ne smije zatvoriti dvaput (tick bi inače u krug otvarao isti prompt).
    awaiting_final_answer: bool,
    paused_since: Option<DateTime<Local>>,
    is_locked: bool,
    locked_at: Option<DateTime<Local>>,
    auto_stop_warning_shown: bool,
    /// Vrijeme zadnjeg ticka — velika rupa do sljedećeg znači da je računalo spavalo.
    last_tick_at: Option<DateTime<Local>>,
    /// Dan (dayKey) za koji je podsjetnik na početak radnog dana odrađen — prikazan ili
    /// je dan u međuvremenu pokrenut. Drži se u memoriji: kod restarta aplikacije ulogu
    /// ionako preuzima podsjetnik kod pokretanja.
    workday_reminder_day_key: Option<String>,
    /// "Podsjeti za …" — do kad je podsjetnik odgođen. Drži se u memoriji: kod restarta
    /// aplikacije ionako iskoči podsjetnik kod pokretanja (to je i povratak za računalo).
    reminder_snoozed_until: Option<DateTime<Local>>,
    /// Za vrijeme odgode ekran je bio zaključan ili je računalo spavalo — povratak za
    /// računalo prikaže podsjetnik odmah, ne čeka zadano vrijeme.
    reminder_snooze_away: bool,
    /// Nakon buđenja se povratak prihvaća tek nakon par sekundi — zaključan ekran se zna
    /// uhvatiti tek koji tick nakon buđenja, a podsjetnik ne smije iskočiti ispod njega.
    reminder_return_not_before: Option<DateTime<Local>>,
    next_update_check_at: DateTime<Local>,
    update_check_in_flight: bool,
    /// Nova verzija čiji pop-up čeka da se makne prompt/podsjetnik.
    pending_update_popup: Option<AvailableUpdate>,
    /// Kraj perioda zadnjeg prompta dok dan čeka zadnji odgovor — sprema se uz sesiju.
    final_end: Option<DateTime<Local>>,
    /// Zadnje stanje zapisano u `session.json` (None = datoteke nema).
    saved_session: Option<SavedSession>,
    /// Dok odabrani folder s logovima nije dostupan — kad opet provjeriti je li se vratio.
    next_log_folder_check_at: Option<DateTime<Local>>,
    /// Prekinuta sesija je obnovljena — do tad tick ne radi ništa, da ne prebriše
    /// `session.json` niti ponudi podsjetnik prije nastavka.
    launched: bool,

    // MARK: Zrcalo stanja prozora (engine mora znati je li što otvoreno)
    prompt_visible: bool,
    reminder_visible: bool,
    /// Kad je podsjetnik prikazan i s kojom ponudom nadoknade — po tome se vidi je li
    /// otvoreni prozor u međuvremenu zastario (prenoćio, ili je radni dan tek počeo).
    reminder_shown_at: Option<DateTime<Local>>,
    /// Ponuda početaka u otvorenom podsjetniku (prazna = bez nadoknade).
    reminder_start_options: Vec<DateTime<Local>>,
    auto_stop_warning_visible: bool,

    effects: Vec<Effect>,
}

impl TrackerEngine {
    pub fn new() -> Self {
        let now = Local::now();
        let settings = Store::load_settings();
        let current_day_key = Store::day_key(now);
        let history = Store::load_history();

        // Postavke i stvarno stanje autostarta mogu se razići (prenesen `settings.json`,
        // obrisan `.desktop`, premješten binary, isključeno u desktopu, prvo pokretanje na
        // novom računalu) — zato se kod svakog pokretanja uskladi prema postavci.
        let launch_at_login_status = LaunchAtLogin::sync(settings.launch_at_login);

        let mut engine = TrackerEngine {
            is_tracking: false,
            entries: Vec::new(),
            history,
            pause_until: None,
            next_prompt_at: None,
            awaiting_return_since: None,
            launch_at_login_status,
            auto_stop_at: None,
            settings,
            current_day_key,
            available_update: None,
            update_status: None,
            update_install: UpdateInstallState::Idle,
            log_folder_status: None,
            last_covered: now,
            active_prompt_end: None,
            carried_spans: Vec::new(),
            pending_return: None,
            awaiting_final_answer: false,
            paused_since: None,
            is_locked: false,
            locked_at: None,
            auto_stop_warning_shown: false,
            last_tick_at: None,
            workday_reminder_day_key: None,
            reminder_snoozed_until: None,
            reminder_snooze_away: false,
            reminder_return_not_before: None,
            next_update_check_at: now + Duration::seconds(UPDATE_FIRST_CHECK_DELAY),
            update_check_in_flight: false,
            pending_update_popup: None,
            final_end: None,
            saved_session: None,
            next_log_folder_check_at: None,
            launched: false,
            prompt_visible: false,
            reminder_visible: false,
            reminder_shown_at: None,
            reminder_start_options: Vec::new(),
            auto_stop_warning_visible: false,
            effects: Vec::new(),
        };
        engine.open_log_folder(None);
        engine
    }

    /// Aplikacija prazni red efekata nakon svakog poziva u engine.
    pub fn take_effects(&mut self) -> Vec<Effect> {
        std::mem::take(&mut self.effects)
    }

    pub fn interval_seconds(&self) -> i64 {
        self.settings.interval_minutes * 60
    }

    // MARK: - Podsjetnik na pokretanju

    /// Nakon pokretanja: nastavi trackanje koje je prekinulo gašenje računala, a ako ga
    /// nema — podsjetnik na početak dana.
    pub fn launch(&mut self) {
        self.launched = true;
        self.restore_session(Local::now());
        self.show_startup_reminder_if_needed();
    }

    /// Pop-up podsjetnik na pokretanju — samo ako je uključen u postavkama, dan još nije
    /// pokrenut (da se ne zaboravi startati tracking) i radno vrijeme traje. Prije početka
    /// radnog dana šuti — javi se u zadano vrijeme (`check_workday_start`).
    pub fn show_startup_reminder_if_needed(&mut self) {
        let now = Local::now();
        if !self.settings.show_startup_reminder
            || self.is_tracking
            || self.prompt_visible
            || self.is_start_reminder_muted(now)
        {
            return;
        }
        if self.is_skipped_weekend(now) || self.is_before_workday(now) || self.is_after_workday(now) {
            return;
        }
        self.present_start_reminder(now);
    }

    // MARK: - Kontrole

    /// `backfill_from` (iz podsjetnika na početak radnog dana) pomiče početak trackanja
    /// unatrag — prompt odmah pita za završene blokove jutra, npr. 8:30–9:45 kod starta u
    /// 9:52 (tekući blok 9:45–10:00 ide u sljedeći prompt).
    pub fn start(&mut self, backfill_from: Option<DateTime<Local>>) {
        let now = Local::now();
        self.current_day_key = Store::day_key(now);
        self.entries = Store::load_day(&self.current_day_key);
        self.workday_reminder_day_key = Some(self.current_day_key.clone());
        self.close_reminder();
        // Ručni Start poništava i odgodu i "Ne prikazuj danas".
        self.clear_reminder_snooze();
        if !self.settings.start_reminder_muted_day.is_empty() {
            self.settings.start_reminder_muted_day.clear();
            Store::save_settings(&self.settings);
        }

        // Nadoknada vrijedi samo unutar današnjeg dana — sigurnosna ograda da početak
        // nikad ne padne u jučer (prvi prompt bi onda pitao za period od 25 h).
        let backfill = backfill_from.filter(|d| Store::day_key(*d) == self.current_day_key);

        // Trackaj od početka trenutnog intervala (npr. start u 9:56 uz 15 min → od 9:45).
        // Ako nakon toga već postoji neki unos, kreni od kraja zadnjeg unosa — kod
        // nadoknade da se popuni ostatak jutra, inače od početka trenutnog 5-min bloka
        // (da ne nastane dupli zapis).
        let mut cover_from = backfill.unwrap_or_else(|| grid_floor(now, self.interval_seconds()));
        // Unos upisan unaprijed (kraj iza sada) se ne računa — njega pokrije prvi prompt.
        if let Some(latest_end) = self.entries.iter().map(|e| e.end).filter(|end| *end <= now).max() {
            if latest_end > cover_from {
                cover_from = match backfill {
                    None => grid_floor(now, 300).max(latest_end),
                    Some(_) => latest_end,
                };
            }
        }
        self.last_covered = cover_from.min(now);
        self.pause_until = None;
        self.paused_since = None;
        self.awaiting_return_since = None;
        self.active_prompt_end = None;
        self.carried_spans.clear();
        self.pending_return = None;
        self.awaiting_final_answer = false;
        self.final_end = None;
        self.next_prompt_at = Some(self.aligned_next_prompt(now));
        self.auto_stop_warning_shown = false;
        self.auto_stop_at = self.next_auto_stop(now);
        self.is_tracking = true;
        self.persist_session();
        if backfill.is_some() {
            let note = format!("Nadoknada — na čemu si radio od {}?", Fmt::hhmm(self.last_covered));
            self.prompt_past_blocks(now, note);
        }
    }

    /// Odmah pita za završene blokove od `last_covered` do početka tekućeg bloka (nadoknada
    /// nakon starta od ranijeg vremena, nastavak nakon gašenja računala). Tekući blok ide u
    /// sljedeći prompt — ako ovaj dočeka njegovu granicu, period mu se samo produži.
    fn prompt_past_blocks(&mut self, now: DateTime<Local>, note: String) {
        let block_start = grid_floor(now, self.interval_seconds());
        self.absorb_manual_entries(block_start);
        if (block_start - self.last_covered).num_seconds() <= 60 {
            return;
        }
        self.active_prompt_end = Some(block_start);
        let mut request = PromptRequest::new(self.last_covered, Some(block_start));
        request.note = Some(note);
        request.allow_snooze = false;
        self.show_prompt(request);
    }

    pub fn stop(&mut self) {
        let now = Local::now();
        // Zaustavljanje u zadnjoj minuti prije auto-stopa (klik u upozorenju ili u meniju)
        // bilježi period do zakazanog vremena — inače dan završi minutu prije postavke
        // (npr. 16:59:46 umjesto 17:00).
        match self.auto_stop_at {
            Some(scheduled)
                if scheduled > now && (scheduled - now).num_milliseconds() as f64 / 1000.0 <= AUTO_STOP_LEAD =>
            {
                self.stop_at(scheduled, None)
            }
            _ => self.stop_at(now, None),
        }
    }

    /// `end_time` je kraj zadnjeg perioda — kod automatskog zaustavljanja to je zakazano
    /// vrijeme, a ne trenutak kad se odgovori na zadnji prompt (koji može biti i sutra).
    /// `note` zamjenjuje zadanu poruku zadnjeg prompta.
    fn stop_at(&mut self, end_time: DateTime<Local>, note: Option<String>) {
        if !self.is_tracking || self.awaiting_final_answer {
            return;
        }
        let now = Local::now();
        self.cancel_auto_stop();
        if self.pause_until.is_some() {
            self.end_manual_pause(end_time);
        }
        self.close_prompt();
        self.active_prompt_end = None;
        self.settle_pending_return();
        self.absorb_manual_entries(end_time);

        let period_start = self.last_covered;
        let mut period_end = end_time;
        // Ako je korisnik odsutan (idle/zaključan ekran), odsutnost bilježimo kao pauzu,
        // a pitamo samo za rad do trenutka odsutnosti — inače bi cijela odsutnost
        // završila kao "rad".
        if let Some(gap_start) = self.awaiting_return_since.take() {
            let pause_start = gap_start.max(period_start);
            if end_time > pause_start {
                self.record(pause_start, end_time, "Pauza (odsutnost)", EntryKind::Pause);
            }
            period_end = pause_start;
            self.last_covered = self.last_covered.max(end_time);
        }

        let has_period = (period_end - period_start).num_seconds() > 60;
        if has_period || !self.carried_spans.is_empty() {
            // Prompt koji je prenoćio (zatvoren laptop) odgovara se sutra, a period mu je
            // odrezan na kraj *njegovog* dana — to mora pisati, inače unos izgleda pogrešno.
            let overnight = Store::day_key(end_time) != Store::day_key(now);
            self.awaiting_final_answer = true;
            self.final_end = Some(end_time);
            // Prompt koji visi samo zbog preskočenih redova nema svoj period.
            let mut request =
                PromptRequest::new(period_start, Some(if has_period { period_end } else { period_start }));
            request.is_final = true;
            request.note = Some(note.unwrap_or_else(|| {
                if overnight {
                    format!(
                        "Prompt je prenoćio — period je odrezan na kraj radnog dana ({}).",
                        Fmt::hhmm(end_time)
                    )
                } else {
                    "Kraj dana — što si radio u zadnjem periodu?".into()
                }
            }));
            request.allow_snooze = false;
            self.show_prompt(request);
        } else {
            self.finalize_stop();
        }
    }

    fn finalize_stop(&mut self) {
        self.is_tracking = false;
        self.awaiting_final_answer = false;
        self.final_end = None;
        self.carried_spans.clear();
        self.pending_return = None;
        self.cancel_auto_stop();
        self.next_prompt_at = None;
        self.awaiting_return_since = None;
        self.persist_day();
        self.persist_session();
        self.effects.push(Effect::OpenSummary(self.session_day()));
    }

    /// Podne dana sesije (`current_day_key`) — podne da DST ne pomakne dan.
    fn session_day(&self) -> DateTime<Local> {
        chrono::NaiveDate::parse_from_str(&self.current_day_key, "%Y-%m-%d")
            .ok()
            .and_then(|day| Fmt::on_date(day, 12, 0))
            .unwrap_or_else(Local::now)
    }

    pub fn pause(&mut self, minutes: Option<i64>) {
        // Dok čeka zadnji odgovor dan je već zatvoren — pauza bi zatvorila zadnji prompt i
        // ostavila `awaiting_final_answer` zauvijek uključen (tracking zaglavi).
        if !self.is_tracking || self.awaiting_final_answer || self.pause_until.is_some() {
            return;
        }
        let now = Local::now();
        self.paused_since = Some(now);
        self.pause_until = Some(match minutes {
            Some(m) => PauseUntil::Until(now + Duration::minutes(m)),
            // Do kraja dana / dok se ručno ne nastavi.
            None => PauseUntil::Indefinite,
        });
        self.close_prompt();
        self.active_prompt_end = None;
        self.settle_pending_return();
        let has_period = (now - self.last_covered).num_seconds() > 60;
        if has_period || !self.carried_spans.is_empty() {
            let mut request = PromptRequest::new(
                self.last_covered,
                Some(if has_period { now } else { self.last_covered }),
            );
            request.note = Some("Prije pauze — na čemu si radio?".into());
            request.allow_snooze = false;
            self.show_prompt(request);
        }
    }

    pub fn resume(&mut self) {
        if self.pause_until.is_none() {
            return;
        }
        self.end_manual_pause(Local::now());
    }

    /// Ručno pokrenut prompt ("Zapiši sada") — pita za period od zadnjeg zapisa do sada i
    /// nudi polje "nastavljam s", pa sljedeći prompt kreće s tim opisom. Ritam promptanja se
    /// ne dira: `next_prompt_at` se ne pomiče, a ako prompt preživi granicu intervala, period
    /// mu se samo produži (kao i običnom promptu).
    pub fn manual_prompt(&mut self) {
        if !self.can_prompt_now() {
            return;
        }
        if self.prompt_visible {
            self.effects.push(Effect::FocusPrompt);
            return;
        }
        let now = Local::now();
        self.active_prompt_end = Some(now);
        let mut request = PromptRequest::new(self.last_covered, Some(now));
        request.is_manual = true;
        request.note =
            Some("Ručni zapis — spremi period do sada, pa (ako želiš) upiši čime nastavljaš.".into());
        request.allow_snooze = false;
        self.show_prompt(request);
    }

    /// Dan je zatvoren, a zadnji prompt još čeka odgovor.
    pub fn awaiting_final_answer(&self) -> bool {
        self.awaiting_final_answer
    }

    /// Vraća zadnji prompt u prvi plan — "Otvori zadnji zapis" u traci dok dan čeka zadnji
    /// odgovor.
    pub fn focus_final_prompt(&mut self) {
        if self.awaiting_final_answer && self.prompt_visible {
            self.effects.push(Effect::FocusPrompt);
        }
    }

    /// Ima li "Zapiši sada" sad smisla (inače ga meni u traci ne prikazuje).
    pub fn can_prompt_now(&self) -> bool {
        self.is_tracking
            && !self.awaiting_final_answer
            && self.pause_until.is_none()
            && self.awaiting_return_since.is_none()
    }

    pub fn snooze(&mut self, minutes: i64) {
        self.close_prompt();
        self.active_prompt_end = None;
        let now = Local::now();
        // Zaokruži na 5-min mrežu da periodi (i trajanja) ostanu poravnati.
        let target = snap_to_grid(now + Duration::minutes(minutes));
        self.next_prompt_at = Some(target.max(now + Duration::seconds(60)));
    }

    /// Briše jedan ili više unosa — spojeni red u kronološkom pregledu pokriva više unosa.
    pub fn delete_entries(&mut self, ids: &[Uuid], day_key: &str) {
        if day_key == self.current_day_key {
            self.entries.retain(|e| !ids.contains(&e.id));
            self.persist_day();
        } else {
            let mut day = Store::load_day(day_key);
            day.retain(|e| !ids.contains(&e.id));
            Store::save_day(day_key, &day);
        }
    }

    /// Ispravlja unos (ili unose) iza jednog reda kronološkog pregleda. Ako vremena ostanu
    /// ista, mijenja se samo opis i vrsta svakog bloka u redu (spojeni red ostaje spojen). Ako
    /// su vremena promijenjena, red postaje **jedan** unos — novi raspon se nema smisla
    /// razbijati po starim granicama blokova — a preklopljeni dio drugih unosa se reže.
    pub fn update_entries(
        &mut self,
        row: &ChronoRow,
        day_key: &str,
        text: &str,
        start: DateTime<Local>,
        end: DateTime<Local>,
        kind: EntryKind,
    ) {
        let clean = text.trim().to_string();
        if clean.is_empty() || end <= start {
            return;
        }
        let times_changed = (start - row.start).num_seconds().abs() > 1
            || (end - row.end).num_seconds().abs() > 1;
        let ids = row.ids.clone();
        let keep_id = ids[0];

        let apply = |day: &mut Vec<Entry>| {
            if times_changed {
                day.retain(|e| !ids.contains(&e.id));
                Summarize::carve(day, start, end, &[]);
                let mut entry = Entry::new(start, end, clean.clone(), kind);
                entry.id = keep_id;
                day.push(entry);
            } else {
                for e in day.iter_mut().filter(|e| ids.contains(&e.id)) {
                    e.text = clean.clone();
                    e.kind = kind;
                }
            }
            day.sort_by_key(|e| e.start);
        };

        if day_key == self.current_day_key {
            let mut day = std::mem::take(&mut self.entries);
            apply(&mut day);
            self.entries = day;
            Store::save_day(&self.current_day_key, &self.entries);
            self.absorb_manual_entries(Local::now());
        } else {
            let mut day = Store::load_day(day_key);
            apply(&mut day);
            Store::save_day(day_key, &day);
        }
        // Povijest (prefill idućeg prompta) prati samo tekući dan — ispravak jučerašnjeg
        // unosa ne smije postati prijedlog za ono na čemu radiš sada.
        if kind == EntryKind::Work && clean != row.text && day_key == self.current_day_key {
            self.push_history(&clean);
        }
    }

    /// Ručno dodan unos iz kronološkog pregleda (npr. popunjavanje rupe). Preklopljeni dio
    /// postojećih unosa se reže — novi unos ima prednost.
    pub fn add_entry(
        &mut self,
        day_key: &str,
        text: &str,
        start: DateTime<Local>,
        end: DateTime<Local>,
        kind: EntryKind,
    ) {
        let clean = text.trim().to_string();
        if clean.is_empty() || end <= start {
            return;
        }

        let apply = |day: &mut Vec<Entry>| {
            Summarize::carve(day, start, end, &[]);
            day.push(Entry::new(start, end, clean.clone(), kind));
            day.sort_by_key(|e| e.start);
        };

        if day_key == self.current_day_key {
            let mut day = std::mem::take(&mut self.entries);
            apply(&mut day);
            self.entries = day;
            Store::save_day(&self.current_day_key, &self.entries);
            self.absorb_manual_entries(Local::now());
        } else {
            let mut day = Store::load_day(day_key);
            apply(&mut day);
            Store::save_day(day_key, &day);
        }
        if kind == EntryKind::Work && day_key == self.current_day_key {
            self.push_history(&clean);
        }
    }

    /// Sljedeći prompt poravnat s početkom sata (npr. 15 min → :00, :15, :30, :45).
    /// Interval koji ne dijeli sat (20, 45) resetira se na svakom punom satu.
    fn aligned_next_prompt(&self, date: DateTime<Local>) -> DateTime<Local> {
        let interval = self.interval_seconds();
        let hour_start = hour_start(date);
        let elapsed = (date - hour_start).num_milliseconds() as f64 / 1000.0;
        let steps = (elapsed / interval as f64).floor() as i64 + 1;
        let next = hour_start + Duration::seconds(steps * interval);
        let next_hour = hour_start + Duration::hours(1);
        next.min(next_hour)
    }

    // MARK: - Automatsko zaustavljanje

    /// Sljedeće zaustavljanje u zadano vrijeme dana; ako je to vrijeme danas već prošlo,
    /// zakazuje se za sutra (npr. start u 20:00 uz auto-stop 16:00).
    fn next_auto_stop(&self, date: DateTime<Local>) -> Option<DateTime<Local>> {
        if !self.settings.auto_stop_enabled {
            return None;
        }
        let (hour, minute) = (self.settings.auto_stop_hour, self.settings.auto_stop_minute);
        let target = at_time(date, hour, minute)?;
        if target > date {
            return Some(target);
        }
        // Sutra po datumu, ne +24 h (dan prelaska na ljetno/zimsko vrijeme ima 23/25 h).
        Fmt::on_date(date.date_naive().succ_opt()?, hour, minute)
    }

    fn cancel_auto_stop(&mut self) {
        self.auto_stop_at = None;
        self.auto_stop_warning_shown = false;
        self.close_auto_stop_warning();
    }

    fn close_auto_stop_warning(&mut self) {
        self.auto_stop_warning_visible = false;
        self.effects.push(Effect::CloseAutoStopWarning);
    }

    /// Produži današnje zaustavljanje — računa se od zakazanog vremena (16:00 + 30 → 16:30).
    /// Postavka se ne mijenja, pa sutra opet vrijedi zadano vrijeme.
    pub fn extend_auto_stop(&mut self, minutes: i64) {
        let Some(current) = self.auto_stop_at else { return };
        self.close_auto_stop_warning();
        self.auto_stop_warning_shown = false;
        self.auto_stop_at = Some(current.max(Local::now()) + Duration::minutes(minutes));
    }

    /// Kraj radnog dana za sesiju koja je prenoćila — None dok je sesija još u svom danu.
    ///
    /// Laptop se zatvori s otvorenim promptom, a odgovor dođe sutra: bez ove ograde bi period
    /// tekao cijelu noć i završio kao višesatni unos s jučerašnjim datumom. Rez je vrijeme iz
    /// sekcije "Automatsko zaustavljanje" na dan sesije, a rad koji je već zabilježen i preko
    /// njega (produženja iz upozorenja, ili isključen auto-stop) se poštuje.
    fn overnight_cutoff(&self, now: DateTime<Local>) -> Option<DateTime<Local>> {
        if Store::day_key(now) == self.current_day_key {
            return None;
        }
        // Sesija koja legitimno prelazi u novi dan (start u 20:00 uz auto-stop 16:00 → stop je
        // zakazan za sutra) se ne prekida — dok računalo radi; spavanje preko ponoći hvata
        // `tick` (`SLEEP_GAP_MINUTES`).
        if self.settings.auto_stop_enabled && self.auto_stop_at.is_some_and(|at| at > now) {
            return None;
        }
        self.session_day_cutoff()
    }

    /// Kraj radnog dana na dan sesije — vidi `overnight_cutoff`; koristi ga i sesija koju je
    /// prekinulo gašenje računala.
    fn session_day_cutoff(&self) -> Option<DateTime<Local>> {
        let day = chrono::NaiveDate::parse_from_str(&self.current_day_key, "%Y-%m-%d").ok()?;
        let hour = self.settings.auto_stop_hour.min(23);
        let minute = self.settings.auto_stop_minute.min(59);
        let configured = Fmt::on_date(day, hour, minute);
        // Rad zabilježen i preko zadanog vremena (isključen auto-stop, rad poslije ponoći) se
        // ne vuče unatrag — takav dan se zatvara na svojoj granici, u ponoć.
        match configured {
            Some(at) if at > self.last_covered => Some(at),
            _ => {
                let day_end = Fmt::on_date(day.succ_opt()?, 0, 0)?;
                Some(day_end.max(self.last_covered))
            }
        }
    }

    fn show_auto_stop_warning(&mut self, stop_at: DateTime<Local>) {
        self.auto_stop_warning_shown = true;
        self.auto_stop_warning_visible = true;
        self.effects.push(Effect::CloseUpdatePopup);
        if self.settings.sound_enabled {
            self.effects.push(Effect::PlaySound);
        }
        self.effects.push(Effect::ShowAutoStopWarning { stop_at, lead: AUTO_STOP_LEAD });
    }

    // MARK: - Početak radnog dana

    /// Početak radnog dana na dan `date` (None kad je podsjetnik isključen).
    fn workday_start(&self, date: DateTime<Local>) -> Option<DateTime<Local>> {
        if !self.settings.workday_start_enabled {
            return None;
        }
        at_time(
            date,
            self.settings.workday_start_hour.min(23),
            self.settings.workday_start_minute.min(59),
        )
    }

    /// Subota ili nedjelja uz uključeno "Preskoči vikende" — tad ne iskače nijedan
    /// podsjetnik. Fiksno sub/ned na sva tri porta (macOS namjerno ne koristi
    /// `isDateInWeekend`, koji ovisi o regiji).
    fn is_skipped_weekend(&self, date: DateTime<Local>) -> bool {
        self.settings.skip_weekend_reminders
            && matches!(date.weekday(), chrono::Weekday::Sat | chrono::Weekday::Sun)
    }

    /// Radni dan je gotov — prošlo je vrijeme automatskog zaustavljanja (kraj radnog dana).
    /// Tad ne iskače nijedan podsjetnik: paljenje računala ili buđenje laptopa navečer nije
    /// početak radnog dana. Bez auto-stopa kraj nije zadan, a auto-stop prije početka
    /// radnog dana (rad preko ponoći) ne omeđuje dan — u oba slučaja nema ograničenja.
    fn is_after_workday(&self, date: DateTime<Local>) -> bool {
        self.settings.auto_stop_enabled
            && self.workday_bounded()
            && date.hour() * 60 + date.minute() >= self.auto_stop_minute_of_day()
    }

    /// Radni dan još nije počeo — paljenje računala u 7:45 uz početak u 8:30 ne nudi start,
    /// podsjetnik iskoči tek u 8:30. Isto kao kod `is_after_workday`: rad preko ponoći
    /// (auto-stop prije početka radnog dana) nije omeđen.
    fn is_before_workday(&self, date: DateTime<Local>) -> bool {
        let Some(start) = self.workday_start(date) else { return false };
        if self.settings.auto_stop_enabled && !self.workday_bounded() {
            return false;
        }
        date < start
    }

    /// Kraj radnog dana (auto-stop) je iza početka — dan se ne proteže preko ponoći.
    fn workday_bounded(&self) -> bool {
        let start =
            self.settings.workday_start_hour.min(23) * 60 + self.settings.workday_start_minute.min(59);
        self.auto_stop_minute_of_day() > start
    }

    fn auto_stop_minute_of_day(&self) -> u32 {
        self.settings.auto_stop_hour.min(23) * 60 + self.settings.auto_stop_minute.min(59)
    }

    /// Vrijeme od kojeg podsjetnik nudi nadoknadu ("Start od 8:30") — None kad je opcija
    /// isključena, kad radni dan još nije počeo ili kad još nije prošao ni jedan cijeli
    /// interval, pa se nadoknada ne bi razlikovala od starta od sada. Ono što je danas već
    /// zapisano (npr. jutro prije ručnog Stopa) se ne nudi ponovno — tad je početak kraj
    /// zadnjeg unosa.
    fn backfill_start(&self, now: DateTime<Local>) -> Option<DateTime<Local>> {
        if !self.settings.workday_start_backfill_enabled {
            return None;
        }
        let workday = self.workday_start(now)?;
        let recorded = (self.current_day_key == Store::day_key(now))
            .then(|| self.entries.iter().map(|e| e.end).filter(|end| *end <= now).max())
            .flatten();
        let start = recorded.map_or(workday, |end| workday.max(end));
        (start < grid_floor(now, self.interval_seconds())).then_some(start)
    }

    /// Vremena kroz koja ‹ › u podsjetniku pomiču početak: od početka radnog dana pa po
    /// mreži intervala, a zadnje je početak trenutnog intervala — od tamo kreće i start
    /// bez nadoknade, pa zasebni "od sada" ne treba (u 9:42 uz 15 min: 8:30 … 9:15, 9:30).
    /// Prazno → nema nadoknade.
    fn backfill_options(&self, now: DateTime<Local>) -> Vec<DateTime<Local>> {
        let Some(start) = self.backfill_start(now) else { return Vec::new() };
        let current = grid_floor(now, self.interval_seconds());
        let step = Duration::seconds(self.interval_seconds());
        let mut options = vec![start];
        // Početak izvan mreže (kraj zadnjeg unosa u 12:03) — dalje se ide po mreži (12:15 …).
        let mut t = grid_floor(start, self.interval_seconds()) + step;
        while t < current {
            options.push(t);
            t += step;
        }
        options.push(current);
        options
    }

    /// Podsjetnik u zadano vrijeme: iskoči kad radni dan počne, a ako je računalo tada
    /// spavalo — čim se probudi i otključa (timer se nakon buđenja nastavi vrtjeti, pa ga
    /// uhvati prvi idući tick). Javlja se jednom dnevno.
    fn check_workday_start(&mut self, now: DateTime<Local>) {
        if !self.settings.workday_start_enabled || self.is_tracking || self.is_locked || self.prompt_visible {
            return;
        }
        // Odgođen podsjetnik iskoči u svoje vrijeme (`check_snoozed_reminder`), a utišan dan
        // nema podsjetnika.
        if self.reminder_snoozed_until.is_some() || self.is_start_reminder_muted(now) {
            return;
        }
        if self.is_skipped_weekend(now) || self.is_after_workday(now) {
            return;
        }
        let Some(start) = self.workday_start(now) else { return };
        if now < start {
            return;
        }

        // Otvoreni podsjetnik čeka odgovor koliko treba, pa može biti od jučer (prenoćio)
        // ili od prije početka radnog dana, kad nadoknada još nije bila u ponudi. Nosi
        // zastarjeli naslov i ponudu, a blokira i današnji podsjetnik — zamijenimo ga
        // svježim; ako nije zastario, pustimo ga na miru.
        let mut play_sound = self.settings.sound_enabled;
        if self.reminder_visible {
            let from_previous_day = self
                .reminder_shown_at
                .map(|shown| Store::day_key(shown) != Store::day_key(now))
                .unwrap_or(true);
            let backfill_appeared =
                self.reminder_start_options.is_empty() && self.backfill_start(now).is_some();
            if !from_previous_day && !backfill_appeared {
                return;
            }
            // Prozor od danas je već na ekranu i zvuk je uz njega odsvirao — mijenja mu se
            // samo ponuda, pa ide bez zvuka.
            if !from_previous_day {
                play_sound = false;
            }
            self.close_reminder();
        } else if self.workday_reminder_day_key.as_deref() == Some(Store::day_key(now).as_str()) {
            return;
        }

        if play_sound {
            // Za razliku od podsjetnika na pokretanju, ovaj lako iskoči dok nisi za
            // ekranom (npr. čim se laptop probudi), pa ga prati i zvuk.
            self.effects.push(Effect::PlaySound);
        }
        self.present_start_reminder(now);
    }

    /// Otvoren podsjetnik s nadoknadom dobiva svježu ponudu početaka kad počne novi interval
    /// — vidi `StartupReminder::update_start_options`. Prenoćeni prozor nosi jučerašnji
    /// naslov, pa ga se ne dira (zamijeni ga `check_workday_start`).
    fn refresh_start_reminder_options(&mut self, now: DateTime<Local>) {
        let today = Store::day_key(now);
        let shown_today = self.reminder_shown_at.is_some_and(|at| Store::day_key(at) == today);
        if !self.reminder_visible || self.reminder_start_options.is_empty() || !shown_today {
            return;
        }
        let options = self.backfill_options(now);
        if options.is_empty() || options == self.reminder_start_options {
            return;
        }
        self.reminder_start_options = options.clone();
        self.effects.push(Effect::UpdateStartupReminderOptions(options));
    }

    /// Zajednički pop-up za oba podsjetnika (pokretanje aplikacije i početak radnog dana).
    fn present_start_reminder(&mut self, now: DateTime<Local>) {
        // Podsjetnik prikazan prije početka radnog dana ne troši današnji termin — u
        // zadano vrijeme svejedno iskoči (npr. pokretanje u 7:00, radni dan u 8:30).
        if let Some(start) = self.workday_start(now) {
            if now >= start {
                self.workday_reminder_day_key = Some(Store::day_key(now));
            }
        }
        let start_options = self.backfill_options(now);
        self.effects.push(Effect::CloseUpdatePopup);
        self.reminder_visible = true;
        self.reminder_shown_at = Some(Local::now());
        self.reminder_start_options = start_options.clone();
        self.effects.push(Effect::ShowStartupReminder {
            day_title: Fmt::day_title(now),
            start_options,
        });
    }

    // MARK: - Odgoda podsjetnika

    /// "Vrati današnji podsjetnik" u meniju — vraća današnje podsjetnike, ali ne prikazuje
    /// pop-up odmah. Ako je aplikacija u međuvremenu restartana, današnji termin nije označen
    /// kao odrađen, pa bi bez toga podsjetnik iskočio već na idućem ticku.
    pub fn unmute_start_reminder(&mut self) {
        let now = Local::now();
        if self.workday_start(now).is_some_and(|start| now >= start) {
            self.workday_reminder_day_key = Some(Store::day_key(now));
        }
        self.settings.start_reminder_muted_day.clear();
        Store::save_settings(&self.settings);
    }

    pub fn is_start_reminder_muted_today(&self) -> bool {
        self.is_start_reminder_muted(Local::now())
    }

    fn is_start_reminder_muted(&self, date: DateTime<Local>) -> bool {
        self.settings.start_reminder_muted_day == Store::day_key(date)
    }

    fn clear_reminder_snooze(&mut self) {
        self.reminder_snoozed_until = None;
        self.reminder_snooze_away = false;
    }

    /// Odgođen podsjetnik iskoči u zadano vrijeme ili čim se korisnik vrati za računalo
    /// (otključavanje ili buđenje nakon zaključavanja/spavanja za vrijeme odgode) — što
    /// prije dođe. Ako je ekran tad zaključan, čeka otključavanje.
    fn check_snoozed_reminder(&mut self, now: DateTime<Local>) {
        let Some(until) = self.reminder_snoozed_until else { return };
        // Odgoda vrijedi samo za dan u kojem je zadana; tracking ili isključeni podsjetnici
        // je ukidaju.
        if self.is_tracking
            || self.is_start_reminder_muted(now)
            || Store::day_key(now) != Store::day_key(until)
            || !(self.settings.show_startup_reminder || self.settings.workday_start_enabled)
        {
            self.clear_reminder_snooze();
            return;
        }
        let returned = self.reminder_snooze_away
            && !self.is_locked
            && !self.reminder_return_not_before.is_some_and(|t| now < t)
            && IdleMonitor::idle_seconds() < 5.0;
        if now < until && !returned {
            return;
        }
        if self.is_locked || self.prompt_visible || self.reminder_visible {
            return;
        }
        self.clear_reminder_snooze();
        if self.is_skipped_weekend(now) || self.is_after_workday(now) {
            return;
        }
        if self.settings.sound_enabled {
            self.effects.push(Effect::PlaySound);
        }
        self.present_start_reminder(now);
    }

    /// Najkasnije vrijeme do kojeg odgoda smije sezati: kraj radnog dana (auto-stop), a bez
    /// njega ponoć — nakon toga podsjetnik ionako više ne iskače.
    pub fn snooze_limit(&self, now: DateTime<Local>) -> DateTime<Local> {
        let midnight = now
            .date_naive()
            .succ_opt()
            .and_then(|day| Fmt::on_date(day, 0, 0))
            .unwrap_or(now);
        if !self.settings.auto_stop_enabled || !self.workday_bounded() {
            return midnight;
        }
        let minute = self.auto_stop_minute_of_day();
        at_time(now, minute / 60, minute % 60).unwrap_or(midnight)
    }

    /// Tekst uz "Ne prikazuj danas": "sljedeći put sutra u 08:30" (u petak uz preskakanje
    /// vikenda "u ponedjeljak"). Bez podsjetnika u zadano vrijeme sutrašnji iskoči kod
    /// pokretanja, pa je bez sata.
    pub fn next_reminder_note(&self, now: DateTime<Local>) -> String {
        let today = now.date_naive();
        let day = ReminderSnooze::next_reminder_day(today, self.settings.skip_weekend_reminders);
        let when = if Some(day) == today.succ_opt() {
            "sutra".to_string()
        } else {
            format!("u {}", ReminderSnooze::weekday_accusative(day.weekday()))
        };
        match Fmt::on_date(day, 12, 0).and_then(|noon| self.workday_start(noon)) {
            Some(start) => format!("sljedeći put {when} u {}", Fmt::hhmm(start)),
            None => format!("sljedeći put {when}"),
        }
    }

    // MARK: - Povratne informacije iz UI sloja

    /// Podsjetnik: Start od odabranog vremena (None = od sada). Ako je prozor prenoćio,
    /// odabrano vrijeme je jučerašnje — `start` ga odbaci i kreće od sada, pa dan nikad ne
    /// počne jučer.
    pub fn on_reminder_start(&mut self, from: Option<DateTime<Local>>) {
        self.reminder_visible = false;
        self.reminder_shown_at = None;
        self.reminder_start_options.clear();
        self.start(from);
    }

    /// Podsjetnik zatvoren bez Starta — ako je radni dan već počeo, današnji podsjetnik u
    /// zadano vrijeme je time odrađen (dalje vrijedi odgoda ili utišan dan). Inače bi
    /// podsjetnik otvoren prije početka radnog dana (pokretanje u 7:50, radni dan u 8:00) i
    /// zatvoren nakon njega odmah iskočio opet, sa zvukom.
    fn start_reminder_dismissed(&mut self) {
        self.reminder_visible = false;
        self.reminder_shown_at = None;
        self.reminder_start_options.clear();
        let now = Local::now();
        if self.workday_start(now).is_some_and(|start| now >= start) {
            self.workday_reminder_day_key = Some(Store::day_key(now));
        }
    }

    /// "Podsjeti za …" (i Esc ili zatvaranje prozora) — podsjetnik se opet prikaže nakon
    /// `duration`, a ranije ako se korisnik u međuvremenu vrati za računalo
    /// (`check_snoozed_reminder`). None = odgoda se više ne nudi (kraj radnog dana je
    /// preblizu), pa se prozor samo zatvori.
    pub fn on_reminder_snoozed(&mut self, duration: Option<Duration>) {
        self.start_reminder_dismissed();
        self.clear_reminder_snooze();
        self.reminder_snoozed_until = duration.map(|d| Local::now() + d);
    }

    /// "Ne prikazuj danas" — do kraja dana ne iskače nijedan podsjetnik na početak dana, ni
    /// nakon restarta aplikacije. Poništava ga Start ili "Vrati današnji podsjetnik" u meniju.
    pub fn on_reminder_muted(&mut self) {
        self.start_reminder_dismissed();
        self.clear_reminder_snooze();
        self.settings.start_reminder_muted_day = Store::day_key(Local::now());
        Store::save_settings(&self.settings);
    }

    pub fn on_auto_stop_warning_dismissed(&mut self) {
        self.auto_stop_warning_shown = true;
        self.auto_stop_warning_visible = false;
    }

    // MARK: - Prekinuta sesija

    /// Stanje trackanja u `session.json` — piše se samo kad se promijeni, a briše kad
    /// tracking stane.
    fn persist_session(&mut self) {
        let current = self.is_tracking.then(|| SavedSession {
            auto_stop_at: self.auto_stop_at,
            carried: self.carried_spans.clone(),
            day_key: self.current_day_key.clone(),
            final_end: if self.awaiting_final_answer { self.final_end } else { None },
            last_covered: self.last_covered,
        });
        if current == self.saved_session {
            return;
        }
        Store::save_session(current.as_ref());
        self.saved_session = current;
    }

    /// Trackanje koje je prekinulo gašenje računala (ili izlaz iz aplikacije). Ako radno
    /// vrijeme istog dana još traje, tracking se sam nastavi i odmah pita za propušteno. Ako
    /// je kraj radnog dana u međuvremenu prošao, dan se zatvori na kraju radnog dana, a
    /// zadnji prompt pita za blokove od zadnjeg zapisa — kao da je računalo bilo upaljeno.
    fn restore_session(&mut self, now: DateTime<Local>) {
        let Some(saved) = Store::load_session() else { return };
        let today = Store::day_key(now);
        // Sesija "iz budućnosti" (sat je u međuvremenu vraćen unatrag) se ne nastavlja.
        if saved.day_key > today || saved.last_covered > now {
            Store::save_session(None);
            return;
        }
        self.current_day_key = saved.day_key.clone();
        self.entries = Store::load_day(&saved.day_key);
        self.last_covered = saved.last_covered;
        self.carried_spans = saved.carried.clone();
        self.auto_stop_at = saved.auto_stop_at;
        self.is_tracking = true;
        self.saved_session = Some(saved.clone());

        if let Some(end) = saved.final_end {
            // Dan je bio zatvoren, a zadnji prompt bez odgovora — pita se opet.
            self.stop_at(end, None);
            return;
        }
        let off_note = |end: DateTime<Local>| {
            let day = if Store::day_key(end) == today {
                String::new()
            } else {
                format!(" ({})", Fmt::day_title(end))
            };
            format!(
                "Računalo je bilo ugašeno — tracking je zaustavljen u {}{day}. Što si radio od zadnjeg zapisa?",
                Fmt::hhmm(end)
            )
        };
        if saved.day_key != today {
            // Sesija od nekog prošlog dana: kraj je njeno zakazano zaustavljanje ako je
            // padalo u taj dan, inače kraj radnog dana iz postavki (kao kod prenoćenog prompta).
            let end = saved
                .auto_stop_at
                .filter(|at| Store::day_key(*at) == saved.day_key)
                .or_else(|| self.session_day_cutoff())
                .unwrap_or(self.last_covered);
            self.stop_at(end, Some(off_note(end)));
            return;
        }
        if let Some(stop_at) = self.auto_stop_at.filter(|at| now >= *at) {
            self.stop_at(stop_at, Some(off_note(stop_at)));
            return;
        }
        // Radno vrijeme još traje — tracking ide dalje.
        self.workday_reminder_day_key = Some(self.current_day_key.clone());
        self.next_prompt_at = Some(self.aligned_next_prompt(now));
        let reason = if Updater::launched_after_update() {
            "Aplikacija je ažurirana"
        } else {
            "Računalo je bilo ugašeno"
        };
        let note = format!(
            "{reason} — tracking se nastavlja. Na čemu si radio od {}?",
            Fmt::hhmm(self.last_covered)
        );
        self.prompt_past_blocks(now, note);
    }

    // MARK: - Nova verzija

    fn check_for_update_if_due(&mut self, now: DateTime<Local>) {
        if !self.settings.update_check_enabled || self.update_check_in_flight || now < self.next_update_check_at {
            return;
        }
        self.check_for_update();
    }

    /// Pita GitHub za zadnji release — iz tick petlje i ručno ("Provjeri sada" u
    /// postavkama). Sam zahtjev ide na pomoćni thread (`Effect::CheckForUpdate`), a
    /// rezultat stiže u `on_update_checked`.
    pub fn check_for_update(&mut self) {
        if self.update_check_in_flight {
            return;
        }
        self.update_check_in_flight = true;
        self.update_status = Some("Provjeravam…".into());
        self.effects.push(Effect::CheckForUpdate);
    }

    pub fn on_update_checked(&mut self, result: Result<AvailableUpdate, String>) {
        self.update_check_in_flight = false;
        let now = Local::now();
        match result {
            Ok(latest) => {
                self.next_update_check_at = now + Duration::seconds(UPDATE_CHECK_INTERVAL);
                self.handle_latest(latest);
            }
            Err(_) => {
                self.next_update_check_at = now + Duration::seconds(UPDATE_RETRY_INTERVAL);
                // Provjera je isključena dok je zahtjev bio u tijeku — status ostaje prazan.
                if self.settings.update_check_enabled {
                    self.update_status =
                        Some("Provjera nije uspjela (nema mreže?). Pokušat ću opet za sat.".into());
                }
            }
        }
    }

    fn handle_latest(&mut self, latest: AvailableUpdate) {
        // Provjera je isključena dok je zahtjev bio u tijeku.
        if !self.settings.update_check_enabled {
            return;
        }
        if !UpdateChecker::is_newer(&latest.version, UpdateChecker::current_version()) {
            self.available_update = None;
            self.update_status = Some("Imaš najnoviju verziju.".into());
            return;
        }
        self.update_status = Some(format!("Dostupna je verzija {}.", latest.version));
        if self.settings.update_notified_version != latest.version {
            self.pending_update_popup = Some(latest.clone());
        }
        self.available_update = Some(latest);
        self.show_pending_update_popup();
    }

    /// Pop-up se ne gura preko prompta, podsjetnika ni upozorenja, a ni na zaključan
    /// ekran — čeka da se maknu, tick ga onda pokuša opet.
    fn show_pending_update_popup(&mut self) {
        if self.pending_update_popup.is_none()
            || self.is_locked
            || self.prompt_visible
            || self.reminder_visible
            || self.auto_stop_warning_visible
        {
            return;
        }
        let Some(update) = self.pending_update_popup.take() else { return };
        // Javlja se jednom po verziji — pamti se odmah, i kad se pop-up samo zatvori.
        self.settings.update_notified_version = update.version.clone();
        Store::save_settings(&self.settings);
        self.effects.push(Effect::ShowUpdatePopup {
            update,
            current_version: UpdateChecker::current_version().to_string(),
        });
    }

    /// Gumb „Ažuriraj”: preuzme i postavi novu verziju, pa ugasi app (tracking se u novoj
    /// verziji nastavlja kroz `restore_session`). Nakon greške isti gumb vodi na stranicu
    /// za ručno preuzimanje.
    pub fn install_update(&mut self) {
        let Some(update) = self.available_update.clone() else { return };
        if self.update_install.is_busy() {
            return;
        }
        if self.update_install.is_failed() {
            self.open_update_page();
            return;
        }
        self.update_install = UpdateInstallState::Downloading(0.0);
        self.effects.push(Effect::InstallUpdate(update));
    }

    pub fn on_update_progress(&mut self, fraction: f64) {
        if matches!(self.update_install, UpdateInstallState::Downloading(_)) {
            self.update_install = UpdateInstallState::Downloading(fraction);
        }
    }

    pub fn on_update_installed(&mut self, result: Result<(), String>) {
        match result {
            Ok(()) => {
                self.update_install = UpdateInstallState::Installing;
                self.persist_session();
                self.effects.push(Effect::Quit);
            }
            Err(message) => self.update_install = UpdateInstallState::Failed(message),
        }
    }

    /// Release stranica nove verzije — ručno preuzimanje kad ažuriranje ne uspije.
    pub fn open_update_page(&mut self) {
        let url = self
            .available_update
            .as_ref()
            .map(|u| u.url.clone())
            .unwrap_or_else(|| UpdateChecker::LATEST_RELEASE_PAGE.to_string());
        self.effects.push(Effect::OpenUpdatePage(url));
    }

    // MARK: - Tick petlja

    pub fn tick(&mut self) {
        if !self.launched {
            return;
        }
        let now = Local::now();
        let previous_tick = self.last_tick_at.replace(now);
        self.check_log_folder(now);
        self.persist_session();

        // Zaključan ekran se poll-a — vidi `SessionMonitor`. Prijelaz u zaključano pamti
        // trenutak, jer se od njega mjeri odsutnost. Ako je između tickova računalo spavalo,
        // to je zadnji tick prije spavanja, ne buđenje — spavanje nije rad.
        let locked = SessionMonitor::is_locked();
        if locked && !self.is_locked {
            self.locked_at = Some(lock_moment(previous_tick, now));
        }
        self.is_locked = locked;
        // Odgođen podsjetnik: zaključavanje ili spavanje (rupa između tickova — zaklopljen
        // laptop bez zaključavanja) je odlazak od računala.
        let slept = previous_tick.is_some_and(|t| now - t > Duration::seconds(SNOOZE_SLEEP_GAP_SECONDS));
        if slept {
            self.reminder_return_not_before = Some(now + Duration::seconds(5));
        }
        if self.reminder_snoozed_until.is_some() && (locked || slept) {
            self.reminder_snooze_away = true;
        }

        self.check_snoozed_reminder(now);
        self.check_workday_start(now);
        self.refresh_start_reminder_options(now);
        self.check_for_update_if_due(now);
        self.show_pending_update_popup();
        self.roll_over_idle_day(now);
        // Dan je zatvoren, a zadnji prompt čeka odgovor — više se ništa ne zakazuje.
        if !self.is_tracking || self.awaiting_final_answer {
            return;
        }

        // Sesija pokrenuta nakon vremena zaustavljanja (zaustavljanje je zakazano tek za neki
        // od idućih dana) smije prijeći ponoć samo dok računalo radi. Ako je spavalo preko
        // granice dana (poklopac zatvoren navečer), dan se zatvara u trenutku kad je zaspalo —
        // inače bi cijela noć (i jutro do sutrašnjeg zaustavljanja) bila rad u jučerašnjem danu.
        if let Some(last_tick) = previous_tick {
            if now - last_tick >= Duration::minutes(SLEEP_GAP_MINUTES)
                && Store::day_key(now) != self.current_day_key
                && self
                    .auto_stop_at
                    .is_some_and(|at| Store::day_key(at) != self.current_day_key)
            {
                self.stop_at(last_tick.max(self.last_covered), None);
                return;
            }
        }

        // Prije svega ostalog — auto-stop vrijedi i kad je pauzirano ili se čeka povratak.
        if self.settings.auto_stop_enabled {
            if let Some(stop_at) = self.auto_stop_at {
                if now >= stop_at {
                    self.stop_at(stop_at, None);
                    return;
                }
                if !self.auto_stop_warning_shown
                    && (stop_at - now).num_milliseconds() as f64 / 1000.0 <= AUTO_STOP_LEAD
                {
                    self.show_auto_stop_warning(stop_at);
                }
            }
        }

        // Ograda za sesiju koja je prenoćila (zatvoren laptop, često s otvorenim promptom):
        // period ne smije prijeći u novi dan.
        if let Some(cutoff) = self.overnight_cutoff(now) {
            self.stop_at(cutoff, None);
            return;
        }

        if let Some(pause) = self.pause_until {
            if let PauseUntil::Until(until) = pause {
                if now >= until {
                    self.end_manual_pause(now);
                }
            }
            return;
        }

        if let Some(gap_start) = self.awaiting_return_since {
            if !self.is_locked && IdleMonitor::idle_seconds() < 5.0 {
                self.handle_return(gap_start, now);
            }
            return;
        }

        if self.prompt_visible {
            // Neodgovoren prompt "preživio" je granicu intervala — ne otvaramo drugi
            // prompt, nego produžimo period na postojećem (skupno vrijeme).
            if let Some(next) = self.next_prompt_at {
                if now >= next && self.active_prompt_end.is_some() {
                    if let Some(since) = self.absence_start(now) {
                        // Korisnik je otišao od otvorenog prompta (npr. ručak) — odsutnost se
                        // ne smije pripojiti periodu kao rad. Prompt se zatvori i čeka se
                        // povratak, kao da je granica zatekla zaključan ekran: na povratku
                        // iskoči prompt do početka odsutnosti, a odsutnost ide kao pauza.
                        self.close_prompt();
                        self.active_prompt_end = None;
                        self.awaiting_return_since = Some(since.max(self.last_covered));
                    } else {
                        self.extend_active_prompt(next);
                    }
                }
            }
            return;
        }
        if let Some(next) = self.next_prompt_at {
            if now >= next {
                self.attempt_prompt(now);
            }
        }
    }

    /// Početak odsutnosti ako korisnik trenutno nije za računalom (zaključan ekran ili idle
    /// iznad praga, prema postavkama), inače `None`.
    fn absence_start(&self, now: DateTime<Local>) -> Option<DateTime<Local>> {
        if self.settings.lock_pause_enabled && self.is_locked {
            return Some(self.locked_at.unwrap_or(now));
        }
        let idle = IdleMonitor::idle_seconds();
        if self.settings.idle_detection_enabled
            && idle >= (self.settings.idle_threshold_minutes * 60) as f64
        {
            return Some(now - Duration::seconds(idle as i64));
        }
        None
    }

    fn attempt_prompt(&mut self, now: DateTime<Local>) {
        if let Some(since) = self.absence_start(now) {
            self.awaiting_return_since = Some(since.max(self.last_covered));
        } else {
            // Kraj perioda je zakazano (poravnato) vrijeme prompta, ne trenutak odgovora —
            // tako su unosi uvijek točno na 5-min mreži, a kašnjenje odgovora se
            // prelijeva u sljedeći period.
            let end = self.next_prompt_at.unwrap_or(now);
            self.absorb_manual_entries(end);
            // Ručni unos je pokrio (skoro) cijeli period — nema se što pitati, ostatak ide
            // u period sljedeće granice.
            if (end - self.last_covered).num_seconds() < 60 && self.carried_spans.is_empty() {
                self.next_prompt_at = Some(self.aligned_next_prompt(end));
                return;
            }
            self.active_prompt_end = Some(end);
            let mut request = PromptRequest::new(self.last_covered, Some(end));
            request.allow_snooze = self.settings.prompt_style == PromptStyle::Floating;
            self.show_prompt(request);
            // Iduća granica na kojoj će se ovaj prompt produžiti (a ne otvoriti novi).
            self.next_prompt_at = Some(self.aligned_next_prompt(end));
        }
    }

    /// Produži vidljivi prompt do nove granice intervala i pomakni sljedeću granicu.
    fn extend_active_prompt(&mut self, boundary: DateTime<Local>) {
        self.active_prompt_end = Some(boundary);
        self.effects.push(Effect::ExtendPrompt(boundary));
        self.next_prompt_at = Some(self.aligned_next_prompt(boundary));
    }

    fn handle_return(&mut self, gap_start: DateTime<Local>, now: DateTime<Local>) {
        self.awaiting_return_since = None;
        let gap_minutes = ((now - gap_start).num_seconds() / 60).max(1);

        if (gap_start - self.last_covered).num_seconds() > 60 {
            // Odsutnost se zapisuje odmah (pauza do povratka), a prompt pita samo za rad prije
            // nje — vrijeme od povratka do odgovora je već novi period.
            if now > gap_start {
                self.record(gap_start, now, "Pauza (odsutnost)", EntryKind::Pause);
                self.persist_day();
            }
            let pending = PendingPause { start: gap_start, end: now.max(gap_start) };
            self.pending_return = Some(pending);
            let mut request = PromptRequest::new(self.last_covered, Some(gap_start));
            request.pause_after = Some(pending);
            request.note = Some(format!(
                "Bio si odsutan ~{gap_minutes} min — to razdoblje je označeno kao pauza."
            ));
            request.allow_snooze = false;
            self.show_prompt(request);
        } else {
            if now > gap_start {
                let start = gap_start.max(self.last_covered);
                self.record(start, now, "Pauza (odsutnost)", EntryKind::Pause);
                self.persist_day();
            }
            self.last_covered = now;
            self.next_prompt_at = Some(self.aligned_next_prompt(now));
        }
    }

    fn end_manual_pause(&mut self, now: DateTime<Local>) {
        if let Some(since) = self.paused_since {
            // Ako je prompt prije pauze preskočen, taj period nije susjedan onome što
            // slijedi (pauza je između) — nosi se dalje kao zasebni red.
            self.carry(PromptSpan { start: self.last_covered, end: since });
            if now > since {
                let start = since.max(self.last_covered);
                self.record(start, now, "Pauza", EntryKind::Pause);
            }
        }
        self.paused_since = None;
        self.pause_until = None;
        self.last_covered = self.last_covered.max(now);
        self.next_prompt_at = Some(self.aligned_next_prompt(now));
        self.persist_day();
    }

    // MARK: - Prompt

    fn show_prompt(&mut self, mut request: PromptRequest) {
        // Preskočeni periodi idu uz svaki prompt. Oni susjedni glavnom periodu stope se u
        // njega (jedan period koji se može razbiti s `✂`), ostali se prikazuju kao zasebni
        // redovi iznad.
        let mut carried = self.carried_spans.clone();
        while carried
            .last()
            .is_some_and(|last| (request.start - last.end).num_seconds().abs() <= 1)
        {
            let last = carried.pop().expect("provjereno iznad");
            request.start = last.start;
            // Prompt bez vlastitog perioda (samo preskočeni redovi) preuzima kraj spojenog
            // perioda — inače bi ostao degeneriran i to vrijeme bi se izgubilo.
            request.end = Some(request.end.unwrap_or(last.end).max(last.end));
        }
        request.carried = carried;

        if self.settings.sound_enabled {
            self.effects.push(Effect::PlaySound);
        }
        // Isti kut ekrana — prompt ima prednost, obavijest o verziji ostaje u meniju.
        self.effects.push(Effect::CloseUpdatePopup);
        self.prompt_visible = true;
        self.effects.push(Effect::ShowPrompt {
            request,
            style: self.settings.prompt_style,
            history: self.history.clone(),
        });
    }

    fn close_prompt(&mut self) {
        if self.prompt_visible {
            self.prompt_visible = false;
            self.effects.push(Effect::ClosePrompt);
        }
    }

    fn close_reminder(&mut self) {
        if self.reminder_visible {
            self.reminder_visible = false;
            self.reminder_shown_at = None;
            self.reminder_start_options.clear();
            self.effects.push(Effect::CloseStartupReminder);
        }
    }

    pub fn on_prompt_snoozed(&mut self) {
        self.prompt_visible = false;
        self.snooze(5);
    }

    /// Dodaje preskočeni period u popis koji se nosi u sljedeći prompt; susjedni se stapaju.
    /// Dio koji je u međuvremenu popunjen ručnim unosom se više ne pita.
    fn carry(&mut self, span: PromptSpan) {
        for (start, end) in Summarize::uncovered(&self.entries, span.start, span.end) {
            if (end - start).num_seconds() <= 60 {
                continue;
            }
            match self.carried_spans.last_mut() {
                Some(last) if (start - last.end).num_seconds().abs() <= 1 => {
                    last.end = last.end.max(end);
                }
                _ => self.carried_spans.push(PromptSpan { start, end }),
            }
        }
    }

    /// Automatski unos (odgovor na prompt, pauza, odsutnost) — upisuje se samo u vrijeme
    /// koje još ne pokriva neki unos, pa ručni unos iz pregleda dana ima prednost.
    fn record(&mut self, start: DateTime<Local>, end: DateTime<Local>, text: &str, kind: EntryKind) {
        for (start, end) in Summarize::uncovered(&self.entries, start, end) {
            if (end - start).num_seconds() > 5 {
                self.entries.push(Entry::new(start, end, text, kind));
            }
        }
    }

    /// Povratni prompt zatvoren je bez odgovora (Stop, Pauza, auto-stop). Pauza za odsutnost je
    /// već zapisana; rad prije nje nosi se dalje kao zaseban red, a period kreće od povratka —
    /// inače bi odsutnost završila u sljedećem promptu kao rad.
    fn settle_pending_return(&mut self) {
        let Some(pending) = self.pending_return.take() else {
            return;
        };
        self.carry(PromptSpan { start: self.last_covered, end: pending.start });
        self.last_covered = self.last_covered.max(pending.end);
    }

    /// Nakon ručnog unosa/ispravka u današnjem danu: vrijeme koje je sad pokriveno ne
    /// pita se ponovno. `last_covered` preskoči unose koji se nastavljaju na njega (najviše
    /// do `limit`), a preneseni preskočeni periodi se skrate za popunjeni dio. Unos može
    /// sezati i u budućnost (upisan unaprijed) — zato se zove i prije svakog prompta i kraja
    /// dana, kad sat dođe do vremena koje je već upisano.
    fn absorb_manual_entries(&mut self, limit: DateTime<Local>) {
        if !self.is_tracking {
            return;
        }
        let now = limit;
        let mut advanced = true;
        while advanced {
            advanced = false;
            for e in &self.entries {
                if (e.start - self.last_covered).num_seconds() > 1 {
                    continue;
                }
                let end = e.end.min(now);
                if end > self.last_covered {
                    self.last_covered = end;
                    advanced = true;
                }
            }
        }
        for span in std::mem::take(&mut self.carried_spans) {
            self.carry(span);
        }
    }

    /// Segment bez teksta je **preskočen** — ne bilježi se. Ako je na kraju perioda,
    /// `last_covered` ostaje gdje je bio, pa isti period iskoči u sljedećem promptu (produžen
    /// za novi interval). Preskočeni period nakon kojeg ima zabilježenog vremena nosi se dalje
    /// kao zasebni red.
    pub fn on_prompt_submitted(&mut self, request: &PromptRequest, result: PromptResult) {
        self.prompt_visible = false;
        let now = Local::now();
        // Produženi kraj (ako je prompt čekao preko granica) ima prednost nad izvornim.
        let effective_end = self.active_prompt_end.or(request.end);
        self.active_prompt_end = None;
        // Svi prikazani preskočeni periodi vratili su se u odgovoru — popis se gradi ispočetka.
        self.carried_spans.clear();

        let mut segments = result.segments;
        segments.sort_by_key(|s| s.start);
        let texts: Vec<String> = segments.iter().map(|s| s.text.trim().to_string()).collect();

        // Niz praznih segmenata na kraju glavnog perioda samo "otkriva" vrijeme unatrag.
        let mut covered_end = effective_end
            .or_else(|| segments.last().map(|s| s.end))
            .unwrap_or(request.start);
        let mut last_filled = segments.len() as i64 - 1;
        while last_filled >= 0
            && texts[last_filled as usize].is_empty()
            && segments[last_filled as usize].start >= request.start
        {
            covered_end = segments[last_filled as usize].start;
            last_filled -= 1;
        }

        for (i, seg) in segments.iter().enumerate() {
            if (seg.end - seg.start).num_seconds() <= 5 {
                continue;
            }
            if texts[i].is_empty() {
                if (i as i64) <= last_filled {
                    self.carry(PromptSpan { start: seg.start, end: seg.end });
                }
            } else {
                self.record(seg.start, seg.end, &texts[i], EntryKind::Work);
                // Kronološki redoslijed → zadnji segment završi kao history[0] (prefill za
                // idući prompt).
                self.push_history(&texts[i]);
            }
        }
        // "Nastavljam s" iz ručnog prompta se ne bilježi kao unos, nego ide samo u povijest —
        // time postaje pre-fill sljedećeg prompta.
        if let Some(next_up) = result.next_up.as_deref() {
            self.push_history(next_up);
        }

        match &request.pause_after {
            Some(pending) => {
                // Pauza za odsutnost je zapisana kod povratka; preskočeni rad prije nje nije
                // susjedan onome što slijedi, pa se nosi dalje zasebno. Sljedeći period kreće
                // od povratka.
                self.pending_return = None;
                self.carry(PromptSpan {
                    start: covered_end,
                    end: pending.start.min(effective_end.unwrap_or(pending.start)),
                });
                self.last_covered = self.last_covered.max(pending.end);
            }
            None => {
                self.last_covered = self.last_covered.max(covered_end);
            }
        }
        self.persist_day();

        if request.is_final {
            // Dan je zatvoren — nema sljedećeg prompta koji bi pitao za preskočene periode.
            self.finalize_stop();
        } else if self.pause_until.is_none() {
            let from = now.max(self.last_covered);
            self.next_prompt_at = Some(self.aligned_next_prompt(from));
        }
    }

    fn push_history(&mut self, text: &str) {
        let t = text.trim();
        if t.is_empty() {
            return;
        }
        self.history.retain(|h| h != t);
        self.history.insert(0, t.to_string());
        self.history.truncate(self.settings.history_limit);
        Store::save_history(&self.history);
    }

    /// Bez trackanja "danas" prati sat — inače bi tray nakon ponoći pokazivao jučerašnje
    /// unose sve do Starta. Sesija (i zadnji prompt koji još čeka odgovor) drži svoj dan do kraja.
    fn roll_over_idle_day(&mut self, now: DateTime<Local>) {
        let today = Store::day_key(now);
        if self.is_tracking || today == self.current_day_key {
            return;
        }
        self.entries = Store::load_day(&today);
        self.current_day_key = today;
    }

    fn persist_day(&mut self) {
        self.entries.sort_by_key(|e| e.start);
        Store::save_day(&self.current_day_key, &self.entries);
    }

    // MARK: - Folder s logovima

    /// Nova lokacija dnevnih logova iz postavki (prazno = zadana). Postojeći logovi se
    /// presele za njom.
    pub fn set_log_folder(&mut self, path: &str) {
        let is_default =
            path.is_empty() || Store::is_same_folder(&Store::directory(), Path::new(path)) == Some(true);
        let path = if is_default { "" } else { path };
        if path == self.settings.log_folder {
            return;
        }
        if !path.is_empty() && !Store::is_writable_folder(path) {
            self.log_folder_status =
                Some("U odabrani folder se ne može pisati — lokacija nije promijenjena.".into());
            return;
        }
        let previous = Store::log_directory();
        let previous_unavailable = Store::log_folder_unavailable();
        self.settings.log_folder = path.to_string();
        Store::save_settings(&self.settings);
        self.open_log_folder(Some(&previous));
        if previous_unavailable && self.log_folder_status.is_none() {
            self.log_folder_status =
                Some("Prijašnji folder nije dostupan, pa logovi iz njega nisu premješteni.".into());
        }
    }

    /// Otvori folder iz postavki i učitaj dan iz njega. `previous` je folder iz kojeg se
    /// logovi sele kod promjene lokacije; oni iz zadanog se ionako uvijek presele.
    fn open_log_folder(&mut self, previous: Option<&Path>) {
        let mut left = Store::use_log_folder(&self.settings.log_folder);
        if let Some(previous) = previous.filter(|p| *p != Store::directory()) {
            left += Store::move_logs(previous, &Store::log_directory());
        }
        self.entries = Store::load_day(&self.current_day_key);
        self.log_folder_status = (left > 0).then(|| {
            format!("Nije se dalo premjestiti sve logove (preostalo: {left}) — ostali su u starom folderu.")
        });
        self.refresh_log_folder_status();
    }

    /// Nedostupan folder (odspojen disk) se provjerava svakih 30 s; kad se vrati, logovi
    /// koji su u međuvremenu išli u zadani folder presele se u njega. Dotad se dan ne učitava
    /// ponovno — u memoriji je cijeli, a u zadanom folderu samo ono što je upisano nakon prekida.
    fn check_log_folder(&mut self, now: DateTime<Local>) {
        if !Store::log_folder_unavailable() {
            return;
        }
        if !self.next_log_folder_check_at.is_some_and(|at| now < at) {
            self.next_log_folder_check_at = Some(now + Duration::seconds(30));
            if Store::is_writable_folder(&self.settings.log_folder) {
                self.open_log_folder(None);
            }
        }
        self.refresh_log_folder_status();
    }

    fn refresh_log_folder_status(&mut self) {
        if Store::log_folder_unavailable() {
            self.log_folder_status = Some(
                "Folder nije dostupan — logovi se privremeno spremaju u zadani, a premjestit će se \
                 čim se folder vrati."
                    .into(),
            );
        }
    }

    // MARK: - Postavke

    pub fn update_settings(&mut self, new: AppSettings) {
        let old = std::mem::replace(&mut self.settings, new);
        if old == self.settings {
            return;
        }
        Store::save_settings(&self.settings);
        self.settings_changed(&old);
    }

    fn settings_changed(&mut self, old: &AppSettings) {
        if old.interval_minutes != self.settings.interval_minutes
            && self.is_tracking
            && self.pause_until.is_none()
        {
            self.next_prompt_at = Some(self.aligned_next_prompt(Local::now()));
        }
        if old.history_limit != self.settings.history_limit
            && self.history.len() > self.settings.history_limit
        {
            self.history.truncate(self.settings.history_limit);
            Store::save_history(&self.history);
        }
        if old.launch_at_login != self.settings.launch_at_login {
            self.launch_at_login_status = LaunchAtLogin::apply(self.settings.launch_at_login);
        }
        // Promjena vremena/uključenosti poništava eventualno današnje produženje.
        if old.auto_stop_enabled != self.settings.auto_stop_enabled
            || old.auto_stop_hour != self.settings.auto_stop_hour
            || old.auto_stop_minute != self.settings.auto_stop_minute
        {
            self.close_auto_stop_warning();
            self.auto_stop_warning_shown = false;
            self.auto_stop_at = if self.is_tracking { self.next_auto_stop(Local::now()) } else { None };
        }
        if old.update_check_enabled != self.settings.update_check_enabled {
            if self.settings.update_check_enabled {
                self.next_update_check_at = Local::now();
            } else {
                self.available_update = None;
                self.pending_update_popup = None;
                self.update_status = None;
                self.effects.push(Effect::CloseUpdatePopup);
            }
        }
        if old.workday_start_enabled != self.settings.workday_start_enabled
            || old.workday_start_hour != self.settings.workday_start_hour
            || old.workday_start_minute != self.settings.workday_start_minute
            || old.skip_weekend_reminders != self.settings.skip_weekend_reminders
            || old.auto_stop_enabled != self.settings.auto_stop_enabled
            || old.auto_stop_hour != self.settings.auto_stop_hour
            || old.auto_stop_minute != self.settings.auto_stop_minute
        {
            // Novo vrijeme vrijedi od idućeg početka radnog dana: ako je današnji već
            // prošao, danas se više ne javlja — inače bi pop-up iskočio čim se u
            // postavkama namjesti raniji sat (ili vikendom isključi "Preskoči vikende",
            // ili se navečer auto-stop pomakne kasnije, pa kraj radnog dana više nije prošao).
            let now = Local::now();
            let started = self.workday_start(now).map(|s| now >= s).unwrap_or(false);
            self.workday_reminder_day_key = started.then(|| Store::day_key(now));
        }
    }

    // MARK: - Pomoćno za UI

    pub fn tray_state(&self) -> TrayState {
        if !self.is_tracking {
            return TrayState::Idle;
        }
        if self.pause_until.is_some() {
            return TrayState::Paused;
        }
        if self.awaiting_return_since.is_some() {
            return TrayState::AwaitingReturn;
        }
        TrayState::Tracking
    }

    pub fn status_text(&self) -> String {
        if !self.is_tracking {
            return "Nije pokrenuto".into();
        }
        if self.awaiting_final_answer {
            return "Kraj dana — čeka zadnji zapis".into();
        }
        match self.pause_until {
            Some(PauseUntil::Indefinite) => return "Pauzirano do nastavka".into(),
            Some(PauseUntil::Until(until)) => return format!("Pauzirano do {}", Fmt::hhmm(until)),
            None => {}
        }
        if let Some(since) = self.awaiting_return_since {
            return format!("Odsutan od {} — čekam povratak", Fmt::hhmm(since));
        }
        "Trackam".into()
    }

    /// "Auto-stop u 16:00" — None kad je isključeno ili kad tracking nije aktivan.
    pub fn auto_stop_text(&self) -> Option<String> {
        if !self.is_tracking {
            return None;
        }
        let at = self.auto_stop_at?;
        let today = at.date_naive() == Local::now().date_naive();
        Some(if today {
            format!("Auto-stop u {}", Fmt::hhmm(at))
        } else {
            format!("Auto-stop sutra u {}", Fmt::hhmm(at))
        })
    }

    pub fn work_total(&self) -> f64 {
        Summarize::work_total(&self.entries)
    }
}

// MARK: - Vremenska mreža

fn hour_start(d: DateTime<Local>) -> DateTime<Local> {
    d.with_minute(0)
        .and_then(|d| d.with_second(0))
        .and_then(|d| d.with_nanosecond(0))
        .unwrap_or(d)
}

/// Početak bloka mreže u kojem se `date` nalazi (npr. 9:56 uz step 900 → 9:45).
fn grid_floor(date: DateTime<Local>, step: i64) -> DateTime<Local> {
    let hs = hour_start(date);
    let elapsed = (date - hs).num_milliseconds() as f64 / 1000.0;
    hs + Duration::seconds((elapsed / step as f64).floor() as i64 * step)
}

/// Najbliža točka 5-minutne mreže (npr. 10:17:40 → 10:20).
fn snap_to_grid(date: DateTime<Local>) -> DateTime<Local> {
    let hs = hour_start(date);
    let elapsed = (date - hs).num_milliseconds() as f64 / 1000.0;
    hs + Duration::seconds((elapsed / 300.0).round() as i64 * 300)
}

/// Isti dan kao `date`, ali u `hour:minute` (DST: vidi `Fmt::on_date`). None samo za sat/
/// minutu izvan raspona.
fn at_time(date: DateTime<Local>, hour: u32, minute: u32) -> Option<DateTime<Local>> {
    Fmt::on_date(date.date_naive(), hour, minute)
}

/// Točke 5-min mreže strogo unutar perioda (min. 2 min od rubova). Za jako duge periode
/// mreža se prorjeđuje da ne bude više od 12 blokova. Koristi ih traka za razbijanje
/// perioda u promptu.
pub fn grid_boundaries(start: DateTime<Local>, end: DateTime<Local>) -> Vec<DateTime<Local>> {
    if (end - start).num_seconds() <= 240 {
        return Vec::new();
    }
    let hs = hour_start(start);
    for step_minutes in [5_i64, 10, 15, 30, 60] {
        let step = Duration::minutes(step_minutes);
        let mut t = hs;
        while t <= start + Duration::seconds(120) {
            t += step;
        }
        let mut points = Vec::new();
        while t <= end - Duration::seconds(120) {
            points.push(t);
            t += step;
        }
        if points.len() <= 11 {
            return points;
        }
    }
    Vec::new()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lock_after_sleep_dates_from_last_tick() {
        let now = Local::now();
        // Prvi tick nakon pokretanja.
        assert_eq!(lock_moment(None, now), now);
        // Normalan tick (svake sekunde, ili malo kasni) → trenutak otkrivanja.
        assert_eq!(lock_moment(Some(now - Duration::seconds(1)), now), now);
        assert_eq!(lock_moment(Some(now - Duration::seconds(5)), now), now);
        // Rupa (računalo je spavalo) → zadnji tick prije spavanja.
        let before_sleep = now - Duration::minutes(45);
        assert_eq!(lock_moment(Some(before_sleep), now), before_sleep);
        assert_eq!(lock_moment(Some(now - Duration::seconds(6)), now), now - Duration::seconds(6));
    }
}
