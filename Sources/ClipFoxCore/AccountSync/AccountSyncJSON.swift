// AccountSyncJSON.swift — strict JSON reader and canonical JSON writer for signed protocol objects (spec §4.3).
//
// Reader: RFC 8259 grammar on raw UTF-8 bytes with a nesting limit (8 for roster / join / wrap / recovery box, 16 for item
// bodies). It is stricter than the C# reader where spec §4.3 says new readers SHOULD be: duplicate keys are rejected
// (OPEN_ISSUES X1-01), and so are invalid UTF-8, lone surrogate escapes, raw control characters and a BOM. It is never more
// lenient: unknown fields are ignored (as in C#), property names are case-sensitive, integers must be plain integers
// ("1", not "1.0" / "1e0" / "\"1\""), byte[] values must be padded standard base64.
// Signed bytes are never re-serialised for verification; the writer only produces new objects.
//
// Writer: no whitespace, fields in the caller's (declaration) order, nulls omitted, strings escaped like .NET
// System.Text.Json with JavaScriptEncoder.UnsafeRelaxedJsonEscaping (observed with dotnet 10, see the CF-SM1 evidence
// dotnet_json_escaping_probe.txt): `"` and `\` escaped, short escapes \b \f \n \r \t, other C0/DEL/C1 controls,
// U+00A0, U+2028/2029, U+FEFF, private-use, unassigned and non-BMP characters as \uXXXX (uppercase hex, surrogate pairs);
// everything else raw UTF-8.

import Foundation

indirect enum ASJSON {
    case null
    case bool(Bool)
    case number(String)            // raw literal, grammar-checked
    case string(String)
    case array([ASJSON])
    case object([String: ASJSON])  // duplicate keys are rejected while parsing
}

struct ASJSONParser {
    private let b: [UInt8]
    private var i = 0
    private let maxDepth: Int
    private var depth = 0

    private init(_ bytes: [UInt8], maxDepth: Int) { self.b = bytes; self.maxDepth = maxDepth }

    /// Parses one complete JSON document. nil for any syntax error, depth overflow, duplicate key or trailing data.
    static func parse(_ bytes: [UInt8], maxDepth: Int) -> ASJSON? {
        var p = ASJSONParser(bytes, maxDepth: maxDepth)
        p.skipWhitespace()
        guard let v = p.parseValue() else { return nil }
        p.skipWhitespace()
        return p.i == p.b.count ? v : nil
    }

    /// Parses a document whose top level must be an object.
    static func parseObject(_ bytes: [UInt8], maxDepth: Int) -> [String: ASJSON]? {
        guard case .object(let o)? = parse(bytes, maxDepth: maxDepth) else { return nil }
        return o
    }

    private mutating func skipWhitespace() {
        while i < b.count, b[i] == 0x20 || b[i] == 0x09 || b[i] == 0x0A || b[i] == 0x0D { i += 1 }
    }

    private mutating func literal(_ word: String) -> Bool {
        let w = Array(word.utf8)
        guard i + w.count <= b.count, Array(b[i..<(i + w.count)]) == w else { return false }
        i += w.count
        return true
    }

    private mutating func parseValue() -> ASJSON? {
        guard i < b.count else { return nil }
        switch b[i] {
        case 0x7B: return parseObjectValue()
        case 0x5B: return parseArray()
        case 0x22: return parseString().map { .string($0) }
        case 0x74: return literal("true") ? .bool(true) : nil
        case 0x66: return literal("false") ? .bool(false) : nil
        case 0x6E: return literal("null") ? .null : nil
        default: return parseNumber()
        }
    }

    private mutating func enter() -> Bool {
        guard depth < maxDepth else { return false }
        depth += 1
        return true
    }

