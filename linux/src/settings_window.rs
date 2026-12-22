use std::cell::Cell;
use std::rc::Rc;

use gtk4::prelude::*;
use gtk4::{
    Align, Box as GtkBox, Button, DropDown, Label, Notebook, PolicyType, ScrolledWindow, SpinButton, Switch,
    TextView, Widget, Window, WrapMode,
};

use crate::models::{AIPrompt, AppSettings, PromptStyle};
use crate::store::Store;
use crate::theme::Fmt;
use crate::summary::open_data_folder;
use crate::idle::IdleMonitor;
use crate::session::SessionMonitor;
use crate::update::{UpdateChecker, UpdateInstallState};
use crate::{ui, App};

const INTERVALS: [i64; 7] = [5, 10, 15, 20, 30, 45, 60];
const HISTORY_LIMITS: [usize; 5] = [5, 10, 15, 25, 50];
const IDLE_THRESHOLDS: [i64; 4] = [3, 5, 10, 15];
const PROMPT_STYLES: [PromptStyle; 2] = [PromptStyle::Floating, PromptStyle::Fullscreen];

/// Postavke u tabovima — isti raspored i tekstovi kao macOS `SettingsView` i Windows
/// `SettingsForm`. Svaka promjena se odmah sprema (nema OK/Cancel), pa svaki handler
/// pokupi stanje svih kontrola i preda ga engineu.
pub struct SettingsWindow {
    window: Window,
    app: Rc<App>,
    /// Sprječava povratnu petlju dok programski postavljamo vrijednosti kontrola.
    updating: Cell<bool>,

    interval: DropDown,
    prompt_style: DropDown,
    sound: Switch,
    history_limit: DropDown,

    workday_enabled: Switch,
    workday_hour: SpinButton,
    workday_minute: SpinButton,
    workday_backfill: Switch,
    skip_weekends: Switch,
    workday_caption: Label,
    backfill_caption: Label,

    auto_stop_enabled: Switch,
    auto_stop_hour: SpinButton,
    auto_stop_minute: SpinButton,

    idle_enabled: Switch,
    idle_threshold: DropDown,
    lock_pause: Switch,

    launch_at_login: Switch,
    launch_status: Label,
    startup_reminder: Switch,

    update_check: Switch,
    update_check_now: Button,
    update_status: Label,
    /// „Ažuriraj na X” — samo dok je poznata novija verzija.
    update_install_row: GtkBox,
    update_install: Button,
    update_install_status: Label,

    log_folder: Label,
    log_folder_status: Label,
    log_folder_choose: Button,
    log_folder_reset: Button,

    ai_prompt: TextView,
    ai_prompt_status: Label,
    ai_prompt_reset: Button,
}

