import Foundation
import SQLite3

public enum SQLValue: Sendable, Equatable {
    case int(Int64), real(Double), text(String), blob(Data), null
}
extension SQLValue: ExpressibleByIntegerLiteral, ExpressibleByStringLiteral, ExpressibleByNilLiteral {
    public init(integerLiteral v: Int64) { self = .int(v) }
    public init(stringLiteral v: String) { self = .text(v) }
    public init(nilLiteral: ()) { self = .null }
    static func int(_ v: Int) -> SQLValue { .int(Int64(v)) }
    static func date(_ d: Date?) -> SQLValue { d.map { .real($0.timeIntervalSince1970) } ?? .null }
    static func bool(_ b: Bool) -> SQLValue { .int(b ? 1 : 0) }
}

struct Row {
    let stmt: OpaquePointer
    func int(_ i: Int32) -> Int64 { sqlite3_column_int64(stmt, i) }
    func real(_ i: Int32) -> Double { sqlite3_column_double(stmt, i) }
    func text(_ i: Int32) -> String { sqlite3_column_text(stmt, i).map { String(cString: $0) } ?? "" }
    func isNull(_ i: Int32) -> Bool { sqlite3_column_type(stmt, i) == SQLITE_NULL }
    func date(_ i: Int32) -> Date? { isNull(i) ? nil : Date(timeIntervalSince1970: real(i)) }
    func blob(_ i: Int32) -> Data {
        guard let p = sqlite3_column_blob(stmt, i) else { return Data() }
        return Data(bytes: p, count: Int(sqlite3_column_bytes(stmt, i)))
    }
}

/// Envoltorio mínimo de SQLite. No es seguro entre hilos: vive dentro del actor MailStore.
final class SQLiteDB {
    private var db: OpaquePointer?
    private var cache: [String: OpaquePointer] = [:]
    private static let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)

    init(path: String) throws {
        guard sqlite3_open_v2(path, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, nil) == SQLITE_OK else {
            throw MailError.storage("no se pudo abrir la base de datos")
        }
        try exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;")
        // Compara sin mayúsculas ni acentos: «facturacion» encuentra «Facturación».
        sqlite3_create_function(db, "fold", 1, SQLITE_UTF8 | SQLITE_DETERMINISTIC, nil, { ctx, _, args in
            guard let t = sqlite3_value_text(args![0]) else { return sqlite3_result_null(ctx) }
            sqlite3_result_text(ctx, SQLiteDB.fold(String(cString: t)), -1, SQLiteDB.transient)
        }, nil, nil)
    }

    deinit { cache.values.forEach { sqlite3_finalize($0) }; sqlite3_close(db) }

    static func fold(_ s: String) -> String { s.folding(options: [.caseInsensitive, .diacriticInsensitive], locale: nil) }

    private func fail() -> MailError { .storage(String(cString: sqlite3_errmsg(db))) }

    func exec(_ sql: String) throws { guard sqlite3_exec(db, sql, nil, nil, nil) == SQLITE_OK else { throw fail() } }

    private func prepare(_ sql: String, _ args: [SQLValue]) throws -> OpaquePointer {
        let stmt: OpaquePointer
        if let c = cache[sql] { stmt = c; sqlite3_reset(c); sqlite3_clear_bindings(c) } else {
            var s: OpaquePointer?
            guard sqlite3_prepare_v2(db, sql, -1, &s, nil) == SQLITE_OK, let s else { throw fail() }
            if cache.count > 200 { cache.values.forEach { sqlite3_finalize($0) }; cache.removeAll() }
            cache[sql] = s; stmt = s
        }
        for (i, a) in args.enumerated() {
            let n = Int32(i + 1)
            switch a {
            case .int(let v): sqlite3_bind_int64(stmt, n, v)
            case .real(let v): sqlite3_bind_double(stmt, n, v)
            case .text(let v): sqlite3_bind_text(stmt, n, v, -1, Self.transient)
            case .blob(let v): _ = v.withUnsafeBytes { sqlite3_bind_blob(stmt, n, $0.baseAddress, Int32(v.count), Self.transient) }
            case .null: sqlite3_bind_null(stmt, n)
            }
        }
        return stmt
    }

    @discardableResult
    func run(_ sql: String, _ args: [SQLValue] = []) throws -> Int {
        let s = try prepare(sql, args)
        defer { sqlite3_reset(s) }
        while true {
            switch sqlite3_step(s) {
            case SQLITE_ROW: continue
            case SQLITE_DONE: return Int(sqlite3_changes(db))
            default: throw fail()
            }
        }
    }

    func query<T>(_ sql: String, _ args: [SQLValue] = [], _ map: (Row) throws -> T) throws -> [T] {
        let s = try prepare(sql, args)
        defer { sqlite3_reset(s) }
        var out: [T] = []
        while true {
            switch sqlite3_step(s) {
            case SQLITE_ROW: out.append(try map(Row(stmt: s)))
            case SQLITE_DONE: return out
            default: throw fail()
            }
        }
    }

    func scalar(_ sql: String, _ args: [SQLValue] = []) throws -> Int64? {
        try query(sql, args) { $0.isNull(0) ? nil : $0.int(0) }.first ?? nil
    }

    var lastID: Int64 { sqlite3_last_insert_rowid(db) }

    private var depth = 0
    func transaction<T>(_ body: () throws -> T) throws -> T {
        if depth > 0 { return try body() }
        depth += 1; defer { depth -= 1 }
        try exec("BEGIN IMMEDIATE")
        do { let r = try body(); try exec("COMMIT"); return r } catch { try? exec("ROLLBACK"); throw error }
    }
}
