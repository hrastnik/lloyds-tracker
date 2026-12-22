import SwiftUI

/// Postavke u tabovima (nativni macOS pattern). Sve u jednoj listi je preraslo visinu
/// ekrana, pa je razbijeno u tri kratke grupe; prozor ima fiksnu visinu, a pojedini tab
/// scrolla ako je duži — nikad se ne odreže.
struct SettingsView: View {
    @ObservedObject var engine: TrackerEngine

    /// Visina odabrana da najviši tab ("Radni dan") stane bez scrollanja — izmjereno
    /// `NSHostingView.fittingSize`-om tog taba (821), plus par piksela zraka.
    private let contentHeight: CGFloat = 823

    /// Na manjem ekranu (npr. 13" s dockom dolje) prozor ne smije ispasti ispod ruba —
    /// visina se ograniči na vidljivi dio ekrana minus naslovna traka s tabovima, a tab
    /// onda scrolla. Isto radi i Windows `SettingsForm` (`WorkingArea.Height`).
    private var fittedHeight: CGFloat {
        guard let visible = NSScreen.main?.visibleFrame.height else { return contentHeight }
        return max(400, min(contentHeight, visible - 100))
    }

    var body: some View {
        TabView {
            promptTab
                .tabItem { Label("Promptanje", systemImage: "bell.badge") }
            dayTab
                .tabItem { Label("Radni dan", systemImage: "clock.arrow.circlepath") }
            systemTab
                .tabItem { Label("Sustav", systemImage: "gearshape") }
            aiTab
                .tabItem { Label("AI prompt", systemImage: "sparkles") }
        }
        .frame(width: 480, height: fittedHeight)
        .tint(Color.lloydsYellow)
    }

    // MARK: - Tabovi

    var promptTab: some View {
        Form {
            Section("Promptanje") {
                Picker("Interval", selection: $engine.settings.intervalMinutes) {
                    ForEach([5, 10, 15, 20, 30, 45, 60], id: \.self) { m in
                        Text("\(m) min").tag(m)
                    }
                }
                Picker("Stil prompta", selection: $engine.settings.promptStyle) {
                    ForEach(PromptStyle.allCases) { style in
                        Text(style.label).tag(style)
                    }
                }
                Toggle("Zvuk kod prompta", isOn: $engine.settings.soundEnabled)
            }

            Section("Povijest") {
                Picker("Broj zapamćenih unosa", selection: $engine.settings.historyLimit) {
                    ForEach([5, 10, 15, 25, 50], id: \.self) { n in
                        Text("\(n)").tag(n)
                    }
                }
                caption("Koliko se nedavnih unosa pamti za pre-fill i listanje (↑/↓) u promptu.")
            }
        }
        .formStyle(.grouped)
    }

    var dayTab: some View {
        Form {
            Section("Početak radnog dana") {
                Toggle("Podsjetnik u zadano vrijeme", isOn: $engine.settings.workdayStartEnabled)
                caption("Svaki dan u \(workdayStartClock) iskoči pop-up i pita želiš li pokrenuti radni dan — ali samo ako tracking već nije aktivan. Ako je računalo u \(workdayStartClock) bilo ugašeno ili je spavalo, podsjetnik ne propada: iskoči čim ga probudiš. Javlja se jednom dnevno.")
                DatePicker("Vrijeme", selection: workdayStartTime, displayedComponents: .hourAndMinute)
                    .disabled(!engine.settings.workdayStartEnabled)
                Toggle("Ponudi i nadoknadu od tog vremena", isOn: $engine.settings.workdayStartBackfillEnabled)
                    .disabled(!engine.settings.workdayStartEnabled)
                caption("Određuje što pop-up nudi kad ga otvoriš nakon \(workdayStartClock). Uključeno: gumb „Start od \(workdayStartClock)” upisuje dan od \(workdayStartClock), pa te prompt odmah pita što si radio od \(workdayStartClock) — npr. probudiš laptop u \(workdayStartExample) i prompt te pita za \(workdayStartClock)–\(workdayStartExample) (tekući blok ide u sljedeći prompt). Strelicama ‹ › uz gumb pomičeš početak po intervalima — zadnji korak je start od sada. Isključeno: pop-up ima samo „Start” i tracking teče od trenutka klika — jutro ostaje neupisano.")
                // Opis kao podnaslov u istom retku (a ne zaseban `caption`) — tab je ionako
                // najviši, pa svaki red više diže visinu prozora.
                Toggle(isOn: $engine.settings.skipWeekendReminders) {
                    Text("Preskoči vikende")
                    Text("Subotom i nedjeljom nema podsjetnika u zadano vrijeme ni kod pokretanja aplikacije.")
                }
            }

            Section("Automatsko zaustavljanje") {
                Toggle("Zaustavi tracking u zadano vrijeme", isOn: $engine.settings.autoStopEnabled)
                DatePicker("Vrijeme", selection: autoStopTime, displayedComponents: .hourAndMinute)
                    .disabled(!engine.settings.autoStopEnabled)
                caption("Minutu prije iskoči upozorenje s produženjem (+15 / +30 / +45 / +1 h), koje vrijedi samo za taj dan. Bez reakcije — ili ako je računalo tada ugašeno ili spava — dan se zatvara u to vrijeme, a prompt pita za blokove od zadnjeg zapisa.")
            }

            Section("Odsutnost") {
                Toggle("Detekcija neaktivnosti (tipkovnica/miš)", isOn: $engine.settings.idleDetectionEnabled)
                Picker("Prag neaktivnosti", selection: $engine.settings.idleThresholdMinutes) {
                    ForEach([3, 5, 10, 15], id: \.self) { m in
                        Text("\(m) min").tag(m)
                    }
                }
                .disabled(!engine.settings.idleDetectionEnabled)
                Toggle("Bilježi pauzu kad je ekran zaključan", isOn: $engine.settings.lockPauseEnabled)
                caption("Uključeno: razdoblje odsutnosti se bilježi kao pauza, a prompt čeka da se vratiš. Isključeno: prompt te u zakazano vrijeme samo pita što si radio.")
            }
        }
        .formStyle(.grouped)
    }