impl SettingsWindow {
    pub fn new(app: &Rc<App>) -> Rc<Self> {
        let s = app.engine.borrow().settings.clone();

        let window = Window::builder()
            .application(&app.gtk)
            .title("Postavke")
            .default_width(520)
            .default_height(680)
            .icon_name("lloyds-tracker")
            .build();
        window.add_css_class("brand");

        let me = Rc::new(SettingsWindow {
            window: window.clone(),
            app: app.clone(),
            updating: Cell::new(true),

            interval: dropdown_minutes(&INTERVALS),
            prompt_style: DropDown::from_strings(
                PROMPT_STYLES.map(|p| p.label()).as_ref(),
            ),
            sound: Switch::new(),
            history_limit: DropDown::from_strings(
                &HISTORY_LIMITS.map(|n| n.to_string()).iter().map(String::as_str).collect::<Vec<_>>(),
            ),

            workday_enabled: Switch::new(),
            workday_hour: ui::spin(0.0, 23.0),
            workday_minute: ui::spin(0.0, 59.0),
            workday_backfill: Switch::new(),
            skip_weekends: Switch::new(),
            workday_caption: ui::wrapped("", &["caption"], 58),
            backfill_caption: ui::wrapped("", &["caption"], 58),

            auto_stop_enabled: Switch::new(),
            auto_stop_hour: ui::spin(0.0, 23.0),
            auto_stop_minute: ui::spin(0.0, 59.0),

            idle_enabled: Switch::new(),
            idle_threshold: dropdown_minutes(&IDLE_THRESHOLDS),
            lock_pause: Switch::new(),

            launch_at_login: Switch::new(),
            launch_status: ui::wrapped("", &["caption", "warn"], 58),
            startup_reminder: Switch::new(),

            update_check: Switch::new(),
            update_check_now: Button::with_label("Provjeri sada"),
            update_status: ui::label("", &["caption"]),
            update_install_row: ui::hbox(12),
            update_install: Button::with_label("Ažuriraj"),
            update_install_status: ui::label("", &["caption", "warn"]),

            log_folder: ui::wrapped("", &["mono", "caption"], 58),
            log_folder_status: ui::wrapped("", &["caption", "warn"], 58),
            log_folder_choose: Button::with_label("Promijeni…"),
            log_folder_reset: Button::with_label("Vrati zadanu"),

            ai_prompt: TextView::builder()
                .wrap_mode(WrapMode::WordChar)
                .left_margin(8)
                .right_margin(8)
                .top_margin(8)
                .bottom_margin(8)
                .build(),
            ai_prompt_status: ui::label("", &["caption"]),
            ai_prompt_reset: Button::with_label("Vrati zadani prompt"),
        });

        // MARK: Početne vrijednosti
        me.interval.set_selected(index_of(&INTERVALS, s.interval_minutes));
        me.prompt_style.set_selected(index_of(&PROMPT_STYLES, s.prompt_style));
        me.sound.set_active(s.sound_enabled);
        me.history_limit.set_selected(index_of(&HISTORY_LIMITS, s.history_limit));
        me.workday_enabled.set_active(s.workday_start_enabled);
        me.workday_hour.set_value(s.workday_start_hour as f64);
        me.workday_minute.set_value(s.workday_start_minute as f64);
        me.workday_backfill.set_active(s.workday_start_backfill_enabled);
        me.skip_weekends.set_active(s.skip_weekend_reminders);
        me.auto_stop_enabled.set_active(s.auto_stop_enabled);
        me.auto_stop_hour.set_value(s.auto_stop_hour as f64);
        me.auto_stop_minute.set_value(s.auto_stop_minute as f64);
        me.idle_enabled.set_active(s.idle_detection_enabled);
        me.idle_threshold.set_selected(index_of(&IDLE_THRESHOLDS, s.idle_threshold_minutes));
        me.lock_pause.set_active(s.lock_pause_enabled);
        me.launch_at_login.set_active(s.launch_at_login);
        me.startup_reminder.set_active(s.show_startup_reminder);
        me.update_check.set_active(s.update_check_enabled);
        me.ai_prompt.buffer().set_text(AIPrompt::template(&s));

        let notebook = Notebook::new();
        notebook.append_page(&tab(&me.prompt_tab()), Some(&Label::new(Some("Promptanje"))));
        notebook.append_page(&tab(&me.day_tab()), Some(&Label::new(Some("Radni dan"))));
        notebook.append_page(&tab(&me.system_tab()), Some(&Label::new(Some("Sustav"))));
        notebook.append_page(&tab(&me.ai_tab()), Some(&Label::new(Some("AI prompt"))));
        window.set_child(Some(&notebook));

        me.connect_all();
        me.updating.set(false);
        me.sync_enabled();
        me.refresh_captions();
        me.refresh_update_status();
        me.refresh_log_folder();
        me.refresh_ai_prompt();
        window.present();
        me
    }

    // MARK: - Tabovi

    fn prompt_tab(self: &Rc<Self>) -> GtkBox {
        let page = ui::vbox(18);

        let promptanje = section("PROMPTANJE");
        promptanje.append(&row("Interval", &self.interval));
        promptanje.append(&row("Stil prompta", &self.prompt_style));
        promptanje.append(&row("Zvuk kod prompta", &self.sound));
        if !crate::sound::is_available() {
            promptanje.append(&ui::wrapped(
                "Za zvuk je potreban jedan od: canberra-gtk-play, paplay, pw-play ili aplay.",
                &["caption", "warn"],
                58,
            ));
        }
        page.append(&promptanje);

        let history = section("POVIJEST");
        history.append(&row("Broj zapamćenih unosa", &self.history_limit));
        history.append(&ui::wrapped(
            "Koliko se nedavnih unosa pamti za pre-fill i listanje (↑/↓) u promptu.",
            &["caption"],
            58,
        ));
        page.append(&history);

        page
    }