    private mutating func parseObjectValue() -> ASJSON? {
        guard enter() else { return nil }
        defer { depth -= 1 }
        i += 1
        var members: [String: ASJSON] = [:]
        skipWhitespace()
        if i < b.count, b[i] == 0x7D { i += 1; return .object(members) }
        while true {
            skipWhitespace()
            guard i < b.count, b[i] == 0x22, let key = parseString() else { return nil }
            skipWhitespace()
            guard i < b.count, b[i] == 0x3A else { return nil }
            i += 1
            skipWhitespace()
            guard let v = parseValue() else { return nil }
            guard members[key] == nil else { return nil }        // duplicate key: rejected (stricter than C#)
            members[key] = v
            skipWhitespace()
            guard i < b.count else { return nil }
            if b[i] == 0x2C { i += 1; continue }
            if b[i] == 0x7D { i += 1; return .object(members) }
            return nil
        }
    }

    private mutating func parseArray() -> ASJSON? {
        guard enter() else { return nil }
        defer { depth -= 1 }
        i += 1
        var items: [ASJSON] = []
        skipWhitespace()
        if i < b.count, b[i] == 0x5D { i += 1; return .array(items) }
        while true {
            skipWhitespace()
            guard let v = parseValue() else { return nil }
            items.append(v)
            skipWhitespace()
            guard i < b.count else { return nil }
            if b[i] == 0x2C { i += 1; continue }
            if b[i] == 0x5D { i += 1; return .array(items) }
            return nil
        }
    }

    private mutating func hex4() -> UInt32? {
        guard i + 4 <= b.count else { return nil }
        var v: UInt32 = 0
        for k in 0..<4 {
            let c = b[i + k]
            let n: UInt32
            switch c {
            case 48...57: n = UInt32(c - 48)
            case 97...102: n = UInt32(c - 87)
            case 65...70: n = UInt32(c - 55)
            default: return nil
            }
            v = v << 4 | n
        }
        i += 4
        return v
    }

    private static func appendUTF8(_ v: UInt32, to out: inout [UInt8]) -> Bool {
        guard let s = Unicode.Scalar(v) else { return false }
        out.append(contentsOf: Array(String(Character(s)).utf8))
        return true
    }

    private mutating func parseString() -> String? {
        i += 1                                            // opening quote
        var out = [UInt8]()
        while i < b.count {
            let c = b[i]
            if c == 0x22 { i += 1; return String(bytes: out, encoding: .utf8) }   // nil for invalid UTF-8
            if c < 0x20 { return nil }                    // raw control character
            if c != 0x5C { out.append(c); i += 1; continue }
            i += 1
            guard i < b.count else { return nil }
            let e = b[i]
            i += 1
            switch e {
            case 0x22: out.append(0x22)
            case 0x5C: out.append(0x5C)
            case 0x2F: out.append(0x2F)
            case 0x62: out.append(0x08)
            case 0x66: out.append(0x0C)
            case 0x6E: out.append(0x0A)
            case 0x72: out.append(0x0D)
            case 0x74: out.append(0x09)
            case 0x75:
                guard let u = hex4() else { return nil }
                if u >= 0xD800 && u <= 0xDBFF {             // high surrogate: a low surrogate escape must follow
                    guard i + 2 <= b.count, b[i] == 0x5C, b[i + 1] == 0x75 else { return nil }
                    i += 2
                    guard let lo = hex4(), lo >= 0xDC00 && lo <= 0xDFFF else { return nil }
                    let cp = 0x10000 + ((u - 0xD800) << 10) + (lo - 0xDC00)
                    guard Self.appendUTF8(cp, to: &out) else { return nil }
                } else if u >= 0xDC00 && u <= 0xDFFF {
                    return nil                            // lone low surrogate
                } else {
                    guard Self.appendUTF8(u, to: &out) else { return nil }
                }
            default: return nil
            }
        }
        return nil
    }