    var systemTab: some View {
        Form {
            Section("Sustav") {
                Toggle("Pokreni kod prijave (launch at login)", isOn: $engine.settings.launchAtLogin)
                if let status = engine.launchAtLoginStatus {
                    Text(status)
                        .font(.caption)
                        .foregroundStyle(.orange)
                }
                Toggle("Podsjetnik kod pokretanja (pop-up)", isOn: $engine.settings.showStartupReminder)
                caption("Kad se app pokrene u radnom vremenu, iskoči pop-up da te podsjeti da pokreneš radni dan ako tracking još nije aktivan. Prije početka radnog dana čeka zadano vrijeme, a nakon automatskog zaustavljanja šuti. Tracking prekinut gašenjem računala se sam nastavlja.")
            }

            Section("Nova verzija") {
                LabeledContent("Trenutna verzija", value: UpdateChecker.currentVersion ?? "nepoznata")
                Toggle("Provjeravaj nove verzije", isOn: $engine.settings.updateCheckEnabled)
                caption("Jednom dnevno provjeri na GitHubu je li izašla nova verzija. Ako je, javi se jednom pop-upom, a gumb „Ažuriraj” ostaje u meniju. Ažuriraj preuzme novu verziju, zamijeni postojeću i ponovno pokrene aplikaciju — tracking se nastavlja.")
                HStack {
                    Button("Provjeri sada") { engine.checkForUpdate() }
                        .disabled(!engine.settings.updateCheckEnabled || engine.updateInstall.isBusy)
                    if let status = engine.updateStatus {
                        Text(status)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }
                if let update = engine.availableUpdate {
                    HStack {
                        Button(engine.updateInstall == .idle ? "Ažuriraj na \(update.version)" : engine.updateInstall.buttonLabel) {
                            engine.installUpdate()
                        }
                        .disabled(engine.updateInstall.isBusy)
                        if case .failed(let reason) = engine.updateInstall {
                            Text(reason)
                                .font(.caption)
                                .foregroundStyle(.orange)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                }
            }

            Section("Podaci") {
                LabeledContent("Lokacija logova") {
                    Text(engine.settings.logFolder.isEmpty ? Store.directory.path : engine.settings.logFolder)
                        .font(.system(size: 11, design: .monospaced))
                        .textSelection(.enabled)
                        .lineLimit(2)
                }
                if let status = engine.logFolderStatus {
                    Text(status)
                        .font(.caption)
                        .foregroundStyle(.orange)
                        .fixedSize(horizontal: false, vertical: true)
                }
                caption("Ovdje se za svaki dan upisuje jedna JSON datoteka s unosima. Kad promijeniš lokaciju, postojeći logovi se premjeste u novi folder. Postavke i povijest ostaju u zadanom.")
                HStack {
                    Button("Promijeni…") { chooseLogFolder() }
                    Button("Vrati zadanu") { engine.setLogFolder("") }
                        .disabled(engine.settings.logFolder.isEmpty)
                    Spacer()
                    Button("Otvori folder") { NSWorkspace.shared.open(Store.logDirectory) }
                }
            }
        }
        .formStyle(.grouped)
    }

    /// Predložak za „Kopiraj AI prompt” u Pregledu dana. Prompt je dugačak, pa ima svoj
    /// tab: editor uzme većinu visine, a ispod su oznake koje se zamijene podacima dana.
    var aiTab: some View {
        Form {
            Section("AI prompt") {
                caption("Gumb „Kopiraj AI prompt” u Pregledu dana kopira ovaj tekst s podacima prikazanog dana. Zalijepi ga AI agentu (npr. Claude Code) da upiše dan u Productive. Dopiši što god agent treba znati — tko je PM, gdje su tvoja pravila, kako želiš da te pita.")
                TextEditor(text: aiPromptText)
                    .font(.system(size: 11, design: .monospaced))
                    .scrollContentBackground(.hidden)
                    .padding(6)
                    .background(RoundedRectangle(cornerRadius: 6).fill(Color.primary.opacity(0.04)))
                    .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.primary.opacity(0.12)))
                    .frame(height: 400)
            }

            Section("Oznake") {
                ForEach(AIPrompt.placeholders, id: \.tag) { placeholder in
                    LabeledContent {
                        Text(placeholder.info)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    } label: {
                        Text(placeholder.tag)
                            .font(.system(size: 12, design: .monospaced))
                            .textSelection(.enabled)
                    }
                }
                HStack {
                    caption(engine.settings.aiPrompt.isEmpty ? "Koristi se zadani prompt." : "Koristi se tvoj prompt.")
                    Spacer()
                    Button("Vrati zadani prompt") { engine.settings.aiPrompt = "" }
                        .disabled(engine.settings.aiPrompt.isEmpty)
                }
            }
        }
        .formStyle(.grouped)
    }

    // MARK: - Pomoćno

    private func chooseLogFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.directoryURL = Store.logDirectory
        panel.message = "Odaberi folder za logove. Postojeći logovi će se premjestiti u njega."
        panel.prompt = "Odaberi"
        NSApp.activate(ignoringOtherApps: true)
        if panel.runModal() == .OK, let url = panel.url {
            engine.setLogFolder(url.path)
        }
    }

