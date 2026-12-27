package tech.jensk.synclet.core.auth

import tech.jensk.synclet.core.tls.ServerCertificate

sealed class LoginError(message: String) : Exception(message) {
    object InvalidAddress : LoginError("invalid server address")
    object InsecureAddress : LoginError("http is not allowed")
    class NotSynclet(val host: String) : LoginError("no Synclet server at $host")
    class Unreachable(val host: String) : LoginError("$host cannot be reached")
    /** Neither trusted by the system nor accepted by the user: ask. */
    class UntrustedCertificate(val certificate: ServerCertificate) : LoginError("certificate of ${certificate.host} is not trusted")
    /** The server at [host] names an account that is signed in at another address ([account]: its title). */
    class AccountAtOtherAddress(val host: String, val account: String) : LoginError("$account is signed in at another address than $host")
    object StateMismatch : LoginError("state mismatch")
    class Denied(val reason: String) : LoginError("sign-in refused: $reason")
    object MissingCode : LoginError("redirect without code")
    object Expired : LoginError("sign-in expired")
}
