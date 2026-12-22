use std::cell::RefCell;
use std::rc::Rc;

use chrono::{DateTime, Duration, Local};
use gtk4::prelude::*;
use gtk4::{
    Align, Box as GtkBox, Button, CenterBox, CheckButton, PolicyType, ScrolledWindow,
    ToggleButton, Window,
};

use crate::entry_edit::{EditTarget, EntryEditor};
use crate::models::{AIPrompt, ChronoRow, Entry, EntryKind, Summarize, TimelineItem};
use crate::store::Store;
use crate::theme::Fmt;
use crate::ui;
use crate::App;

#[derive(Clone, Copy, PartialEq)]
enum Mode {
    Grouped,
    Chronological,
}

/// Ono što je zadnje nacrtano u sadržaju. Pregled se osvježava svake sekunde (tick ide
/// kroz `mutate`), a ponovno slaganje istih redova bi gubilo klikove i hover — zato se
/// sadržaj slaže samo kad se ovo promijeni.
#[derive(PartialEq)]
struct Rendered {
    day_key: String,
    mode: Mode,
    merging: bool,
    entries: Vec<Entry>,
}

/// Pregled dana — grupirano po opisu ili kronološki, s kopiranjem i CSV exportom.
pub struct SummaryWindow {
    window: Window,
    app: Rc<App>,
    mode: RefCell<Mode>,
    title: gtk4::Label,
    work_badge: gtk4::Label,
    pause_badge: gtk4::Label,
    merge_row: GtkBox,
    merge_check: CheckButton,
    content: GtkBox,
    next_button: Button,
    today_button: Button,
    chrono_toggle: ToggleButton,
    /// Otvoren uređivač u kronološkom prikazu — dok je otvoren, sadržaj se ne slaže
    /// ponovno (tick bi ga inače uništio usred tipkanja).
    editor: RefCell<Option<Rc<EntryEditor>>>,
    rendered: RefCell<Option<Rendered>>,
    /// Dan koji je zadnji put prikazan — uređivač pripada danu u kojem je otvoren.
    shown_day_key: RefCell<Option<String>>,
}

