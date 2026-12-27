import SwiftUI
import SyncletKit

/// "Sync Problems": what went wrong with changes made in the Files app and with shared files, newest first.
struct ProblemsView: View {
    let problems: ProblemsModel
    let accountKey: String

    private var entries: [ErrorLogEntry] { problems.entries(accountKey: accountKey) }

    var body: some View {
        List {
            ForEach(entries) { entry in
                HStack(alignment: .firstTextBaseline, spacing: 12) {
                    Image(systemName: entry.isInfo ? "info.circle" : "exclamationmark.triangle.fill")
                        .foregroundStyle(entry.isInfo ? Color.secondary : Color.orange)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(verbatim: entry.fileName)
                        Text(verbatim: entry.localizedMessage)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                        Text(entry.date, format: .relative(presentation: .named))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }
                .padding(.vertical, 2)
                .accessibilityElement(children: .combine)
                .accessibilityIdentifier("problems.row.\(entry.fileName)")
            }
        }
        .listStyle(.plain)
        .overlay {
            if entries.isEmpty {
                ContentUnavailableView("No Problems", systemImage: "checkmark.circle",
                                       description: Text("If a change made in the Files app or a shared file can’t be synced, it appears here."))
            }
        }
        .navigationTitle("Sync Problems")
        .toolbar {
            if !entries.isEmpty {
                ToolbarItem(placement: .primaryAction) {
                    Button("Clear List") { problems.clear(accountKey: accountKey) }
                        .accessibilityIdentifier("problems.clear")
                }
            }
        }
        .refreshable { problems.reload() }
        .onAppear {
            problems.reload()
            problems.markSeen(accountKey: accountKey)
        }
        .onChange(of: entries) { problems.markSeen(accountKey: accountKey) }
    }
}