    private mutating func parseNumber() -> ASJSON? {
        let start = i
        if i < b.count, b[i] == 0x2D { i += 1 }
        guard i < b.count else { return nil }
        if b[i] == 0x30 {
            i += 1
        } else if b[i] >= 0x31 && b[i] <= 0x39 {
            while i < b.count, b[i] >= 0x30 && b[i] <= 0x39 { i += 1 }
        } else {
            return nil
        }
        if i < b.count, b[i] == 0x2E {
            i += 1
            let s = i
            while i < b.count, b[i] >= 0x30 && b[i] <= 0x39 { i += 1 }
            guard i > s else { return nil }
        }
        if i < b.count, b[i] == 0x65 || b[i] == 0x45 {
            i += 1
            if i < b.count, b[i] == 0x2B || b[i] == 0x2D { i += 1 }
            let s = i
            while i < b.count, b[i] >= 0x30 && b[i] <= 0x39 { i += 1 }
            guard i > s else { return nil }
        }
        return .number(String(decoding: b[start..<i], as: UTF8.self))
    }
}

/// Typed, error-mapped access to the members of one parsed object. Absent members return nil (the C# default value is
/// applied by the caller); a member of the wrong JSON type throws `bad`. JSON null is "absent" for strings, byte arrays,
/// objects and arrays (reference types in C#) and a type error for numbers and booleans (value types in C#).
struct ASFields {
    let members: [String: ASJSON]
    let bad: Error

    init(_ members: [String: ASJSON], bad: Error) { self.members = members; self.bad = bad }

    func has(_ k: String) -> Bool {
        if let v = members[k], case .null = v { return false }
        return members[k] != nil
    }

    func string(_ k: String) throws -> String? {
        guard let v = members[k] else { return nil }
        switch v {
        case .null: return nil
        case .string(let s): return s
        default: throw bad
        }
    }

    private func integerLiteral(_ k: String) throws -> Int64? {
        guard let v = members[k] else { return nil }
        guard case .number(let raw) = v, !raw.contains("."), !raw.contains("e"), !raw.contains("E"),
              let n = Int64(raw) else { throw bad }
        return n
    }

    func int64(_ k: String) throws -> Int64? { try integerLiteral(k) }

    func int32(_ k: String) throws -> Int32? {
        guard let n = try integerLiteral(k) else { return nil }
        guard n >= Int64(Int32.min), n <= Int64(Int32.max) else { throw bad }
        return Int32(n)
    }

    func uint32(_ k: String) throws -> UInt32? {
        guard let n = try integerLiteral(k) else { return nil }
        guard n >= 0, n <= Int64(UInt32.max) else { throw bad }
        return UInt32(n)
    }

    func double(_ k: String) throws -> Double? {
        guard let v = members[k] else { return nil }
        guard case .number(let raw) = v, let d = Double(raw), d.isFinite else { throw bad }
        return d
    }

    func bool(_ k: String) throws -> Bool? {
        guard let v = members[k] else { return nil }
        guard case .bool(let x) = v else { throw bad }
        return x
    }

    func bytes(_ k: String) throws -> [UInt8]? {
        guard let s = try string(k) else { return nil }
        guard let d = ASBytes.fromBase64Strict(s) else { throw bad }
        return d
    }

    func object(_ k: String) throws -> ASFields? {
        guard let v = members[k] else { return nil }
        switch v {
        case .null: return nil
        case .object(let o): return ASFields(o, bad: bad)
        default: throw bad
        }
    }

    func array(_ k: String) throws -> [ASJSON]? {
        guard let v = members[k] else { return nil }
        switch v {
        case .null: return nil
        case .array(let a): return a
        default: throw bad
        }
    }
}

/// One value for the canonical writer.
enum ASOut {
    case str(String)
    case int(Int64)
    case bool(Bool)
    case b64([UInt8])
    case dbl(Double)
    case raw([UInt8])          // an already canonical JSON value (nested object / array)

    static func s(_ v: String?) -> ASOut? { v.map { ASOut.str($0) } }
    static func b(_ v: [UInt8]?) -> ASOut? { v.map { ASOut.b64($0) } }
}

