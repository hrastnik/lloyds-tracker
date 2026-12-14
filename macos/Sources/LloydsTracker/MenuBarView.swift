import SwiftUI

struct MenuBarView: View {
    @ObservedObject var engine: TrackerEngine
    @Environment(\.openSettings) private var openSettings
    @Environment(\.openWindow) private var openWindow

    private let maxVisibleEntries = 8

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
            if let update = engine.availableUpdate {
                updateBanner(update)
            }
            Divider().overlay(Color.white.opacity(0.1))
            statusSection
            Divider().overlay(Color.white.opacity(0.1))
            entriesSection
            Divider().overlay(Color.white.opacity(0.1))
            footer
        }
        .frame(width: 340)
        .background(Color.lloydsBlack)
        .preferredColorScheme(.dark)
        .onAppear {
            engine.openSummary = {
                NSApp.activate(ignoringOtherApps: true)
                openWindow(id: "summary")
            }
        }
    }

    private var header: some View {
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
            // "ponedjeljak, 26.10.2026." je najduži naslov (338 pt uz Spacer bez minimuma, meni
            // ima 340) — sa zadanim razmakom Spacera se lomio u dva reda.
            Spacer(minLength: 0)
            Text(Fmt.dayTitle.string(from: Date()))
                .font(.system(size: 10))
                .foregroundStyle(Color.lloydsGray.opacity(0.7))
                .lineLimit(1)
                .minimumScaleFactor(0.85)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
    }

    /// Obavijest o novoj verziji — „Ažuriraj” preuzme i postavi novu verziju (meni ostaje
    /// otvoren, pa se vidi napredak); nakon greške vodi na ručno preuzimanje.
    private func updateBanner(_ update: AvailableUpdate) -> some View {
        Button {
            if engine.updateInstall.isFailed { dismissMenu() }
            engine.installUpdate()
        } label: {
            HStack(spacing: 6) {
                Image(systemName: engine.updateInstall.isFailed ? "exclamationmark.triangle.fill" : "arrow.down.circle.fill")
                    .font(.system(size: 12, weight: .bold))
                Text(engine.updateInstall.isFailed ? "Ažuriranje nije uspjelo" : "Nova verzija \(update.version)")
                    .font(.system(size: 12, weight: .semibold))
                Spacer()
                Text(engine.updateInstall.buttonLabel)
                    .font(.system(size: 11, weight: .bold))
                    .monospacedDigit()
            }
            .foregroundStyle(Color.lloydsBlack)
            .padding(.horizontal, 16)
            .padding(.vertical, 8)
            .background(Color.lloydsYellow)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    private var statusSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Circle()
                    .fill(statusColor)
                    .frame(width: 8, height: 8)
                Text(engine.statusText)
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(.white)
                Spacer()
                // Dok se čeka povratak granica je već prošla — bez `canPromptNow` bi tu
                // stajalo "prompt za 00:00", a prompt dolazi tek kad se vratiš.
                if engine.canPromptNow, let next = engine.nextPromptAt {
                    TimelineView(.periodic(from: .now, by: 1)) { context in
                        Text("prompt za \(Fmt.countdown(next.timeIntervalSince(context.date)))")
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(Color.lloydsYellow)
                    }
                }
            }

            if let autoStop = engine.autoStopText {
                HStack(spacing: 5) {
                    Image(systemName: "moon.stars")
                        .font(.system(size: 9))
                    Text(autoStop)
                        .font(.system(size: 10))
                }
                .foregroundStyle(Color.lloydsGray.opacity(0.7))
            }

            if engine.canPromptNow {
                Button {
                    // MenuBarExtra (.window) se ne zatvara sam kad se klikne gumb — bez
                    // ovoga bi prompt iskočio ispod otvorenog popovera.
                    dismissMenu()
                    engine.manualPrompt()
                } label: {
                    HStack(spacing: 6) {
                        Image(systemName: "square.and.pencil")
                            .font(.system(size: 10, weight: .bold))
                        Text("Zapiši sada")
                            .font(.system(size: 12, weight: .semibold))
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 7)
                    .foregroundStyle(Color.lloydsYellow)
                    .background(
                        RoundedRectangle(cornerRadius: 8)
                            .fill(Color.lloydsYellow.opacity(0.12))
                            .overlay(
                                RoundedRectangle(cornerRadius: 8)
                                    .stroke(Color.lloydsYellow.opacity(0.5), lineWidth: 1)
                            )
                    )
                }
                .buttonStyle(.plain)
                .help("Zapiši period do sada i (ako želiš) reci čime nastavljaš")
            }

            if engine.awaitingFinalAnswer {
                // Dan je zatvoren, a zadnji prompt čeka odgovor — pauza/stop tu nemaju
                // smisla, pa nudimo samo povratak na taj prompt.
                Button {
                    dismissMenu()
                    engine.focusFinalPrompt()
                } label: {
                    HStack(spacing: 6) {
                        Image(systemName: "square.and.pencil")
                            .font(.system(size: 10, weight: .bold))
                        Text("Otvori zadnji zapis")
                            .font(.system(size: 12, weight: .semibold))
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 7)
                    .foregroundStyle(Color.lloydsYellow)
                    .background(
                        RoundedRectangle(cornerRadius: 8)
                            .fill(Color.lloydsYellow.opacity(0.12))
                            .overlay(
                                RoundedRectangle(cornerRadius: 8)
                                    .stroke(Color.lloydsYellow.opacity(0.5), lineWidth: 1)
                            )
                    )
                }
                .buttonStyle(.plain)
                .help("Dan je završen — zapiši zadnji period da se dan zatvori")
            } else if engine.isTracking {
                HStack(spacing: 8) {
                    if engine.pauseUntil == nil {
                        // Pauza i "Završi dan" zatvaraju meni kao "Zapiši sada" (i kao na
                        // Windowsima/Linuxu); Start/Nastavi ga ostave otvorenog s novim stanjem.
                        Menu {
                            Button("15 minuta") { pauseAndDismiss(15) }
                            Button("30 minuta") { pauseAndDismiss(30) }
                            Button("1 sat") { pauseAndDismiss(60) }
                            Button("Do nastavka") { pauseAndDismiss(nil) }
                        } label: {
                            Label("Pauziraj", systemImage: "pause.fill")
                                .font(.system(size: 12, weight: .semibold))
                                .foregroundStyle(Color.lloydsGray)
                        }
                        .menuStyle(.borderlessButton)
                        .fixedSize()
                    } else {
                        Button {
                            engine.resume()
                        } label: {
                            pillLabel("Nastavi", systemImage: "play.fill", color: .lloydsYellow)
                        }
                        .buttonStyle(.plain)
                    }
                    Spacer()
                    Button {
                        // Stop može otvoriti zadnji prompt — ne smije iskočiti ispod menija.
                        dismissMenu()
                        engine.stop()
                    } label: {
                        pillLabel("Završi dan", systemImage: "stop.fill", color: stopRed)
                    }
                    .buttonStyle(.plain)
                }
            } else {
                if engine.isStartReminderMutedToday {
                    mutedReminderRow
                }
                Button {
                    engine.start()
                } label: {
                    HStack {
                        Image(systemName: "play.fill")
                        Text("Start — počni radni dan")
                            .font(.system(size: 12, weight: .bold))
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 8)
                    .background(RoundedRectangle(cornerRadius: 8).fill(Color.lloydsYellow))
                    .foregroundStyle(Color.lloydsBlack)
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
    }

    /// "Ne prikazuj danas" iz podsjetnika — vidi se do Starta ili kraja dana. "Poništi"
    /// vraća današnje podsjetnike, ali pop-up ne prikazuje odmah.
    private var mutedReminderRow: some View {
        HStack(spacing: 6) {
            Image(systemName: "moon.zzz")
                .font(.system(size: 10))
            Text("Podsjetnik utišan do sutra")
                .font(.system(size: 11))
            Text("·")
                .font(.system(size: 11))
            Button {
                engine.unmuteStartReminder()
            } label: {
                Text("Poništi")
                    .font(.system(size: 11, weight: .semibold))
                    .underline()
                    .foregroundStyle(Color.lloydsYellow)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("Vrati današnji podsjetnik na početak radnog dana")
            Spacer(minLength: 0)
        }
        .foregroundStyle(Color.lloydsGray.opacity(0.8))
    }

    private let stopRed = Color(red: 1.0, green: 0.36, blue: 0.31)

    private func pauseAndDismiss(_ minutes: Int?) {
        dismissMenu()
        engine.pause(minutes: minutes)
    }

    /// Zatvara popover iz status bara. MenuBarExtra u `.window` stilu nema dismiss API,
    /// a popover je key window — pa ga zatvaramo izravno. Naslovnu traku imaju samo
    /// "pravi" prozori (Pregled dana, Postavke), koje ne smijemo dirati.
    private func dismissMenu() {
        if let w = NSApp.keyWindow, !w.styleMask.contains(.titled) {
            w.orderOut(nil)
        }
    }

    /// Vidljivi "pill" gumb za crnu pozadinu — default macOS button style se ovdje
    /// renderira kao prazna crna ploha, pa gumbe stiliziramo ručno.
    private func pillLabel(_ title: String, systemImage: String, color: Color) -> some View {
        HStack(spacing: 5) {
            Image(systemName: systemImage)
                .font(.system(size: 10, weight: .bold))
            Text(title)
                .font(.system(size: 12, weight: .semibold))
        }
        .foregroundStyle(color)
        .padding(.horizontal, 12)
        .padding(.vertical, 6)
        .background(
            RoundedRectangle(cornerRadius: 8)
                .fill(color.opacity(0.12))
                .overlay(
                    RoundedRectangle(cornerRadius: 8)
                        .stroke(color.opacity(0.5), lineWidth: 1)
                )
        )
    }

    private var statusColor: Color {
        if !engine.isTracking { return Color.lloydsGray.opacity(0.5) }
        if engine.awaitingFinalAnswer { return Color.lloydsGray }
        if engine.pauseUntil != nil { return .orange }
        if engine.awaitingReturnSince != nil { return .blue }
        return Color.lloydsYellow
    }

    private var entriesSection: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text("DANAS")
                    .font(.system(size: 10, weight: .heavy))
                    .tracking(1.5)
                    .foregroundStyle(Color.lloydsGray)
                Spacer()
                let total = Summarize.workTotal(engine.entries)
                if total > 0 {
                    Text("ukupno \(Fmt.dur(total))")
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(Color.lloydsYellow)
                }
            }
            if engine.entries.isEmpty {
                Text("Još nema unosa.")
                    .font(.system(size: 11))
                    .foregroundStyle(Color.lloydsGray.opacity(0.6))
                    .padding(.vertical, 6)
            } else {
                // Bez ScrollView-a: MenuBarExtra prozor zna krivo izmjeriti fleksibilnu
                // visinu pa odreže sadržaj. Fiksan broj redova → točna visina.
                let hidden = engine.entries.count - maxVisibleEntries
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(engine.entries.suffix(maxVisibleEntries).reversed()) { entry in
                        entryRow(entry)
                    }
                    if hidden > 0 {
                        Button {
                            // Ovo su raniji unosi današnjeg dana — uvijek danas.
                            engine.summaryDay.show(Date())
                            NSApp.activate(ignoringOtherApps: true)
                            openWindow(id: "summary")
                        } label: {
                            Text("… i još \(hidden) ranijih — Pregled dana")
                                .font(.system(size: 10))
                                .foregroundStyle(Color.lloydsGray.opacity(0.7))
                                .underline()
                                .padding(.vertical, 4)
                                .clickArea()
                        }
                        .buttonStyle(.plain)
                    }
                }
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 10)
    }

    private func entryRow(_ entry: Entry) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text("\(Fmt.hhmm(entry.start))–\(Fmt.hhmm(entry.end))")
                .font(.system(size: 10, design: .monospaced))
                .foregroundStyle(Color.lloydsGray.opacity(entry.kind == .pause ? 0.5 : 0.9))
            Text(entry.text)
                .font(.system(size: 11))
                .italic(entry.kind == .pause)
                .foregroundStyle(entry.kind == .pause ? Color.lloydsGray.opacity(0.5) : .white)
                .lineLimit(1)
            Spacer()
            Text(Fmt.dur(entry.duration))
                .font(.system(size: 10, design: .monospaced))
                .foregroundStyle(Color.lloydsGray.opacity(0.7))
        }
        .padding(.vertical, 2)
    }

    private var footer: some View {
        HStack {
            footerLink("Pregled dana") {
                // Prije aktivacije — ona prozoru vrati fokus, a fokus briše vrijeme odlaska.
                engine.summaryDay.reopen()
                NSApp.activate(ignoringOtherApps: true)
                openWindow(id: "summary")
            }
            Spacer()
            footerLink("Postavke…") {
                NSApp.activate(ignoringOtherApps: true)
                openSettings()
            }
            Spacer()
            footerLink("Izlaz") {
                NSApp.terminate(nil)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
    }

    /// Tekstualni link u podnožju s površinom za klik većom od samog teksta.
    private func footerLink(_ title: String, action: @escaping () -> Void) -> some View {
        HoverButton(action: action) { hovering in
            Text(title)
                .font(.system(size: 11))
                .foregroundStyle(hovering ? Color.white : Color.lloydsGray)
                .padding(.vertical, 5)
                .padding(.horizontal, 6)
        }
    }
}
