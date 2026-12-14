use std::rc::Rc;

use gtk4::prelude::*;
use gtk4::gdk::Key;
use gtk4::glib::Propagation;
use gtk4::{Align, Application, Button, EventControllerKey, Label, Window};

use crate::ui;
use crate::update::{AvailableUpdate, UpdateInstallState};

/// Pop-up koji jednom po verziji javi da je izašla nova verzija. Poslije toga obavijest
/// ostaje samo u meniju u traci. Za vrijeme ažuriranja ostaje otvoren: pokazuje napredak,
/// a nakon greške razlog i ručno preuzimanje (`refresh`).
pub struct UpdatePopup {
    window: Window,
    current_version: String,
    body: Label,
    install_button: Button,
}

impl UpdatePopup {
    pub fn new(
        app: &Application,
        update: &AvailableUpdate,
        current_version: &str,
        on_install: impl Fn() + 'static,
    ) -> Rc<Self> {
        let content = ui::vbox(16);
        content.append(&ui::brand_header(None));

        let intro = ui::vbox(6);
        intro.append(&ui::label(&format!("Nova verzija {}", update.version), &["big-title"]));
        let body = ui::wrapped(&body_text(current_version, &UpdateInstallState::Idle), &["muted"], 46);
        intro.append(&body);
        content.append(&intro);

        // Isti prozor kao podsjetnik kod pokretanja (bez okvira, brand kartica).
        let window = Window::builder()
            .application(app)
            .title("Lloyds Tracker")
            .resizable(false)
            .decorated(false)
            .build();
        window.add_css_class("brand");

        let buttons = ui::hbox(10);
        let install_button = ui::button("Ažuriraj", &["yellow"], on_install);
        install_button.set_hexpand(true);
        buttons.append(&install_button);

        let later_button = {
            let win = window.clone();
            ui::button("Kasnije", &["outline"], move || win.close())
        };
        buttons.append(&later_button);
        content.append(&buttons);

        content.add_css_class("brand-card");
        content.set_halign(Align::Center);
        content.set_valign(Align::Center);
        ui::pad(&content, 22);
        content.set_size_request(360, -1);

        // Esc = Kasnije.
        let key = EventControllerKey::new();
        {
            let win = window.clone();
            key.connect_key_pressed(move |_, keyval, _, _| {
                if keyval == Key::Escape {
                    win.close();
                    return Propagation::Stop;
                }
                Propagation::Proceed
            });
        }
        window.add_controller(key);

        window.set_child(Some(&content));
        ui::PanelFade::appear(&window);
        Rc::new(UpdatePopup { window, current_version: current_version.to_string(), body, install_button })
    }

    pub fn is_visible(&self) -> bool {
        self.window.is_visible()
    }

    /// Prati stanje „Ažuriraj” iz enginea.
    pub fn refresh(&self, install: &UpdateInstallState) {
        let label = install.button_label();
        if self.install_button.label().as_deref() != Some(label.as_str()) {
            self.install_button.set_label(&label);
        }
        self.install_button.set_sensitive(!install.is_busy());
        let text = body_text(&self.current_version, install);
        if self.body.text() != text {
            self.body.set_text(&text);
        }
        if install.is_failed() {
            self.body.add_css_class("warn");
        } else {
            self.body.remove_css_class("warn");
        }
    }

    pub fn close(&self) {
        self.window.close();
    }
}

fn body_text(current_version: &str, install: &UpdateInstallState) -> String {
    match install {
        UpdateInstallState::Failed(reason) => format!(
            "Ažuriranje nije uspjelo: {reason} Novu verziju možeš preuzeti ručno s GitHuba."
        ),
        _ => format!(
            "Imaš verziju {current_version}. Ažuriraj preuzima novu verziju, zamijeni postojeću \
             i ponovno pokrene aplikaciju — tracking se nastavlja. Gumb ostaje i u meniju."
        ),
    }
}