impl SummaryWindow {
    pub fn new(app: &Rc<App>) -> Rc<Self> {
        let window = Window::builder()
            .application(&app.gtk)
            .title("Pregled dana")
            .default_width(560)
            .default_height(520)
            .icon_name("lloyds-tracker")
            .build();
        window.add_css_class("brand");

        let root = ui::vbox(0);

        // MARK: Zaglavlje — navigacija po danima
        let header = ui::vbox(10);
        // CenterBox drži naslov centriran i kad se pojavi gumb "Danas".
        let nav = CenterBox::new();
        let title = ui::label("", &["big-title"]);
        title.set_halign(Align::Center);
        title.set_xalign(0.5);
        let prev_button = day_button("‹", "Prethodni dan");
        let next_button = day_button("›", "Sljedeći dan");
        // Vidljiv samo na prošlom danu — jednim klikom natrag na danas.
        let today_button = Button::with_label("Danas");
        today_button.add_css_class("nav");
        today_button.add_css_class("nav-text");
        today_button.set_tooltip_text(Some("Natrag na današnji dan"));
        today_button.set_visible(false);
        let nav_end = ui::hbox(4);
        nav_end.append(&today_button);
        nav_end.append(&next_button);
        nav.set_start_widget(Some(&prev_button));
        nav.set_center_widget(Some(&title));
        nav.set_end_widget(Some(&nav_end));
        header.append(&nav);

        let badges = ui::hbox(16);
        let work_badge = ui::label("", &["mono", "accent"]);
        let pause_badge = ui::label("", &["mono", "muted"]);
        badges.append(&badge_box("RAD", &work_badge));
        badges.append(&badge_box("PAUZE", &pause_badge));
        badges.append(&ui::spacer());

        let grouped_toggle = ToggleButton::with_label("Grupirano");
        let chrono_toggle = ToggleButton::with_label("Kronološki");
        chrono_toggle.set_group(Some(&grouped_toggle));
        grouped_toggle.set_active(true);
        grouped_toggle.add_css_class("outline");
        chrono_toggle.add_css_class("outline");
        badges.append(&grouped_toggle);
        badges.append(&chrono_toggle);
        header.append(&badges);

        // Spajanje susjednih unosa je postavka (pamti se), ali se toggle-a ovdje jer
        // vrijedi samo za kronološki prikaz.
        let merge_row = ui::hbox(0);
        let merge_check = CheckButton::with_label("Spoji susjedne unose istog naziva");
        merge_check.set_tooltip_text(Some(
            "14:45–15:00 + 15:00–15:15 istog naziva prikazuje se kao 14:45–15:15",
        ));
        merge_check.set_active(app.engine.borrow().settings.merge_adjacent_entries);
        merge_row.append(&merge_check);
        merge_row.set_visible(false);
        header.append(&merge_row);

        ui::pad(&header, 16);
        root.append(&header);
        root.append(&gtk4::Separator::new(gtk4::Orientation::Horizontal));

        // MARK: Sadržaj
        let content = ui::vbox(8);
        ui::pad(&content, 16);
        let scroll = ScrolledWindow::builder()
            .hscrollbar_policy(PolicyType::Never)
            .vexpand(true)
            .child(&content)
            .build();
        root.append(&scroll);
        root.append(&gtk4::Separator::new(gtk4::Orientation::Horizontal));

        let summary = Rc::new(SummaryWindow {
            window: window.clone(),
            app: app.clone(),
            mode: RefCell::new(Mode::Grouped),
            title,
            work_badge,
            pause_badge,
            merge_row,
            merge_check: merge_check.clone(),
            content,
            next_button: next_button.clone(),
            today_button: today_button.clone(),
            chrono_toggle: chrono_toggle.clone(),
            editor: RefCell::new(None),
            rendered: RefCell::new(None),
            shown_day_key: RefCell::new(None),
        });

        // MARK: Podnožje
        let footer = ui::hbox(8);
        // Closurei kontrola drže prozor samo slabo (`Weak`): `SummaryWindow` drži prozor, a
        // GTK ga pri zatvaranju samo sakrije i ne otpušta djecu (`gtk_window_destroy` ne
        // radi dispose) — jaki `Rc` bi bio ciklus i zatvoren pregled ne bi nikad nestao.
        let copy_button = {
            let me = Rc::downgrade(&summary);
            ui::button("Kopiraj pregled", &["pill"], move || {
                if let Some(me) = me.upgrade() {
                    me.copy();
                }
            })
        };
        let export_button = {
            let me = Rc::downgrade(&summary);
            ui::button("Export CSV…", &["pill"], move || {
                if let Some(me) = me.upgrade() {
                    me.export_csv();
                }
            })
        };
        // Predložak iz postavki s podacima ovog dana — za AI agenta koji ga upiše u
        // Productive. Gumb sam sebi pokaže "Kopirano ✓", pa ga closure dobije kao argument.
        let prompt_button = Button::with_label("Kopiraj AI prompt");
        prompt_button.add_css_class("pill");
        prompt_button.set_tooltip_text(Some("Prompt iz Postavke → AI prompt, s podacima ovog dana"));
        {
            let me = Rc::downgrade(&summary);
            prompt_button.connect_clicked(move |button| {
                if let Some(me) = me.upgrade() {
                    me.copy_ai_prompt(button);
                }
            });
        }
        footer.append(&copy_button);
        footer.append(&prompt_button);
        footer.append(&export_button);
        footer.append(&ui::spacer());
        // Kratko, da uz tri gumba stane i u uski prozor.
        let folder_button = ui::button("Folder", &["link"], || {
            open_data_folder();
        });
        folder_button.set_tooltip_text(Some("Otvori folder s logovima"));
        footer.append(&folder_button);
        ui::pad(&footer, 12);
        root.append(&footer);

        window.set_child(Some(&root));

        // MARK: Vezanje kontrola
        {
            let me = Rc::downgrade(&summary);
            prev_button.connect_clicked(move |_| {
                if let Some(me) = me.upgrade() {
                    me.shift_day(-1);
                }
            });
        }
        {
            let me = Rc::downgrade(&summary);
            next_button.connect_clicked(move |_| {
                if let Some(me) = me.upgrade() {
                    me.shift_day(1);
                }
            });
        }
        {
            let me = Rc::downgrade(&summary);
            today_button.connect_clicked(move |_| {
                if let Some(me) = me.upgrade() {
                    me.close_editor(false);
                    me.app.summary_day.borrow_mut().show(Local::now(), Local::now());
                    me.refresh();
                }
            });
        }
        // Odlazak s prozora (zatvaranje, drugi prozor) pamti se za `SummaryDay::reopen`.
        {
            let app = Rc::downgrade(app);
            window.connect_is_active_notify(move |w| {
                let Some(app) = app.upgrade() else { return };
                let mut day = app.summary_day.borrow_mut();
                if w.is_active() {
                    day.entered();
                } else {
                    day.left(Local::now());
                }
            });
        }
        {
            let me = Rc::downgrade(&summary);
            grouped_toggle.connect_toggled(move |b| {
                let Some(me) = me.upgrade() else { return };
                if b.is_active() {
                    me.close_editor(false);
                    *me.mode.borrow_mut() = Mode::Grouped;
                    me.refresh();
                }
            });
        }
        {
            let me = Rc::downgrade(&summary);
            chrono_toggle.connect_toggled(move |b| {
                let Some(me) = me.upgrade() else { return };
                if b.is_active() {
                    me.close_editor(false);
                    *me.mode.borrow_mut() = Mode::Chronological;
                    me.refresh();
                }
            });
        }
        {
            let me = Rc::downgrade(&summary);
            merge_check.connect_toggled(move |b| {
                let Some(me) = me.upgrade() else { return };
                let on = b.is_active();
                if on == me.app.engine.borrow().settings.merge_adjacent_entries {
                    return;
                }
                me.close_editor(false);
                let settings = {
                    let mut s = me.app.engine.borrow().settings.clone();
                    s.merge_adjacent_entries = on;
                    s
                };
                me.app.clone().mutate(|engine| engine.update_settings(settings));
                me.refresh();
            });
        }

        summary.refresh();
        window.present();
        summary
    }

