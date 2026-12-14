import AppKit
import SwiftUI

/// Pop-up koji jednom po verziji javi da je izašla nova verzija. Poslije toga obavijest
/// ostaje samo u meniju.
@MainActor
final class UpdatePopupController {
    private var window: NSWindow?

    var isVisible: Bool { window != nil }

    /// Pop-up ostaje otvoren dok traje ažuriranje — u njemu se vidi napredak, a nakon
    /// greške poruka i ručno preuzimanje.
    func show(update: AvailableUpdate, currentVersion: String, engine: TrackerEngine) {
        guard window == nil else { return }
        FocusReturn.remember()

        let view = UpdatePopupView(
            engine: engine,
            update: update,
            currentVersion: currentVersion,
            onDismiss: { [weak self] in self?.close() }
        )
        let hosting = NSHostingView(rootView: view)
        let size = hosting.fittingSize

        // Isti floating panel kao podsjetnik (gornji desni kut, iznad ostalih prozora).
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
    }

    func close() {
        if window != nil { FocusReturn.restoreSoon() }
        window?.orderOut(nil)
        window = nil
    }
}

struct UpdatePopupView: View {
    @ObservedObject var engine: TrackerEngine
    let update: AvailableUpdate
    let currentVersion: String
    let onDismiss: () -> Void

    private var state: UpdateInstallState { engine.updateInstall }

    private var message: String {
        if case .failed(let reason) = state {
            return "Ažuriranje nije uspjelo: \(reason) Novu verziju možeš preuzeti ručno s GitHuba."
        }
        return "Imaš verziju \(currentVersion). Ažuriraj preuzima novu verziju, zamijeni postojeću i ponovno pokrene aplikaciju — tracking se nastavlja. Gumb ostaje i u meniju."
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
                Spacer()
            }

            VStack(alignment: .leading, spacing: 6) {
                Text("Nova verzija \(update.version)")
                    .font(.system(size: 20, weight: .heavy))
                    .foregroundStyle(.white)
                Text(message)
                    .font(.system(size: 12))
                    .foregroundStyle(state.isFailed ? Color.orange : Color.lloydsGray)
                    .fixedSize(horizontal: false, vertical: true)
            }

            HStack(spacing: 10) {
                Button { engine.installUpdate() } label: {
                    HStack(spacing: 6) {
                        if state.isBusy {
                            ProgressView().controlSize(.small).tint(Color.lloydsBlack)
                        } else {
                            Image(systemName: "arrow.down.circle.fill")
                                .font(.system(size: 12, weight: .bold))
                        }
                        Text(state.buttonLabel)
                            .font(.system(size: 13, weight: .bold))
                            .monospacedDigit()
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 10)
                    .background(RoundedRectangle(cornerRadius: 10).fill(Color.lloydsYellow))
                    .foregroundStyle(Color.lloydsBlack)
                }
                .buttonStyle(.plain)
                .disabled(state.isBusy)

                Button(action: onDismiss) {
                    Text("Kasnije")
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundStyle(Color.lloydsGray)
                        .padding(.vertical, 10)
                        .padding(.horizontal, 16)
                        .background(
                            RoundedRectangle(cornerRadius: 10)
                                .stroke(Color.white.opacity(0.2), lineWidth: 1)
                        )
                        .clickArea(cornerRadius: 10)
                }
                .buttonStyle(.plain)
            }
        }
        .padding(22)
        .frame(width: 360)
        .background(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .fill(Color.lloydsBlack)
        )
        .overlay(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .stroke(Color.lloydsYellow.opacity(0.35), lineWidth: 1)
        )
        .preferredColorScheme(.dark)
        .onExitCommand(perform: onDismiss)
    }
}
