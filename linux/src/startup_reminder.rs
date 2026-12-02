use std::cell::{Cell, RefCell};
use std::rc::Rc;

use chrono::{DateTime, Duration, Local, Timelike};
use gtk4::prelude::*;
use gtk4::gdk::Key;
use gtk4::glib::{self, ControlFlow, Propagation};
use gtk4::{Align, Application, Button, EventControllerKey, Label, Orientation, Separator, Window};

use crate::models::ReminderSnooze;
use crate::theme::Fmt;
use crate::ui;

/// Pop-up koji iskoči kod pokretanja aplikacije i u zadano vrijeme početka radnog dana
/// kao podsjetnik da se pokrene radni dan — inače se lako zaboravi startati tracking.
pub struct StartupReminder {
    window: Window,
    subtitle: Label,
    start_options: Rc<RefCell<Vec<DateTime<Local>>>>,
    selection: Rc<Cell<usize>>,
    /// Osvježi gumb Start i strelice — samo uz ponudu nadoknade.
    show_selection: Option<Rc<dyn Fn()>>,
}

impl StartupReminder {
    /// `start_options` (od početka radnog dana koji je već prošao — ili kraja zadnjeg današnjeg
    /// unosa — do početka trenutnog intervala, po mreži intervala) dodaje strelice ‹ › kojima
    /// se pomiče početak.
    /// `on_start` dobije odabrano vrijeme ili None za start od sada.
    /// `snooze_limit` i `next_reminder_note` se pitaju svake minute — prozor zna stajati
    /// satima, a kraj radnog dana i tekst ovise o trenutnom vremenu i postavkama.
    /// `on_snooze` dobije odabranu odgodu ili None kad se odgoda više ne nudi.
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        app: &Application,
        day_title: &str,
        start_options: Vec<DateTime<Local>>,
        snooze_limit: impl Fn(DateTime<Local>) -> DateTime<Local> + 'static,
        next_reminder_note: impl Fn(DateTime<Local>) -> String + 'static,
        on_start: impl Fn(Option<DateTime<Local>>) + 'static,
        on_snooze: impl Fn(Option<Duration>) + 'static,
        on_mute_today: impl Fn() + 'static,
    ) -> Rc<Self> {
        let content = ui::vbox(16);
        content.append(&ui::brand_header(Some(day_title)));

        let intro = ui::vbox(6);
        intro.append(&ui::label("Novi radni dan?", &["big-title"]));
        let subtitle_label = ui::wrapped(&subtitle(start_options.first().copied()), &["muted"], 46);
        intro.append(&subtitle_label);
        content.append(&intro);

        let window = Window::builder()
            .application(app)
            .title("Lloyds Tracker")
            .resizable(false)
            .decorated(false)
            .build();
        window.add_css_class("brand");

        let on_start = Rc::new(on_start);
        let on_snooze = Rc::new(on_snooze);
        let snooze_limit: Rc<dyn Fn(DateTime<Local>) -> DateTime<Local>> = Rc::new(snooze_limit);

        // Odabrana odgoda u koracima od 30 min (zadano 1 h). Ako do kraja radnog dana više ne
        // stane, vrijedi najdulja koja stane.
        let snooze_steps = Rc::new(Cell::new(ReminderSnooze::DEFAULT_STEPS));
        // Odgoda s trajanjem koje se vidi u gumbu — mjereno od trenutka klika. Esc i
        // zatvaranje prozora isto odgađaju: zatvaranje bez odluke ne smije utišati dan.
        let snooze_choice: Rc<dyn Fn() -> Option<Duration>> = {
            let (limit, steps) = (snooze_limit.clone(), snooze_steps.clone());
            Rc::new(move || {
                let now = Local::now();
                let max = ReminderSnooze::max_steps(now, limit(now));
                (max > 0).then(|| ReminderSnooze::duration(steps.get().min(max)))
            })
        };

        let buttons = ui::vbox(8);
        let start_options = Rc::new(RefCell::new(start_options));
        // Indeks u `start_options`. Zadano je najraniji početak (početak radnog dana ili kraj
        // zadnjeg današnjeg unosa) — to je razlog zašto je pop-up uopće iskočio u zadano vrijeme.
        let selection = Rc::new(Cell::new(0usize));

        // Vrijeme je u samom gumbu, a ‹ › ga pomiču za jedan interval — jedan klik za
        // zadano, bez zasebnog izbornika.
        let start_row = ui::hbox(2);
        start_row.set_hexpand(true);
        let start_button = {
            let win = window.clone();
            let cb = on_start.clone();
            let options = start_options.clone();
            let selection = selection.clone();
            ui::button(&start_title(&start_options.borrow(), 0), &["yellow"], move || {
                win.destroy();
                let from = options.borrow().get(selection.get()).copied();
                cb(from);
            })
        };
        start_button.set_hexpand(true);

        let mut show_selection_fn = None;
        if start_options.borrow().is_empty() {
            start_row.append(&start_button);
        } else {
            let back = step_button("‹");
            let forward = step_button("›");
            let show_selection: Rc<dyn Fn()> = {
                let (start_button, back, forward) = (start_button.clone(), back.clone(), forward.clone());
                let (options, selection) = (start_options.clone(), selection.clone());
                Rc::new(move || {
                    let i = selection.get();
                    let options = options.borrow();
                    start_button.set_label(&start_title(&options, i));
                    back.set_sensitive(i > 0);
                    forward.set_sensitive(i + 1 < options.len());
                })
            };
            {
                let (selection, show) = (selection.clone(), show_selection.clone());
                back.connect_clicked(move |_| {
                    selection.set(selection.get().saturating_sub(1));
                    show();
                });
            }
            {
                let (selection, show) = (selection.clone(), show_selection.clone());
                let options = start_options.clone();
                forward.connect_clicked(move |_| {
                    let last = options.borrow().len().saturating_sub(1);
                    selection.set((selection.get() + 1).min(last));
                    show();
                });
            }
            show_selection();
            start_row.append(&back);
            start_row.append(&start_button);
            start_row.append(&forward);
            show_selection_fn = Some(show_selection);
        }
        buttons.append(&start_row);

        // Odgoda — isti oblik kao Start, ali siva: ‹ › mijenjaju trajanje za 30 min. Skriva
        // se kad do kraja radnog dana ne stane ni 30 min.
        let snooze_box = ui::vbox(8);
        let snooze_row = ui::hbox(2);
        let snooze_back = gray_step_button("‹");
        let snooze_forward = gray_step_button("›");
        let snooze_button = {
            let win = window.clone();
            let (cb, choice) = (on_snooze.clone(), snooze_choice.clone());
            ui::button("", &["snooze"], move || {
                let duration = choice();
                win.destroy();
                cb(duration);
            })
        };
        snooze_button.set_hexpand(true);
        snooze_row.append(&snooze_back);
        snooze_row.append(&snooze_button);
        snooze_row.append(&snooze_forward);
        snooze_box.append(&snooze_row);
        let snooze_note = ui::wrapped("", &["snooze-note"], 56);
        snooze_note.set_margin_start(2);
        snooze_note.set_margin_end(2);
        snooze_box.append(&snooze_note);
        buttons.append(&snooze_box);
        content.append(&buttons);

        // "Ne prikazuj danas" — utiša oba podsjetnika do kraja dana (i nakon restarta).
        let mute_box = ui::vbox(12);
        mute_box.append(&Separator::new(Orientation::Horizontal));
        let mute_row = ui::hbox(6);
        let mute_button = {
            let win = window.clone();
            ui::button("Ne prikazuj danas", &["link", "mute"], move || {
                win.destroy();
                on_mute_today();
            })
        };
        mute_row.append(&mute_button);
        mute_row.append(&ui::spacer());
        let next_note = ui::label("", &["footnote"]);
        next_note.set_valign(Align::Center);
        mute_row.append(&next_note);
        mute_box.append(&mute_row);
        content.append(&mute_box);

        // Vrijeme odgode, granica (kraj radnog dana) i tekst "sljedeći put" se mijenjaju dok
        // prozor stoji — osvježava se svake minute i nakon svakog klika na strelice.
        let refresh: Rc<dyn Fn()> = {
            let (limit, steps) = (snooze_limit.clone(), snooze_steps.clone());
            let (snooze_box, snooze_button, snooze_note) =
                (snooze_box.clone(), snooze_button.clone(), snooze_note.clone());
            let (back, forward, next_note) = (snooze_back.clone(), snooze_forward.clone(), next_note.clone());
            Rc::new(move || {
                let now = Local::now();
                let max = ReminderSnooze::max_steps(now, limit(now));
                snooze_box.set_visible(max > 0);
                if max > 0 {
                    let shown = steps.get().min(max);
                    snooze_button.set_label(&format!("Podsjeti za {}", ReminderSnooze::label(shown)));
                    back.set_sensitive(shown > 1);
                    forward.set_sensitive(shown < max);
                    snooze_note.set_label(&snooze_explanation(now + ReminderSnooze::duration(shown)));
                }
                next_note.set_label(&next_reminder_note(now));
            })
        };
        {
            let (steps, limit, refresh) = (snooze_steps.clone(), snooze_limit.clone(), refresh.clone());
            snooze_back.connect_clicked(move |_| {
                // Od trajanja koje se vidi, ne od odabranog koje možda više ne stane.
                let now = Local::now();
                let shown = steps.get().min(ReminderSnooze::max_steps(now, limit(now)));
                steps.set(shown.saturating_sub(1).max(1));
                refresh();
            });
        }
        {
            let (steps, limit, refresh) = (snooze_steps.clone(), snooze_limit.clone(), refresh.clone());
            snooze_forward.connect_clicked(move |_| {
                let now = Local::now();
                let max = ReminderSnooze::max_steps(now, limit(now));
                steps.set((steps.get().min(max) + 1).min(max));
                refresh();
            });
        }
        refresh();

        // Provjera svake sekunde, osvježavanje kad se promijeni minuta (kao TimelineView
        // .everyMinute na macOS-u). Staje kad se prozor uništi.
        let alive = Rc::new(Cell::new(true));
        {
            let alive = alive.clone();
            window.connect_destroy(move |_| alive.set(false));
        }
        {
            let refresh = refresh.clone();
            let mut minute = minute_key(Local::now());
            glib::timeout_add_seconds_local(1, move || {
                if !alive.get() {
                    return ControlFlow::Break;
                }
                let now = minute_key(Local::now());
                if now != minute {
                    minute = now;
                    refresh();
                }
                ControlFlow::Continue
            });
        }

        content.add_css_class("brand-card");
        content.set_halign(Align::Center);
        content.set_valign(Align::Center);
        ui::pad(&content, 22);
        content.set_size_request(400, -1);

        let key = EventControllerKey::new();
        {
            let win = window.clone();
            let (cb, choice) = (on_snooze.clone(), snooze_choice.clone());
            key.connect_key_pressed(move |_, keyval, _, _| {
                if keyval == Key::Escape {
                    let duration = choice();
                    win.destroy();
                    cb(duration);
                    return Propagation::Stop;
                }
                Propagation::Proceed
            });
        }
        window.add_controller(key);

        // Alt+F4 / zatvaranje iz window managera = odgoda, kao Esc — inače engine misli da je
        // prozor još otvoren. Programska zatvaranja idu preko `destroy()`, koji ovaj signal ne
        // šalje.
        {
            let (cb, choice) = (on_snooze.clone(), snooze_choice.clone());
            window.connect_close_request(move |_| {
                cb(choice());
                Propagation::Proceed
            });
        }

        window.set_child(Some(&content));
        ui::PanelFade::appear(&window);
        Rc::new(StartupReminder {
            window,
            subtitle: subtitle_label,
            start_options,
            selection,
            show_selection: show_selection_fn,
        })
    }

    /// Ponuda početaka vrijedi za interval u kojem je prozor prikazan — ako stoji satima,
    /// najkasniji početak zaostaje (prikazan u 8:40, u 11:00 i dalje nudi najviše 8:30).
    /// Engine mu na novom intervalu pošalje svježu ponudu; odabrano vrijeme ostaje odabrano
    /// ako je još u ponudi. Samo kad prozor već nudi nadoknadu i nova ponuda nije prazna —
    /// pojavu nadoknade i prenoćeni prozor rješava zamjena prozora u engineu.
    pub fn update_start_options(&self, options: Vec<DateTime<Local>>) {
        let Some(show) = &self.show_selection else { return };
        if options.is_empty() {
            return;
        }
        {
            let mut current = self.start_options.borrow_mut();
            let selected = current.get(self.selection.get()).copied();
            let index = selected
                .and_then(|from| options.iter().position(|t| *t == from))
                .unwrap_or_else(|| self.selection.get().min(options.len() - 1));
            self.selection.set(index);
            // Početak radnog dana se mijenja samo s postavkama — podnaslov ostaje iste visine.
            self.subtitle.set_label(&subtitle(options.first().copied()));
            *current = options;
        }
        show();
    }

    pub fn close(&self) {
        self.window.destroy();
    }
}