    /// Dan iz `App::summary_day` — bez izabranog dana danas, pa preko ponoći prijeđe sam.
    fn date(&self) -> DateTime<Local> {
        self.app.summary_day.borrow().date(Local::now())
    }

    fn day_key(&self) -> String {
        Store::day_key(self.date())
    }

    /// Današnji dan čitamo iz enginea (uživo), starije s diska.
    fn entries(&self) -> Vec<Entry> {
        let key = self.day_key();
        let engine = self.app.engine.borrow();
        if key == engine.current_day_key {
            engine.entries.clone()
        } else {
            Store::load_day(&key)
        }
    }

    fn shift_day(self: &Rc<Self>, days: i64) {
        self.close_editor(false);
        // Po kalendarskom datumu, u podne — ±24 h preko prelaska na ljetno/zimsko vrijeme
        // (dan od 23/25 h) iz ponoći preskoči ili ponovi dan.
        let current = self.date();
        let Some(new) = current
            .date_naive()
            .checked_add_signed(Duration::days(days))
            .and_then(|date| Fmt::on_date(date, 12, 0))
        else {
            return;
        };
        self.app.summary_day.borrow_mut().show(new, Local::now());
        self.refresh();
    }

    pub fn refresh(self: &Rc<Self>) {
        // Dan se promijenio izvana (kraj dana, ponovno otvaranje, ponoć) — uređivač pripada
        // danu u kojem je otvoren.
        let day_key = self.day_key();
        let shown_key = self.shown_day_key.replace(Some(day_key.clone()));
        if shown_key.is_some_and(|key| key != day_key) {
            self.close_editor(false);
        }
        let date = self.date();
        let entries = self.entries();
        let mode = *self.mode.borrow();

        self.title.set_text(&Fmt::day_title(date));
        self.work_badge.set_text(&Fmt::dur(Summarize::work_total(&entries)));
        self.pause_badge.set_text(&Fmt::dur(Summarize::pause_total(&entries)));
        self.merge_row.set_visible(mode == Mode::Chronological);
        // Naprijed se ne ide dalje od danas.
        self.next_button
            .set_sensitive(date.date_naive() < Local::now().date_naive());
        self.today_button
            .set_visible(self.app.summary_day.borrow().pinned.is_some());

        let merge = self.app.engine.borrow().settings.merge_adjacent_entries;
        if self.merge_check.is_active() != merge {
            self.merge_check.set_active(merge);
        }

        if self.editor.borrow().is_some() {
            return;
        }
        let rendered = Rendered { day_key, mode, merging: merge, entries };
        if self.rendered.borrow().as_ref() == Some(&rendered) {
            return;
        }
        self.render(&rendered);
        *self.rendered.borrow_mut() = Some(rendered);
    }