enum ASJSONWriter {
    /// Canonical object: fields in the given order, nil values omitted, no whitespace.
    static func object(_ fields: [(String, ASOut?)]) -> [UInt8] {
        var o: [UInt8] = [0x7B]
        var first = true
        for (k, v) in fields {
            guard let v else { continue }
            if !first { o.append(0x2C) }
            first = false
            appendString(k, &o)
            o.append(0x3A)
            appendValue(v, &o)
        }
        o.append(0x7D)
        return o
    }

    static func array(_ items: [[UInt8]]) -> [UInt8] {
        var o: [UInt8] = [0x5B]
        for (n, item) in items.enumerated() {
            if n > 0 { o.append(0x2C) }
            o.append(contentsOf: item)
        }
        o.append(0x5D)
        return o
    }

    static func appendValue(_ v: ASOut, _ o: inout [UInt8]) {
        switch v {
        case .str(let s): appendString(s, &o)
        case .int(let n): o.append(contentsOf: Array(String(n).utf8))
        case .bool(let x): o.append(contentsOf: Array((x ? "true" : "false").utf8))
        case .b64(let d): appendString(ASBytes.base64(d), &o)
        case .dbl(let d): o.append(contentsOf: Array(formatDouble(d).utf8))
        case .raw(let r): o.append(contentsOf: r)
        }
    }

    /// Integral values in the plain range as integers ("1765108800"), others in Swift's shortest round-trip form
    /// ("1765108800.25"). Doubles appear only inside encrypted item bodies and are not byte-canonical (spec §4.3, X1-06).
    static func formatDouble(_ d: Double) -> String {
        guard d.isFinite else { return "0" }
        if d == d.rounded(), abs(d) < 1e15 { return String(Int64(d)) }
        return "\(d)"
    }

    private static let upperHex: [UInt8] = Array("0123456789ABCDEF".utf8)

    private static func appendU16Escape(_ v: UInt32, _ o: inout [UInt8]) {
        o.append(0x5C); o.append(0x75)
        o.append(upperHex[Int((v >> 12) & 15)]); o.append(upperHex[Int((v >> 8) & 15)])
        o.append(upperHex[Int((v >> 4) & 15)]); o.append(upperHex[Int(v & 15)])
    }

    static func needsEscape(_ u: Unicode.Scalar) -> Bool {
        let v = u.value
        if v < 0x20 || (v >= 0x7F && v <= 0xA0) { return true }
        if v > 0xFFFF { return true }
        if v == 0x2028 || v == 0x2029 || v == 0xFEFF || v == 0xFFFE || v == 0xFFFF { return true }
        if v >= 0xE000 && v <= 0xF8FF { return true }
        switch u.properties.generalCategory {
        case .unassigned, .surrogate, .privateUse, .lineSeparator, .paragraphSeparator: return true
        default: return false
        }
    }

    static func appendString(_ s: String, _ o: inout [UInt8]) {
        o.append(0x22)
        for u in s.unicodeScalars {
            switch u.value {
            case 0x22: o.append(0x5C); o.append(0x22)
            case 0x5C: o.append(0x5C); o.append(0x5C)
            case 0x0A: o.append(0x5C); o.append(0x6E)
            case 0x0D: o.append(0x5C); o.append(0x72)
            case 0x09: o.append(0x5C); o.append(0x74)
            case 0x08: o.append(0x5C); o.append(0x62)
            case 0x0C: o.append(0x5C); o.append(0x66)
            default:
                if needsEscape(u) {
                    if u.value > 0xFFFF {
                        let x = u.value - 0x10000
                        appendU16Escape(0xD800 + (x >> 10), &o)
                        appendU16Escape(0xDC00 + (x & 0x3FF), &o)
                    } else {
                        appendU16Escape(u.value, &o)
                    }
                } else {
                    o.append(contentsOf: Array(String(Character(u)).utf8))
                }
            }
        }
        o.append(0x22)
    }
}