    fn day_tab(self: &Rc<Self>) -> GtkBox {
        let page = ui::vbox(18);

        let start = section("POČETAK RADNOG DANA");
        start.append(&row("Podsjetnik u zadano vrijeme", &self.workday_enabled));
        start.append(&self.workday_caption);
        start.append(&row("Vrijeme", &ui::time_box(&self.workday_hour, &self.workday_minute)));
        start.append(&row("Ponudi i nadoknadu od tog vremena", &self.workday_backfill));
        start.append(&self.backfill_caption);
        start.append(&row("Preskoči vikende", &self.skip_weekends));
        start.append(&ui::wrapped(
            "Subotom i nedjeljom nema podsjetnika u zadano vrijeme ni kod pokretanja aplikacije.",
            &["caption"],
            58,
        ));
        page.append(&start);

        let auto_stop = section("AUTOMATSKO ZAUSTAVLJANJE");
        auto_stop.append(&row("Zaustavi tracking u zadano vrijeme", &self.auto_stop_enabled));
        auto_stop.append(&row("Vrijeme", &ui::time_box(&self.auto_stop_hour, &self.auto_stop_minute)));
        auto_stop.append(&ui::wrapped(
            "Minutu prije iskoči upozorenje s produženjem (+15 / +30 / +45 / +1 h), koje vrijedi \
             samo za taj dan. Bez reakcije — ili ako je računalo tada ugašeno ili spava — dan se \
             zatvara u to vrijeme, a prompt pita za blokove od zadnjeg zapisa.",
            &["caption"],
            58,
        ));
        page.append(&auto_stop);

        let away = section("ODSUTNOST");
        away.append(&row("Detekcija neaktivnosti (tipkovnica/miš)", &self.idle_enabled));
        away.append(&row("Prag neaktivnosti", &self.idle_threshold));
        away.append(&row("Bilježi pauzu kad je ekran zaključan", &self.lock_pause));
        away.append(&ui::wrapped(
            "Uključeno: razdoblje odsutnosti se bilježi kao pauza, a prompt čeka da se vratiš. \
             Isključeno: prompt te u zakazano vrijeme samo pita što si radio.",
            &["caption"],
            58,
        ));
        // Na Linuxu neaktivnost i zaključavanje ovise o desktopu (GNOME/KDE), pa ovdje
        // piše što je stvarno pronađeno — inače bi uključena opcija tiho ne radila.
        away.append(&ui::wrapped(
            &format!(
                "Neaktivnost: {} · Zaključavanje: {}",
                IdleMonitor::backend_label(),
                SessionMonitor::backend_label()
            ),
            &["caption", "mono"],
            58,
        ));
        page.append(&away);

        page
    }