    fn render(self: &Rc<Self>, state: &Rendered) {
        while let Some(child) = self.content.first_child() {
            self.content.remove(&child);
        }
        let entries = &state.entries;

        if entries.is_empty() && self.editor.borrow().is_none() {
            let empty = ui::vbox(12);
            empty.set_valign(Align::Center);
            empty.set_vexpand(true);
            let text = ui::label("Nema unosa za ovaj dan.", &["muted"]);
            text.set_halign(Align::Center);
            empty.append(&text);
            let add = self.add_button();
            add.set_halign(Align::Center);
            add.set_size_request(200, -1);
            empty.append(&add);
            self.content.append(&empty);
            return;
        }

        match state.mode {
            Mode::Grouped => {
                for group in Summarize::groups(entries) {
                    let row = ui::vbox(4);
                    let head = ui::hbox(8);
                    let total = ui::label(&Fmt::dur(group.total), &["mono", "accent"]);
                    total.set_width_chars(8);
                    head.append(&total);
                    head.append(&ui::label(&group.text, &[]));
                    head.append(&ui::spacer());
                    row.append(&head);

                    let ranges: Vec<String> = group
                        .ranges
                        .iter()
                        .map(|(s, e)| format!("{}–{}", Fmt::hhmm(*s), Fmt::hhmm(*e)))
                        .collect();
                    let ranges_label = ui::label(&ranges.join(" · "), &["mono", "muted-dim"]);
                    ranges_label.set_margin_start(64);
                    row.append(&ranges_label);

                    row.add_css_class("row-card");
                    ui::pad(&row, 10);
                    self.content.append(&row);
                }
            }
            Mode::Chronological => {
                let editor = self.editor.borrow().clone();
                let target = editor.as_ref().map(|e| e.target().clone());
                let rows = Summarize::chronology(entries, state.merging);
                for item in Summarize::timeline(&rows) {
                    match item {
                        TimelineItem::Row(row) => match &editor {
                            Some(e) if target.as_ref().and_then(|t| t.row()) == Some(&row) => {
                                self.content.append(e.widget());
                            }
                            _ => self.content.append(&self.chrono_row(&row)),
                        },
                        TimelineItem::Gap(start, end) => match &editor {
                            Some(e) if target == Some(EditTarget::New { gap_start: Some(start) }) => {
                                self.content.append(e.widget());
                            }
                            _ => self.content.append(&self.gap_row(start, end)),
                        },
                    }
                }
                match &editor {
                    Some(e) if target == Some(EditTarget::New { gap_start: None }) => {
                        self.content.append(e.widget());
                    }
                    _ => {
                        let add = self.add_button();
                        add.set_margin_top(4);
                        self.content.append(&add);
                    }
                }
            }
        }
    }

    /// Cijeli red je gumb — klik otvara uređivač na mjestu reda.
    fn chrono_row(self: &Rc<Self>, chrono_row: &ChronoRow) -> Button {
        let row = ui::hbox(10);
        row.append(&ui::label(
            &format!("{}–{}", Fmt::hhmm(chrono_row.start), Fmt::hhmm(chrono_row.end)),
            &["mono", "muted"],
        ));
        let text = ui::label(&chrono_row.text, &[]);
        text.set_ellipsize(gtk4::pango::EllipsizeMode::End);
        if chrono_row.kind == EntryKind::Pause {
            text.add_css_class("pause-text");
        }
        row.append(&text);
        row.append(&ui::spacer());
        if chrono_row.is_merged() {
            row.append(&ui::label(&format!("{}×", chrono_row.ids.len()), &["mono", "accent"]));
        }
        row.append(&ui::label(&Fmt::dur(chrono_row.duration()), &["mono", "muted-dim"]));
        row.append(&ui::label("✎", &["edit-hint"]));

        let button = Button::new();
        button.set_child(Some(&row));
        button.add_css_class("row");
        button.set_tooltip_text(Some(&if chrono_row.is_merged() {
            format!("Uredi unos ({})", Fmt::blocks(chrono_row.ids.len()))
        } else {
            "Uredi unos".to_string()
        }));
        let me = Rc::downgrade(self);
        let edited = chrono_row.clone();
        button.connect_clicked(move |_| {
            if let Some(me) = me.upgrade() {
                me.open_editor(EditTarget::Existing(edited.clone()), (edited.start, edited.end));
            }
        });
        button
    }

