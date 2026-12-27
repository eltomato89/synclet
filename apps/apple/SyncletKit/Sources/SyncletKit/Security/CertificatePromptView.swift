import SwiftUI

/// The dialog of ``CertificatePrompt``. Cancel is the default action.
public struct CertificatePromptView: View {
    private let prompt: CertificatePrompt
    private let answer: (Bool) -> Void

    public init(prompt: CertificatePrompt, answer: @escaping (Bool) -> Void) {
        self.prompt = prompt
        self.answer = answer
    }

    public var body: some View {
        VStack(spacing: 0) {
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    Label(prompt.title, systemImage: "exclamationmark.shield.fill")
                        .font(.headline)
                    LabeledContent(L10n.string("certificate.server", "Server")) { Text(verbatim: prompt.host) }
                    Text(verbatim: prompt.reason)
                    if let previous = prompt.previousFingerprint {
                        fingerprint(L10n.string("certificate.previous", "Previous fingerprint (SHA-256)"), previous)
                        fingerprint(L10n.string("certificate.new", "New fingerprint (SHA-256)"), prompt.certificate.fingerprint)
                    } else {
                        fingerprint(L10n.string("certificate.fingerprint", "Fingerprint (SHA-256)"), prompt.certificate.fingerprint)
                    }
                    if let date = prompt.certificate.validUntil {
                        LabeledContent(L10n.string("certificate.validUntil", "Valid until")) {
                            Text(date, format: .dateTime.day().month().year())
                        }
                    }
                    Text(verbatim: L10n.string("certificate.compare", "Compare the fingerprint with the one shown on the server. If it differs or you are not sure, cancel: someone could be intercepting the connection."))
                    if prompt.isSignIn {
                        Text(verbatim: L10n.string("certificate.browser", "The browser that opens for signing in checks the certificate itself and shows its own warning."))
                            .foregroundStyle(.secondary)
                    }
                }
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(20)
            }
            Divider()
            HStack {
                Button(L10n.string("certificate.accept", "Trust This Certificate")) { answer(true) }
                    .accessibilityIdentifier("certificate.accept")
                Spacer()
                Button(L10n.string("certificate.cancel", "Cancel"), role: .cancel) { answer(false) }
                    .keyboardShortcut(.defaultAction)
                    .buttonStyle(.borderedProminent)
                    .accessibilityIdentifier("certificate.cancel")
            }
            .padding(16)
        }
        #if os(macOS)
        .frame(width: 460, height: 440)
        .onExitCommand { answer(false) }
        #endif
        .interactiveDismissDisabled()
    }

    private func fingerprint(_ title: String, _ value: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(verbatim: title).font(.caption).foregroundStyle(.secondary)
            Text(verbatim: ServerCertificate.grouped(value))
                .font(.system(.callout, design: .monospaced))
                .textSelection(.enabled)
        }
    }
}

extension View {
    /// Shows the open question of `confirmation` as a sheet.
    public func certificatePrompt(_ confirmation: CertificateConfirmation) -> some View {
        sheet(item: Binding(get: { confirmation.prompt }, set: { if $0 == nil { confirmation.answer(false) } })) { prompt in
            CertificatePromptView(prompt: prompt) { confirmation.answer($0, to: prompt) }
        }
    }
}
