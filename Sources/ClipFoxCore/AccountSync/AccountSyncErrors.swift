// AccountSyncErrors.swift — typed errors of the account-sync protocol (docs/kb/account-sync-protocol.md §15).
//
// Every error carries one stable ASCII code. Descriptions contain the code only: never key material, clip content,
// device names or file paths, so an error can be counted or logged without revealing anything (spec §15: "logged and
// counted, never shown with content").

import Foundation

/// Primitive and envelope layer (spec §15.1, C# `AccountSyncCryptoException`).
public struct AccountSyncCryptoError: Error, Equatable, Hashable, Sendable, CustomStringConvertible, LocalizedError {
    public let code: String
    public init(_ code: String) { self.code = code }
    public var description: String { "AccountSyncCryptoError:" + code }
    public var errorDescription: String? { description }
}

/// Roster, join and wrap layer (spec §15.2, C# `RosterException`).
public struct AccountSyncRosterError: Error, Equatable, Hashable, Sendable, CustomStringConvertible, LocalizedError {
    public let code: String
    public init(_ code: String) { self.code = code }
    public var description: String { "AccountSyncRosterError:" + code }
    public var errorDescription: String? { description }
}

/// Folder relay (spec §15.4, C# `RelayException`).
public struct AccountSyncRelayError: Error, Equatable, Hashable, Sendable, CustomStringConvertible, LocalizedError {
    public let code: String
    public init(_ code: String) { self.code = code }
    public var description: String { "AccountSyncRelayError:" + code }
    public var errorDescription: String? { description }
}

/// Engine / settings level (consent missing, not active, wrong safety code …).
public struct AccountSyncError: Error, Equatable, Hashable, Sendable, CustomStringConvertible, LocalizedError {
    public let code: String
    public init(_ code: String) { self.code = code }
    public var description: String { "AccountSyncError:" + code }
    public var errorDescription: String? { description }

    public static let syncOff = AccountSyncError("SYNC_OFF")
    public static let notActive = AccountSyncError("NOT_ACTIVE")
    public static let possibleTampering = AccountSyncError("POSSIBLE_TAMPERING")
}

/// The stable code of any account-sync error (nil for other errors).
public func accountSyncErrorCode(_ error: Error) -> String? {
    switch error {
    case let e as AccountSyncCryptoError: return e.code
    case let e as AccountSyncRosterError: return e.code
    case let e as AccountSyncRelayError: return e.code
    case let e as AccountSyncError: return e.code
    default: return nil
    }
}