    /// Nezabilježeno vrijeme između dva unosa — klik ga popuni novim unosom.
    fn gap_row(self: &Rc<Self>, start: DateTime<Local>, end: DateTime<Local>) -> Button {
        let row = ui::hbox(10);
        row.append(&ui::label("+", &["gap-text"]));
        row.append(&ui::label(
            &format!("{}–{}", Fmt::hhmm(start), Fmt::hhmm(end)),
            &["mono", "gap-text"],
        ));
        let seconds = (end - start).num_milliseconds() as f64 / 1000.0;
        row.append(&ui::label(&format!("nezabilježeno · {}", Fmt::dur(seconds)), &["gap-text"]));
        row.append(&ui::spacer());
        row.append(&ui::label("Dodaj unos", &["gap-text", "gap-hint"]));

        let button = Button::new();
        button.set_child(Some(&row));
        button.add_css_class("gap");
        button.set_tooltip_text(Some(&format!(
            "Dodaj unos za {}–{}",
            Fmt::hhmm(start),
            Fmt::hhmm(end)
        )));
        let me = Rc::downgrade(self);
        button.connect_clicked(move |_| {
            if let Some(me) = me.upgrade() {
                me.open_editor(EditTarget::New { gap_start: Some(start) }, (start, end));
            }
        });
        button
    }

    /// Novi unos na kraju dana (od kraja zadnjeg unosa) — i iz praznog dana.
    fn add_button(self: &Rc<Self>) -> Button {
        let button = Button::with_label("+  Dodaj unos");
        button.add_css_class("add");
        let me = Rc::downgrade(self);
        button.connect_clicked(move |_| {
            let Some(me) = me.upgrade() else { return };
            let range = Summarize::suggested_range(
                &me.entries(),
                me.date(),
                &me.app.engine.borrow().settings,
                Local::now(),
            );
            // Iz praznog grupiranog prikaza se prelazi u kronološki (toggle zatvara uređivač
            // i osvježava, pa se uređivač otvara tek nakon toga).
            me.chrono_toggle.set_active(true);
            me.open_editor(EditTarget::New { gap_start: None }, range);
        });
        button
    }

    // MARK: - Uređivač

    /// Uređivač na mjestu reda, rupe ili gumba "Dodaj unos". Što se dogodi s blokovima
    /// spojenog reda odlučuje engine: promjena samo opisa/vrste ih zadržava, promjena
    /// vremena ih stopi u jedan unos; preklopljeni dio drugih unosa se reže.
    fn open_editor(self: &Rc<Self>, target: EditTarget, range: (DateTime<Local>, DateTime<Local>)) {
        self.close_editor(false);
        let key = self.day_key();
        let entries = self.entries();
        let history = self.app.engine.borrow().history.clone();

        // Handleri žive u `EntryEditor`u, a njega drži `self.editor` — zato `Weak`.
        let save = {
            let me = Rc::downgrade(self);
            let key = key.clone();
            let target = target.clone();
            move |text: String, start, end, kind| {
                let Some(me) = me.upgrade() else { return };
                me.close_editor(false);
                let key = key.clone();
                match target.row().cloned() {
                    Some(row) => me.app.clone().mutate(move |engine| {
                        engine.update_entries(&row, &key, &text, start, end, kind)
                    }),
                    None => me
                        .app
                        .clone()
                        .mutate(move |engine| engine.add_entry(&key, &text, start, end, kind)),
                }
                me.refresh();
            }
        };
        let delete = {
            let me = Rc::downgrade(self);
            let ids = target.row().map(|r| r.ids.clone()).unwrap_or_default();
            move || {
                let Some(me) = me.upgrade() else { return };
                me.close_editor(false);
                let ids = ids.clone();
                let key = key.clone();
                me.app.clone().mutate(move |engine| engine.delete_entries(&ids, &key));
                me.refresh();
            }
        };
        let cancel = {
            let me = Rc::downgrade(self);
            move || {
                if let Some(me) = me.upgrade() {
                    me.close_editor(true);
                }
            }
        };

        let editor = EntryEditor::new(
            target,
            range,
            self.date(),
            entries.clone(),
            history,
            save,
            delete,
            cancel,
        );
        *self.editor.borrow_mut() = Some(editor.clone());
        let state = Rendered {
            day_key: self.day_key(),
            mode: *self.mode.borrow(),
            merging: self.app.engine.borrow().settings.merge_adjacent_entries,
            entries,
        };
        self.render(&state);
        *self.rendered.borrow_mut() = None;
        editor.focus_text();
    }

