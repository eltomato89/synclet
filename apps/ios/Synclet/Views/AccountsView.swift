import SwiftUI
import SyncletKit

/// The accounts: status, "Sign In Again" and "Sign Out" (with confirmation), "Add Account".
struct AccountsView: View {
    let accounts: AccountsModel
    @Environment(\.dismiss) private var dismiss
    /// Login sheet: `nil` prefill for a new account.
    @State private var login: LoginTarget?
    @State private var signOutCandidate: AccountEntry?
    @State private var signingOut: Set<String> = []
    /// A sign-out that failed (the account is still there).
    @State private var failure: SignOutFailure?

    private struct SignOutFailure {
        let entry: AccountEntry
        let message: String
    }

    private struct LoginTarget: Identifiable {
        let id = UUID()
        let prefill: StoredAccount?
    }

    var body: some View {
        NavigationStack {
            List {
                if let saved = accounts.savedChanges {
                    Section { SavedChangesView(url: saved) { accounts.savedChanges = nil } }
                }
                Section {
                    ForEach(accounts.entries) { entry in
                        row(entry)
                    }
                }
                Section {
                    Button("Add Account", systemImage: "plus") { login = LoginTarget(prefill: nil) }
                        .accessibilityIdentifier("accounts.add")
                }
            }
            .navigationTitle("Accounts")
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { dismiss() }
                }
            }
            .sheet(item: $login) { target in
                LoginView(model: LoginModel(accounts: accounts, prefill: target.prefill))
            }
            .certificatePrompt(accounts.certificateConfirmation)
            .alert("Certificate not accepted", isPresented: showsCertificateError, presenting: accounts.certificateError) { _ in
                Button("OK") {}
            } message: { Text(verbatim: $0) }
            .confirmationDialog(signOutTitle, isPresented: showsSignOut, titleVisibility: .visible,
                                presenting: signOutCandidate) { entry in
                Button("Sign Out", role: .destructive) { signOut(entry) }
                    .accessibilityIdentifier("accounts.confirmSignOut")
                Button("Cancel", role: .cancel) {}
            } message: { _ in
                Text("Your files stay on the server. The copies on this device are removed. Changes that have not been uploaded are saved in the Files app under “On My iPhone” or “On My iPad” → “Synclet”.")
            }
            .alert("Sign-out failed", isPresented: showsFailure, presenting: failure) { failure in
                Button("Discard Changes and Sign Out", role: .destructive) { signOut(failure.entry, discardingChanges: true) }
                Button("Cancel", role: .cancel) {}
            } message: { failure in
                Text("\(failure.message) You can try again later. If you discard the changes, everything that has not been uploaded is lost.")
            }
        }
    }

    private func row(_ entry: AccountEntry) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            AccountRow(entry: entry)
            if case .certificateRefused = entry.status {
                Button("Check Certificate…") { Task { await accounts.checkCertificate(key: entry.id) } }
                    .buttonStyle(.borderedProminent)
                    .accessibilityIdentifier("accounts.certificate.\(entry.account.username)")
            }
            HStack {
                Button("Sign In Again") {
                    login = LoginTarget(prefill: entry.account)
                }
                .buttonStyle(.bordered)
                .tint(entry.status == .signInRequired ? .orange : nil)
                .accessibilityIdentifier("accounts.signIn.\(entry.account.username)")
                Spacer()
                if signingOut.contains(entry.id) {
                    ProgressView()
                } else {
                    Button("Sign Out", role: .destructive) { signOutCandidate = entry }
                        .buttonStyle(.bordered)
                        .accessibilityIdentifier("accounts.signOut.\(entry.account.username)")
                }
            }
        }
        .padding(.vertical, 4)
    }

    private var signOutTitle: Text {
        Text("Sign out \(signOutCandidate?.title ?? "")?")
    }

    private var showsSignOut: Binding<Bool> {
        Binding(get: { signOutCandidate != nil }, set: { if !$0 { signOutCandidate = nil } })
    }

    private var showsCertificateError: Binding<Bool> {
        Binding(get: { accounts.certificateError != nil }, set: { if !$0 { accounts.certificateError = nil } })
    }

    private var showsFailure: Binding<Bool> {
        Binding(get: { failure != nil }, set: { if !$0 { failure = nil } })
    }

    private func signOut(_ entry: AccountEntry, discardingChanges: Bool = false) {
        signingOut.insert(entry.id)
        Task {
            do {
                try await accounts.signOut(key: entry.id, discardingChanges: discardingChanges)
            } catch {
                failure = SignOutFailure(entry: entry, message: error.localizedDescription)
            }
            signingOut.remove(entry.id)
        }
    }
}

/// Tells where the changes of a signed-out account were saved and offers to share them.
struct SavedChangesView: View {
    let url: URL
    let dismiss: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Label("Changes that had not been uploaded were saved", systemImage: "folder.badge.checkmark")
            Text("Files app → “On My iPhone” or “On My iPad” → “Synclet” → “\(url.lastPathComponent)”")
                .font(.caption)
                .foregroundStyle(.secondary)
            HStack {
                ShareLink(item: url)
                Spacer()
                Button("Done", action: dismiss)
            }
            .buttonStyle(.bordered)
        }
        .padding(.vertical, 4)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("accounts.savedChanges")
    }
}