    /// Editor prikazuje predložak koji vrijedi; zadani tekst se sprema kao "" (vidi
    /// `AppSettings.aiPrompt`).
    private var aiPromptText: Binding<String> {
        Binding(
            get: { AIPrompt.template(engine.settings) },
            set: { engine.settings.aiPrompt = AIPrompt.stored($0) }
        )
    }

    private func caption(_ text: String) -> some View {
        Text(text)
            .font(.caption)
            .foregroundStyle(.secondary)
            .fixedSize(horizontal: false, vertical: true)
    }

    /// Postavljeno vrijeme početka radnog dana u opisima opcija — tako opis govori o
    /// konkretnom satu ("Start od 08:30"), a ne o apstraktnom "zadanom vremenu". Isti
    /// `HH:mm` format kao gumb u podsjetniku (`Fmt.hhmm`), da se tekstovi poklapaju.
    private var workdayStartClock: String {
        Self.clock(minutesOfDay: engine.settings.workdayStartHour * 60 + engine.settings.workdayStartMinute)
    }

    /// Vrijeme buđenja laptopa u primjeru nadoknade — 1 h 15 min nakon početka radnog
    /// dana, da primjer ostane smislen i kad je početak pomaknut (npr. 10:00 → 11:15).
    private var workdayStartExample: String {
        Self.clock(minutesOfDay: engine.settings.workdayStartHour * 60 + engine.settings.workdayStartMinute + 75)
    }

    private static func clock(minutesOfDay: Int) -> String {
        let m = ((minutesOfDay % 1440) + 1440) % 1440
        return String(format: "%02d:%02d", m / 60, m % 60)
    }

    private var autoStopTime: Binding<Date> {
        timeBinding(hour: \.autoStopHour, minute: \.autoStopMinute)
    }

    private var workdayStartTime: Binding<Date> {
        timeBinding(hour: \.workdayStartHour, minute: \.workdayStartMinute)
    }

    /// DatePicker radi s Date-om, a postavke su sat+minuta — most između to dvoje.
    private func timeBinding(
        hour: WritableKeyPath<AppSettings, Int>,
        minute: WritableKeyPath<AppSettings, Int>
    ) -> Binding<Date> {
        Binding(
            get: {
                let cal = Calendar.current
                return cal.date(
                    bySettingHour: engine.settings[keyPath: hour],
                    minute: engine.settings[keyPath: minute],
                    second: 0,
                    of: Date()
                ) ?? Date()
            },
            set: { newValue in
                let comps = Calendar.current.dateComponents([.hour, .minute], from: newValue)
                engine.settings[keyPath: hour] = comps.hour ?? 0
                engine.settings[keyPath: minute] = comps.minute ?? 0
            }
        )
    }
}