    /// Zatvara uređivač; sadržaj se slaže iznova kod idućeg `refresh` (odmah uz `refresh_now`).
    fn close_editor(self: &Rc<Self>, refresh_now: bool) {
        let had_editor = self.editor.borrow_mut().take().is_some();
        if had_editor {
            *self.rendered.borrow_mut() = None;
        }
        if refresh_now {
            self.refresh();
        }
    }

    fn copy(&self) {
        let text = Summarize::clipboard_text(self.date(), &self.entries());
        self.window.clipboard().set_text(&text);
    }

    fn copy_ai_prompt(&self, button: &Button) {
        let template = AIPrompt::template(&self.app.engine.borrow().settings).to_string();
        let file = Store::day_path(&self.day_key()).display().to_string();
        let text = AIPrompt::render(&template, self.date(), &file);
        self.window.clipboard().set_text(&text);
        button.set_label("Kopirano ✓");
        let weak = button.downgrade();
        gtk4::glib::timeout_add_local_once(std::time::Duration::from_secs(2), move || {
            if let Some(button) = weak.upgrade() {
                button.set_label("Kopiraj AI prompt");
            }
        });
    }

    fn export_csv(&self) {
        let csv = Summarize::csv(&self.entries());
        let dialog = gtk4::FileDialog::builder()
            .initial_name(format!("lloyds-tracker-{}.csv", self.day_key()))
            .title("Export CSV")
            .build();
        dialog.save(
            Some(&self.window),
            None::<&gtk4::gio::Cancellable>,
            move |result| {
                if let Some(path) = result.ok().and_then(|f| f.path()) {
                    let _ = std::fs::write(path, &csv);
                }
            },
        );
    }

    pub fn present(&self) {
        self.window.present();
    }

    pub fn window(&self) -> &Window {
        &self.window
    }
}

/// Strelica za promjenu dana — veliko polje za klik (cijeli gumb, ne samo znak).
fn day_button(glyph: &str, tooltip: &str) -> Button {
    let button = Button::with_label(glyph);
    button.add_css_class("nav");
    button.set_tooltip_text(Some(tooltip));
    button
}

fn badge_box(caption: &str, value: &gtk4::Label) -> GtkBox {
    let b = ui::hbox(6);
    b.append(&ui::label(caption, &["section-label"]));
    b.append(value);
    b.add_css_class("badge");
    b
}

pub fn open_data_folder() {
    // `gio::File` escapea putanju (razmak, dijakritici) — ručni `file://{}` bi bio neispravan URI.
    let uri = gtk4::gio::File::for_path(Store::log_directory()).uri();
    let _ = gtk4::gio::AppInfo::launch_default_for_uri(&uri, None::<&gtk4::gio::AppLaunchContext>);
}

// MARK: - Dan pregleda

/// Koji dan pokazuje "Pregled dana". Bez izabranog dana prati današnji (i preko ponoći).
/// Prošli dan na koji je korisnik sam otišao ostaje dok se prozoru vraća unutar `KEEP_FOR` —
/// duže od toga vjerojatno više ne čita taj dan, pa ga ručno otvaranje vrati na danas.
#[derive(Default)]
pub struct SummaryDay {
    /// Prošli dan koji je korisnik izabrao (None = danas).
    pub pinned: Option<DateTime<Local>>,
    /// Kad je prozor zadnji put zatvoren ili izgubio fokus (None = u fokusu, ili nije bio
    /// otvoren).
    left_at: Option<DateTime<Local>>,
}

impl SummaryDay {
    const KEEP_FOR: Duration = Duration::minutes(10);

    pub fn date(&self, today: DateTime<Local>) -> DateTime<Local> {
        self.pinned.unwrap_or(today)
    }

    /// Strelice, gumb "Danas" i kraj dana — današnji dan znači "prati danas".
    pub fn show(&mut self, day: DateTime<Local>, today: DateTime<Local>) {
        self.pinned = (day.date_naive() != today.date_naive()).then_some(day);
    }

    /// Ručno otvaranje (traka, drugo pokretanje) — i kad je prozor otvoren u pozadini.
    pub fn reopen(&mut self, now: DateTime<Local>) {
        if self.left_at.is_some_and(|left| now - left > Self::KEEP_FOR) {
            self.pinned = None;
        }
    }

    pub fn left(&mut self, now: DateTime<Local>) {
        self.left_at = Some(now);
    }

    pub fn entered(&mut self) {
        self.left_at = None;
    }
}