    fn system_tab(self: &Rc<Self>) -> GtkBox {
        let page = ui::vbox(18);

        let system = section("SUSTAV");
        system.append(&row("Pokreni kod prijave (autostart)", &self.launch_at_login));
        system.append(&self.launch_status);
        system.append(&row("Podsjetnik kod pokretanja (pop-up)", &self.startup_reminder));
        system.append(&ui::wrapped(
            "Kad se app pokrene u radnom vremenu, iskoči pop-up da te podsjeti da pokreneš radni \
             dan ako tracking još nije aktivan. Prije početka radnog dana čeka zadano vrijeme, a \
             nakon automatskog zaustavljanja šuti. Tracking prekinut gašenjem računala se sam \
             nastavlja.",
            &["caption"],
            58,
        ));
        page.append(&system);

        let update = section("NOVA VERZIJA");
        update.append(&row("Trenutna verzija", &ui::label(UpdateChecker::current_version(), &["mono"])));
        update.append(&row("Provjeravaj nove verzije", &self.update_check));
        update.append(&ui::wrapped(
            "Jednom dnevno provjeri na GitHubu je li izašla nova verzija. Ako je, javi se jednom \
             pop-upom, a gumb „Ažuriraj” ostaje u meniju. Ažuriraj preuzme novu verziju, zamijeni \
             postojeću i ponovno pokrene aplikaciju — tracking se nastavlja.",
            &["caption"],
            58,
        ));
        let check_row = ui::hbox(12);
        self.update_check_now.add_css_class("pill");
        self.update_check_now.set_valign(Align::Center);
        check_row.append(&self.update_check_now);
        self.update_status.set_valign(Align::Center);
        self.update_status.set_wrap(true);
        self.update_status.set_hexpand(true);
        check_row.append(&self.update_status);
        update.append(&check_row);
        self.update_install.add_css_class("pill");
        self.update_install.add_css_class("yellow");
        self.update_install.set_valign(Align::Center);
        self.update_install_row.append(&self.update_install);
        self.update_install_status.set_valign(Align::Center);
        self.update_install_status.set_wrap(true);
        self.update_install_status.set_hexpand(true);
        self.update_install_status.set_xalign(0.0);
        self.update_install_row.append(&self.update_install_status);
        update.append(&self.update_install_row);
        page.append(&update);

        let data = section("PODACI");
        self.log_folder.set_selectable(true);
        data.append(&row_label("Lokacija logova", &self.log_folder));
        data.append(&self.log_folder_status);
        data.append(&ui::wrapped(
            "Ovdje se za svaki dan upisuje jedna JSON datoteka s unosima. Kad promijeniš \
             lokaciju, postojeći logovi se premjeste u novi folder. Postavke i povijest ostaju \
             u zadanom.",
            &["caption"],
            58,
        ));
        let folder_row = ui::hbox(12);
        self.log_folder_choose.add_css_class("pill");
        folder_row.append(&self.log_folder_choose);
        self.log_folder_reset.add_css_class("pill");
        folder_row.append(&self.log_folder_reset);
        folder_row.append(&ui::spacer());
        folder_row.append(&ui::button("Otvori folder", &["pill"], open_data_folder));
        data.append(&folder_row);
        page.append(&data);

        page
    }

    /// Predložak za „Kopiraj AI prompt” u pregledu dana. Prompt je dugačak, pa ima svoj
    /// tab: editor uzme većinu visine, a ispod su oznake koje se zamijene podacima dana.
    fn ai_tab(self: &Rc<Self>) -> GtkBox {
        let page = ui::vbox(18);

        let prompt = section("AI PROMPT");
        prompt.append(&ui::wrapped(
            "Gumb „Kopiraj AI prompt” u Pregledu dana kopira ovaj tekst s podacima prikazanog \
             dana. Zalijepi ga AI agentu (npr. Claude Code) da upiše dan u Productive. Dopiši \
             što god agent treba znati — tko je PM, gdje su tvoja pravila, kako želiš da te pita.",
            &["caption"],
            58,
        ));
        let editor = ScrolledWindow::builder()
            .hscrollbar_policy(PolicyType::Never)
            .min_content_height(320)
            .vexpand(true)
            .child(&self.ai_prompt)
            .build();
        editor.add_css_class("prompt-editor");
        prompt.append(&editor);
        prompt.set_vexpand(true);
        page.append(&prompt);

        let tags = section("OZNAKE");
        for (tag, info) in AIPrompt::PLACEHOLDERS {
            let r = ui::hbox(12);
            let tag_label = ui::label(tag, &["mono"]);
            tag_label.set_width_chars(10);
            tag_label.set_xalign(0.0);
            r.append(&tag_label);
            r.append(&ui::label(info, &["caption"]));
            tags.append(&r);
        }
        let reset_row = ui::hbox(12);
        self.ai_prompt_status.set_valign(Align::Center);
        reset_row.append(&self.ai_prompt_status);
        reset_row.append(&ui::spacer());
        self.ai_prompt_reset.add_css_class("pill");
        self.ai_prompt_reset.set_valign(Align::Center);
        reset_row.append(&self.ai_prompt_reset);
        tags.append(&reset_row);
        page.append(&tags);

        page
    }

    // MARK: - Promjene