fn start_title(options: &[DateTime<Local>], selected: usize) -> String {
    match options.get(selected) {
        Some(from) => format!("Start od {}", Fmt::hhmm(*from)),
        None => "Start — počni radni dan".to_string(),
    }
}

/// Strelica uz gumb Start — pomiče početak za jedan interval.
fn step_button(glyph: &str) -> Button {
    let b = Button::with_label(glyph);
    b.add_css_class("yellow");
    b.add_css_class("step");
    b
}

/// Siva strelica uz "Podsjeti za …" — mijenja trajanje odgode za 30 min.
fn gray_step_button(glyph: &str) -> Button {
    let b = Button::with_label(glyph);
    b.add_css_class("snooze-step");
    b
}

/// Minuta kao broj — za osvježavanje teksta kad se promijeni.
fn minute_key(now: DateTime<Local>) -> (u32, u32) {
    (now.hour(), now.minute())
}

fn snooze_explanation(at: DateTime<Local>) -> String {
    format!(
        "Podsjetnik se ponovno prikazuje u {}. Ako prije toga zaklopiš laptop ili odeš od \
         računala, prikazat će se čim se vratiš.",
        Fmt::hhmm(at)
    )
}

fn subtitle(backfill_from: Option<DateTime<Local>>) -> String {
    match backfill_from {
        None => "Tracking još nije pokrenut. Klikni Start da počneš bilježiti vrijeme.".to_string(),
        Some(_) => "Tracking još nije pokrenut. Strelicama odaberi od kad radiš — nakon Starta te \
                    prompt odmah pita za propušteno vrijeme."
            .to_string(),
    }
}
