import AppKit
import SwiftUI

/// Pop-up koji iskoči kod pokretanja aplikacije i u zadano vrijeme početka radnog dana
/// kao podsjetnik da se pokrene radni dan — inače se lako zaboravi startati tracking.
@MainActor
final class StartupReminderController {
    private var window: NSWindow?
    private var model: StartupReminderModel?
    /// Kad je podsjetnik prikazan i s kojom ponudom nadoknade — po tome se vidi je li
    /// otvoreni prozor u međuvremenu zastario (prenoćio, ili je radni dan tek počeo).
    private(set) var shownAt: Date?
    private(set) var shownBackfillFrom: Date?

    var isVisible: Bool { window != nil }

    /// `startOptions` (od početka radnog dana koji je već prošao — ili kraja zadnjeg današnjeg
    /// unosa — do početka trenutnog intervala, po mreži intervala) dodaje strelice ‹ › kojima
    /// se pomiče početak.
    /// `onStart` dobije odabrano vrijeme ili nil za start od sada.
    /// `snoozeLimit` daje granicu odgode za zadani trenutak (kraj radnog dana ili ponoć), a
    /// `nextReminderNote` tekst uz "Ne prikazuj danas" — oboje se računa uživo, jer prozor
    /// zna stajati satima.
    /// `onSnooze` dobije odabranu odgodu ili nil kad se odgoda više ne nudi (Esc pred kraj
    /// radnog dana) — tad se prozor samo zatvori.
    func show(
        dayTitle: String,
        startOptions: [Date],
        snoozeLimit: @escaping (Date) -> Date,
        nextReminderNote: @escaping (Date) -> String,
        onStart: @escaping (Date?) -> Void,
        onSnooze: @escaping (TimeInterval?) -> Void,
        onMuteToday: @escaping () -> Void
    ) {
        guard window == nil else { return }
        FocusReturn.remember()

        let model = StartupReminderModel(startOptions: startOptions)
        let view = StartupReminderView(
            dayTitle: dayTitle,
            model: model,
            snoozeLimit: snoozeLimit,
            nextReminderNote: nextReminderNote,
            onStart: { [weak self] from in
                self?.close()
                onStart(from)
            },
            onSnooze: { [weak self] duration in
                self?.close()
                onSnooze(duration)
            },
            onMuteToday: { [weak self] in
                self?.close()
                onMuteToday()
            }
        )
        let hosting = NSHostingView(rootView: view)
        let size = hosting.fittingSize

        // Isti floating panel kao kod prompta (gornji desni kut, iznad ostalih prozora).
        let panel = KeyablePanel(
            contentRect: NSRect(origin: .zero, size: size),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.level = .floating
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.isMovableByWindowBackground = true
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.contentView = hosting
        panel.setContentSize(size)
        let f = PromptController.promptScreen().visibleFrame
        panel.setFrameOrigin(NSPoint(x: f.maxX - size.width - 24, y: f.maxY - size.height - 24))
        panel.isReleasedWhenClosed = false
        PanelFade.appear(panel)
        window = panel
        self.model = model
        shownAt = Date()
        shownBackfillFrom = startOptions.first
    }

    /// Ponuda početaka vrijedi za interval u kojem je prozor prikazan — ako stoji satima,
    /// najkasniji početak zaostaje (prikazan u 8:40, u 11:00 i dalje nudi najviše 8:30).
    /// Engine mu na novom intervalu pošalje svježu ponudu; odabrano vrijeme ostaje odabrano
    /// ako je još u ponudi. Samo kad prozor već nudi nadoknadu i nova ponuda nije prazna —
    /// pojavu nadoknade i prenoćeni prozor rješava zamjena prozora u engineu.
    func updateStartOptions(_ options: [Date]) {
        guard let model, !model.startOptions.isEmpty, !options.isEmpty,
              options != model.startOptions else { return }
        let old = model.startOptions
        let selected = old.indices.contains(model.selection) ? old[model.selection] : nil
        model.selection = selected.flatMap { options.firstIndex(of: $0) }
            ?? min(model.selection, options.count - 1)
        model.startOptions = options
        shownBackfillFrom = options.first
    }

    func close() {
        if window != nil { FocusReturn.restoreSoon() }
        window?.orderOut(nil)
        window = nil
        model = nil
        shownAt = nil
        shownBackfillFrom = nil
    }
}

/// Ponuda početaka i odabir u otvorenom podsjetniku — engine je osvježava kad počne novi
/// interval (vidi `StartupReminderController.updateStartOptions`).
@MainActor
final class StartupReminderModel: ObservableObject {
    @Published var startOptions: [Date]
    /// Indeks u `startOptions`. Zadano je najraniji početak (početak radnog dana ili kraj
    /// zadnjeg današnjeg unosa) — to je razlog zašto je pop-up uopće iskočio u zadano vrijeme.
    @Published var selection = 0
    /// Odabrana odgoda u koracima od 30 min (zadano 1 h). Ako do kraja radnog dana više ne
    /// stane, vrijedi najdulja koja stane (`StartupReminderView.effectiveSnoozeSteps`).
    @Published var snoozeSteps = ReminderSnooze.defaultSteps