    /// Closurei drže prozor samo slabo (`Weak`) — kontrole su u prozoru koji `SettingsWindow`
    /// drži, a GTK ih pri zatvaranju ne otpušta, pa bi jaki `Rc` bio ciklus (kao u pregledu).
    fn connect_all(self: &Rc<Self>) {
        macro_rules! on_switch {
            ($($w:ident),*) => {$({
                let me = Rc::downgrade(self);
                self.$w.connect_active_notify(move |_| {
                    if let Some(me) = me.upgrade() {
                        me.apply();
                    }
                });
            })*};
        }
        macro_rules! on_dropdown {
            ($($w:ident),*) => {$({
                let me = Rc::downgrade(self);
                self.$w.connect_selected_notify(move |_| {
                    if let Some(me) = me.upgrade() {
                        me.apply();
                    }
                });
            })*};
        }
        macro_rules! on_spin {
            ($($w:ident),*) => {$({
                let me = Rc::downgrade(self);
                self.$w.connect_value_changed(move |_| {
                    if let Some(me) = me.upgrade() {
                        me.apply();
                    }
                });
            })*};
        }

        on_switch!(
            sound,
            workday_enabled,
            workday_backfill,
            skip_weekends,
            auto_stop_enabled,
            idle_enabled,
            lock_pause,
            launch_at_login,
            startup_reminder,
            update_check
        );
        on_dropdown!(interval, prompt_style, history_limit, idle_threshold);
        on_spin!(workday_hour, workday_minute, auto_stop_hour, auto_stop_minute);

        let me = Rc::downgrade(self);
        self.log_folder_choose.connect_clicked(move |_| {
            if let Some(me) = me.upgrade() {
                me.choose_log_folder();
            }
        });
        let me = Rc::downgrade(self);
        self.log_folder_reset.connect_clicked(move |_| {
            if let Some(me) = me.upgrade() {
                me.app.clone().mutate(|engine| engine.set_log_folder(""));
            }
        });

        let me = Rc::downgrade(self);
        self.update_install.connect_clicked(move |_| {
            if let Some(me) = me.upgrade() {
                me.app.clone().mutate(|engine| engine.install_update());
            }
        });

        // Svako tipkanje u editoru se odmah sprema, kao i ostale postavke.
        let me = Rc::downgrade(self);
        self.ai_prompt.buffer().connect_changed(move |_| {
            if let Some(me) = me.upgrade() {
                me.apply();
            }
        });
        let me = Rc::downgrade(self);
        self.ai_prompt_reset.connect_clicked(move |_| {
            if let Some(me) = me.upgrade() {
                me.ai_prompt.buffer().set_text(AIPrompt::DEFAULT_TEMPLATE);
            }
        });

        // Ručna provjera — status se osvježi kad engine javi ishod (`refresh_update_status`).
        let me = Rc::downgrade(self);
        self.update_check_now.connect_clicked(move |_| {
            if let Some(me) = me.upgrade() {
                me.app.clone().mutate(|engine| engine.check_for_update());
            }
        });
    }

    /// Skuplja stanje svih kontrola i predaje ga engineu (koji ga sprema i primijeni).
    fn apply(self: &Rc<Self>) {
        if self.updating.get() {
            return;
        }
        let buffer = self.ai_prompt.buffer();
        let ai_prompt = buffer.text(&buffer.start_iter(), &buffer.end_iter(), false);
        let settings = AppSettings {
            ai_prompt: AIPrompt::stored(&ai_prompt),
            auto_stop_enabled: self.auto_stop_enabled.is_active(),
            auto_stop_hour: self.auto_stop_hour.value_as_int() as u32,
            auto_stop_minute: self.auto_stop_minute.value_as_int() as u32,
            history_limit: HISTORY_LIMITS[self.history_limit.selected() as usize],
            idle_detection_enabled: self.idle_enabled.is_active(),
            idle_threshold_minutes: IDLE_THRESHOLDS[self.idle_threshold.selected() as usize],
            interval_minutes: INTERVALS[self.interval.selected() as usize],
            launch_at_login: self.launch_at_login.is_active(),
            lock_pause_enabled: self.lock_pause.is_active(),
            // Mijenja se kroz `set_log_folder` (seli logove), pa se ovdje samo prenosi.
            log_folder: self.app.engine.borrow().settings.log_folder.clone(),
            merge_adjacent_entries: self.app.engine.borrow().settings.merge_adjacent_entries,
            prompt_style: PROMPT_STYLES[self.prompt_style.selected() as usize],
            show_startup_reminder: self.startup_reminder.is_active(),
            skip_weekend_reminders: self.skip_weekends.is_active(),
            sound_enabled: self.sound.is_active(),
            update_check_enabled: self.update_check.is_active(),
            // Ne prikazuje se u postavkama — pamti engine, pa se samo prenosi.
            start_reminder_muted_day: self.app.engine.borrow().settings.start_reminder_muted_day.clone(),
            update_notified_version: self.app.engine.borrow().settings.update_notified_version.clone(),
            workday_start_backfill_enabled: self.workday_backfill.is_active(),
            workday_start_enabled: self.workday_enabled.is_active(),
            workday_start_hour: self.workday_hour.value_as_int() as u32,
            workday_start_minute: self.workday_minute.value_as_int() as u32,
        };
        self.app.clone().mutate(|engine| engine.update_settings(settings));
        self.sync_enabled();
        self.refresh_captions();
        self.refresh_ai_prompt();
    }

