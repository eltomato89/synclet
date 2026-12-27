import CryptoKit
import Foundation

/// The device token of an account, for requests to one origin.
public enum OriginToken: Sendable, Equatable {
    case found(String)
    /// Signed out.
    case notFound
    /// The keychain could not be read: transient.
    case failed(OSStatus)
    /// The account has another address by now, or a sign-in is just being stored: nothing may be
    /// sent to this origin. Whoever asks again with the account's current address gets its token.
    case otherOrigin
}

extension CredentialStore {
    /// The token only if it was issued for `origin`. The account's file names address and token
    /// (``StoredAccount/tokenHash``) together, so app and extensions never see a mix of two sign-ins.
    public func lookupToken(for key: String, origin: URL, in accounts: AccountStore) -> OriginToken {
        // Token first: a sign-in writes the account before the token, so an account read
        // afterwards without a hash (earlier versions) still belongs to this token.
        let lookup = lookupToken(for: key)
        switch lookup {
        case .notFound: return .notFound
        case .failed(let status): return .failed(status)
        case .found(let token):
            guard let account = accounts.account(key: key) else { return .notFound }
            guard UploadRequestBuilder.isSameOrigin(account.serverURL, origin),
                  account.tokenHash == nil || account.tokenHash == StoredAccount.hash(ofToken: token) else { return .otherOrigin }
            return .found(token)
        }
    }

    /// ``lookupToken(for:origin:in:)`` for a request: only a missing token asks for a sign-in,
    /// everything else is transient.
    public func requestToken(for key: String, origin: URL, in accounts: AccountStore) throws -> String {
        switch lookupToken(for: key, origin: origin, in: accounts) {
        case .found(let token): return token
        case .notFound: throw SyncAPIError.unauthorized(message: "no device token")
        case .failed(let status):
            Log.account.error("keychain read failed (\(status, privacy: .public)): retrying later")
            throw SyncAPIError.keychainUnavailable
        case .otherOrigin: throw SyncAPIError.addressChanged
        }
    }
}

extension StoredAccount {
    static func hash(ofToken token: String) -> String {
        SHA256.hash(data: Data(token.utf8)).map { String(format: "%02x", $0) }.joined()
    }
}

extension SyncAPIError {
    /// The keychain could not be read (not "no token"): retry later, never "sign in again".
    static let keychainUnavailable = SyncAPIError.transport(
        .resourceUnavailable, message: "The keychain is not available right now. It will be retried.")
    /// A client of the account's previous address: the next one has the current address.
    static let addressChanged = SyncAPIError.transport(
        .resourceUnavailable, message: "The account's server address has changed. It will be retried.")
}