    init(startOptions: [Date]) {
        self.startOptions = startOptions
    }
}

struct StartupReminderView: View {
    let dayTitle: String
    @ObservedObject var model: StartupReminderModel
    let snoozeLimit: (Date) -> Date
    let nextReminderNote: (Date) -> String
    /// Parametar je odabrano vrijeme ili nil za start od sada.
    let onStart: (Date?) -> Void
    /// Parametar je odabrana odgoda ili nil kad se odgoda više ne nudi.
    let onSnooze: (TimeInterval?) -> Void
    let onMuteToday: () -> Void

    /// Nije prazno → nudi se i nadoknada jutra: početak se strelicama pomiče od početka
    /// radnog dana (ili kraja zadnjeg današnjeg unosa) do početka trenutnog intervala.
    private var startOptions: [Date] { model.startOptions }

    private var selection: Int {
        get { model.selection }
        nonmutating set { model.selection = newValue }
    }

    private var selectedStart: Date? {
        startOptions.indices.contains(selection) ? startOptions[selection] : nil
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 8) {
                Rectangle().fill(Color.lloydsYellow).frame(width: 18, height: 18)
                Text("LLOYDS")
                    .font(.system(size: 13, weight: .heavy))
                    .tracking(2)
                    .foregroundStyle(.white)
                Text("TRACKER")
                    .font(.system(size: 13, weight: .light))
                    .tracking(2)
                    .foregroundStyle(Color.lloydsGray)
                // Isto kao header menija — dug naslov ponedjeljkom ne smije u dva reda.
                Spacer(minLength: 0)
                Text(dayTitle)
                    .font(.system(size: 10))
                    .foregroundStyle(Color.lloydsGray.opacity(0.7))
                    .lineLimit(1)
                    .minimumScaleFactor(0.85)
            }

            VStack(alignment: .leading, spacing: 6) {
                Text("Novi radni dan?")
                    .font(.system(size: 20, weight: .heavy))
                    .foregroundStyle(.white)
                Text(subtitle)
                    .font(.system(size: 12))
                    .foregroundStyle(Color.lloydsGray)
                    .fixedSize(horizontal: false, vertical: true)
            }