    fn choose_log_folder(self: &Rc<Self>) {
        let dialog = gtk4::FileDialog::builder()
            .title("Odaberi folder za logove. Postojeći logovi će se premjestiti u njega.")
            .accept_label("Odaberi")
            .initial_folder(&gtk4::gio::File::for_path(Store::log_directory()))
            .build();
        let me = Rc::downgrade(self);
        dialog.select_folder(Some(&self.window), None::<&gtk4::gio::Cancellable>, move |result| {
            let path = result.ok().and_then(|f| f.path());
            if let (Some(me), Some(path)) = (me.upgrade(), path) {
                let path = path.to_string_lossy().into_owned();
                me.app.clone().mutate(|engine| engine.set_log_folder(&path));
            }
        });
    }

    /// Putanja i upozorenje prate engine; „Vrati zadanu” samo kad je odabran vlastiti folder.
    pub fn refresh_log_folder(&self) {
        let (folder, status) = {
            let engine = self.app.engine.borrow();
            (engine.settings.log_folder.clone(), engine.log_folder_status.clone())
        };
        let custom = !folder.is_empty();
        let path = if custom { folder } else { Store::directory().display().to_string() };
        // Samo na promjenu — inače bi osvježavanje poništilo označen tekst.
        if self.log_folder.text() != path {
            self.log_folder.set_text(&path);
        }
        self.log_folder_status.set_text(status.as_deref().unwrap_or(""));
        self.log_folder_status.set_visible(status.is_some());
        self.log_folder_reset.set_sensitive(custom);
    }

    /// „Vrati zadani prompt” samo kad se koristi vlastiti prompt.
    fn refresh_ai_prompt(&self) {
        let custom = !self.app.engine.borrow().settings.ai_prompt.is_empty();
        self.ai_prompt_status.set_text(if custom {
            "Koristi se tvoj prompt."
        } else {
            "Koristi se zadani prompt."
        });
        self.ai_prompt_reset.set_sensitive(custom);
    }

    /// Kontrole koje ovise o svom prekidaču.
    fn sync_enabled(&self) {
        let workday = self.workday_enabled.is_active();
        self.workday_hour.set_sensitive(workday);
        self.workday_minute.set_sensitive(workday);
        self.workday_backfill.set_sensitive(workday);
        let auto_stop = self.auto_stop_enabled.is_active();
        self.auto_stop_hour.set_sensitive(auto_stop);
        self.auto_stop_minute.set_sensitive(auto_stop);
        self.idle_threshold.set_sensitive(self.idle_enabled.is_active());
        let busy = self.app.engine.borrow().update_install.is_busy();
        self.update_check_now.set_sensitive(self.update_check.is_active() && !busy);
    }