            // Vrijeme odgode i granica (kraj radnog dana) se mijenjaju dok prozor stoji —
            // tekst se osvježava svake minute.
            TimelineView(.everyMinute) { context in
                let now = context.date
                let maxSteps = ReminderSnooze.maxSteps(now: now, limit: snoozeLimit(now))
                VStack(alignment: .leading, spacing: 16) {
                    VStack(alignment: .leading, spacing: 8) {
                        startRow
                        if maxSteps > 0 {
                            snoozeRow(steps: min(model.snoozeSteps, maxSteps), maxSteps: maxSteps)
                            Text(snoozeExplanation(now: now, steps: min(model.snoozeSteps, maxSteps)))
                                .font(.system(size: 11))
                                .foregroundStyle(Color.lloydsGray.opacity(0.65))
                                .fixedSize(horizontal: false, vertical: true)
                                .padding(.horizontal, 2)
                        }
                    }
                    muteRow(note: nextReminderNote(now))
                }
            }
        }
        .padding(22)
        .frame(width: 400)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(Color.lloydsBlack)
        )
        .overlay(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .stroke(Color.lloydsYellow.opacity(0.35), lineWidth: 1)
        )
        .preferredColorScheme(.dark)
        // Esc = odgoda s odabranim trajanjem (zatvaranje bez odluke ne smije utišati dan).
        .onExitCommand { snooze() }
    }

    /// Vrijeme je u samom gumbu, a ‹ › ga pomiču za jedan interval — jedan klik za zadano,
    /// bez zasebnog izbornika.
    private var startRow: some View {
        HStack(spacing: 2) {
            if !startOptions.isEmpty {
                stepButton("chevron.left", yellow: true, enabled: selection > 0) { selection -= 1 }
            }
            Button { onStart(selectedStart) } label: {
                HStack(spacing: 6) {
                    Image(systemName: "play.fill")
                        .font(.system(size: 11, weight: .bold))
                    Text(startTitle)
                        .font(.system(size: 13, weight: .bold))
                        .monospacedDigit()
                }
                .frame(maxWidth: .infinity)
                .padding(.vertical, 10)
                .background(RoundedRectangle(cornerRadius: 10).fill(Color.lloydsYellow))
                .foregroundStyle(Color.lloydsBlack)
            }
            .buttonStyle(.plain)
            if !startOptions.isEmpty {
                stepButton("chevron.right", yellow: true, enabled: selection < startOptions.count - 1) { selection += 1 }
            }
        }
    }

    /// Odgoda — isti oblik kao Start, ali siva: ‹ › mijenjaju trajanje za 30 min.
    private func snoozeRow(steps: Int, maxSteps: Int) -> some View {
        HStack(spacing: 2) {
            stepButton("chevron.left", yellow: false, enabled: steps > 1) { model.snoozeSteps = steps - 1 }
            Button { snooze() } label: {
                HStack(spacing: 6) {
                    Image(systemName: "clock.arrow.circlepath")
                        .font(.system(size: 11, weight: .semibold))
                    Text("Podsjeti za \(ReminderSnooze.label(steps: steps))")
                        .font(.system(size: 13, weight: .semibold))
                        .monospacedDigit()
                }
                .frame(maxWidth: .infinity)
                .padding(.vertical, 10)
                .background(
                    RoundedRectangle(cornerRadius: 10)
                        .fill(Color.white.opacity(0.04))
                        .overlay(RoundedRectangle(cornerRadius: 10).stroke(Color.white.opacity(0.18), lineWidth: 1))
                )
                .foregroundStyle(Color.white.opacity(0.88))
                .clickArea(cornerRadius: 10)
            }
            .buttonStyle(.plain)
            stepButton("chevron.right", yellow: false, enabled: steps < maxSteps) { model.snoozeSteps = steps + 1 }
        }
    }

    /// "Ne prikazuj danas" — utiša oba podsjetnika do kraja dana (i nakon restarta).
    private func muteRow(note: String) -> some View {
        VStack(spacing: 12) {
            Rectangle().fill(Color.white.opacity(0.08)).frame(height: 1)
            HStack(spacing: 6) {
                Button(action: onMuteToday) {
                    HStack(spacing: 6) {
                        Image(systemName: "moon.zzz")
                            .font(.system(size: 11))
                            .foregroundStyle(Color.lloydsGray.opacity(0.7))
                        Text("Ne prikazuj danas")
                            .font(.system(size: 12, weight: .semibold))
                            .underline()
                            .foregroundStyle(Color.lloydsGray)
                    }
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                Spacer(minLength: 8)
                Text(note)
                    .font(.system(size: 10))
                    .foregroundStyle(Color.lloydsGray.opacity(0.5))
                    .lineLimit(1)
            }
        }
    }

    /// Odgoda s trajanjem koje se vidi u gumbu — mjereno od trenutka klika.
    private func snooze() {
        let now = Date()
        let maxSteps = ReminderSnooze.maxSteps(now: now, limit: snoozeLimit(now))
        guard maxSteps > 0 else { return onSnooze(nil) }
        onSnooze(TimeInterval(min(model.snoozeSteps, maxSteps)) * ReminderSnooze.step)
    }

    private func snoozeExplanation(now: Date, steps: Int) -> String {
        let at = now.addingTimeInterval(TimeInterval(steps) * ReminderSnooze.step)
        return "Podsjetnik se ponovno prikazuje u \(Fmt.hhmm(at)). Ako prije toga zaklopiš laptop ili odeš od računala, prikazat će se čim se vratiš."
    }

    private var startTitle: String {
        selectedStart.map { "Start od \(Fmt.hhmm($0))" } ?? "Start — počni radni dan"
    }

    /// Strelica uz gumb — pomiče početak (žuta, uz Start) ili trajanje odgode (siva).
    private func stepButton(_ systemName: String, yellow: Bool, enabled: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: systemName)
                .font(.system(size: 12, weight: .heavy))
                .frame(width: 30)
                .padding(.vertical, 10)
                .background(
                    RoundedRectangle(cornerRadius: 10)
                        .fill(yellow ? Color.lloydsYellow.opacity(enabled ? 1 : 0.35) : Color.white.opacity(enabled ? 0.08 : 0.04))
                )
                .foregroundStyle(yellow ? Color.lloydsBlack.opacity(enabled ? 1 : 0.5) : Color.white.opacity(enabled ? 0.8 : 0.3))
                .clickArea(cornerRadius: 10)
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
    }

    private var subtitle: String {
        guard !startOptions.isEmpty else {
            return "Tracking još nije pokrenut. Klikni Start da počneš bilježiti vrijeme."
        }
        return "Tracking još nije pokrenut. Strelicama odaberi od kad radiš — nakon Starta te prompt odmah pita za propušteno vrijeme."
    }
}