    /// Opisi opcija govore o konkretnom satu ("Start od 08:30"), pa se osvježavaju kad
    /// se vrijeme početka radnog dana promijeni.
    fn refresh_captions(&self) {
        let start = self.workday_hour.value_as_int() * 60 + self.workday_minute.value_as_int();
        let clock = Fmt::clock(start);
        // Buđenje laptopa u primjeru je 1 h 15 min nakon početka, da primjer ostane
        // smislen i kad je početak pomaknut (10:00 → 11:15).
        let example = Fmt::clock(start + 75);

        self.workday_caption.set_text(&format!(
            "Svaki dan u {clock} iskoči pop-up i pita želiš li pokrenuti radni dan — ali samo ako \
             tracking već nije aktivan. Ako je računalo u {clock} bilo ugašeno ili je spavalo, \
             podsjetnik ne propada: iskoči čim ga probudiš. Javlja se jednom dnevno."
        ));
        self.backfill_caption.set_text(&format!(
            "Određuje što pop-up nudi kad ga otvoriš nakon {clock}. Uključeno: gumb „Start od \
             {clock}” upisuje dan od {clock}, pa te prompt odmah pita što si radio od {clock} — \
             npr. probudiš laptop u {example} i prompt te pita za {clock}–{example} (tekući \
             blok ide u sljedeći prompt). \
             Strelicama ‹ › uz gumb pomičeš početak po intervalima — zadnji korak je start od \
             sada. Isključeno: pop-up ima samo „Start” i tracking teče od trenutka klika — \
             jutro ostaje neupisano."
        ));

        let status = self.app.engine.borrow().launch_at_login_status.clone();
        self.launch_status.set_text(status.as_deref().unwrap_or(""));
        self.launch_status.set_visible(status.is_some());
    }

    /// Ishod provjere nove verzije ("Provjeravam…", "Imaš najnoviju verziju." …). Zove se
    /// nakon svake promjene u engineu, pa se labela dira samo kad se tekst promijeni.
    /// Prati i „Ažuriraj” (napredak preuzimanja, greška).
    pub fn refresh_update_status(&self) {
        let (status, available, install, check_enabled) = {
            let engine = self.app.engine.borrow();
            (
                engine.update_status.clone(),
                engine.available_update.as_ref().map(|u| u.version.clone()),
                engine.update_install.clone(),
                engine.settings.update_check_enabled,
            )
        };
        let text = status.as_deref().unwrap_or("");
        if self.update_status.text() != text {
            self.update_status.set_text(text);
        }
        self.update_status.set_visible(status.is_some());
        self.update_check_now.set_sensitive(check_enabled && !install.is_busy());

        self.update_install_row.set_visible(available.is_some());
        let label = match (&available, &install) {
            (Some(version), UpdateInstallState::Idle) => format!("Ažuriraj na {version}"),
            _ => install.button_label(),
        };
        if self.update_install.label().as_deref() != Some(label.as_str()) {
            self.update_install.set_label(&label);
        }
        self.update_install.set_sensitive(!install.is_busy());
        let reason = match &install {
            UpdateInstallState::Failed(reason) => reason.as_str(),
            _ => "",
        };
        if self.update_install_status.text() != reason {
            self.update_install_status.set_text(reason);
        }
    }

    pub fn present(&self) {
        self.window.present();
    }

    pub fn window(&self) -> &Window {
        &self.window
    }
}

// MARK: - Graditelji

fn tab(page: &GtkBox) -> ScrolledWindow {
    ui::pad(page, 18);
    ScrolledWindow::builder()
        .hscrollbar_policy(PolicyType::Never)
        .child(page)
        .build()
}

fn section(title: &str) -> GtkBox {
    let b = ui::vbox(8);
    b.append(&ui::label(title, &["section-label"]));
    b
}

/// Red "opis ————— kontrola".
fn row(caption: &str, control: &impl IsA<Widget>) -> GtkBox {
    let r = ui::hbox(12);
    r.append(&ui::label(caption, &[]));
    r.append(&ui::spacer());
    let w = control.as_ref();
    w.set_valign(Align::Center);
    r.append(w);
    r
}

/// Red gdje je desna strana tekst koji se lomi (npr. lokacija podataka).
fn row_label(caption: &str, value: &Label) -> GtkBox {
    let r = ui::vbox(2);
    r.append(&ui::label(caption, &[]));
    r.append(value);
    r
}

fn dropdown_minutes(values: &[i64]) -> DropDown {
    let labels: Vec<String> = values.iter().map(|m| format!("{m} min")).collect();
    DropDown::from_strings(&labels.iter().map(String::as_str).collect::<Vec<_>>())
}

fn index_of<T: PartialEq>(values: &[T], value: T) -> u32 {
    values.iter().position(|v| *v == value).unwrap_or(0) as u32
}
