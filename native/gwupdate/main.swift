// gwupdate: installs signed client updates into the game folder. Called by launcher.sh before the game starts.
// Trust comes from the Ed25519 key passed in by the signed app bundle, never from the channel. latest.json is only a hint.
// Same manifest rules as Launcher/patcher.py. Files come out of the zip only by names the signed manifest lists,
// so a tampered zip cannot write anywhere else. curl does the download (bounded, resumable).
// Exit: 0 up to date or updated, 1 could not update (the folder keeps every file it had).
// Put-back (same journal as gwlauncher/putback.go): before the first change every old file is kept in WORK/undo (a hard link, or
// a copy) and undo.json is written last. A file that cannot be replaced puts all changed files back. A run that was killed or lost
// power is undone by the next start, before it asks the channel, so also without internet.
import CryptoKit
import Foundation

struct Failure: Error { let message: String; init(_ m: String) { message = m } }

let maxManifest = 2_000_000
let maxPayload = 2_000_000_000
let maxStep = 200

func parseArguments() throws -> [String: String] {
    var out: [String: String] = [:]
    var it = CommandLine.arguments.dropFirst().makeIterator()
    while let k = it.next() {
        guard k.hasPrefix("--") else { throw Failure("bad argument \(k)") }
        if k == "--allow-file-urls" { out[k] = "1"; continue }
        guard let v = it.next() else { throw Failure("missing value for \(k)") }
        out[k] = v
    }
    return out
}

func hex(_ d: some Sequence<UInt8>) -> String { d.map { String(format: "%02x", $0) }.joined() }

func fileHash(_ url: URL) throws -> String {
    let h = try FileHandle(forReadingFrom: url); defer { try? h.close() }
    var s = SHA256()
    while let b = try h.read(upToCount: 1 << 20), !b.isEmpty { s.update(data: b) }
    return hex(s.finalize())
}

func safePath(_ name: String) throws {
    let reserved = try NSRegularExpression(pattern: "^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\\.|$)", options: .caseInsensitive)
    let bad = name.isEmpty || name.hasPrefix("/") || name.contains("\\") || name.contains(":") ||
        name.unicodeScalars.contains { $0.value < 32 || "<>\"|?*".unicodeScalars.contains($0) }
    if bad { throw Failure("unsafe path \(name)") }
    for part in name.components(separatedBy: "/") {
        if part.isEmpty || part == "." || part == ".." || part.hasSuffix(" ") || part.hasSuffix(".") ||
            reserved.firstMatch(in: part, range: NSRange(part.startIndex..., in: part)) != nil {
            throw Failure("unsafe path \(name)")
        }
    }
}

struct Entry { let path: String; let size: Int; let sha256: String }
struct Manifest { let version: Int; let base: Int; let channel: String; let files: [Entry]; let deletes: [String]; let before: [String: String?]? }

func parseManifest(_ raw: Data, _ signature: Data, _ key: Curve25519.Signing.PublicKey) throws -> Manifest {
    guard raw.count <= maxManifest else { throw Failure("manifest too large") }
    guard key.isValidSignature(signature, for: raw) else { throw Failure("invalid manifest signature") }
    guard let m = try? JSONSerialization.jsonObject(with: raw) as? [String: Any],
          let schema = m["schema"] as? Int, schema == 1 || schema == 2,
          let version = m["version"] as? Int, version >= 1,
          let base = m["base_version"] as? Int, let channel = m["channel"] as? String,
          let rawFiles = m["files"] as? [[String: Any]] else { throw Failure("invalid manifest") }
    let deletes = (m["delete"] as? [String]) ?? []
    var seen = Set<String>(); var files: [Entry] = []; var total = 0
    for f in rawFiles {
        guard let p = f["path"] as? String, let size = f["size"] as? Int, size >= 0, let sum = f["sha256"] as? String,
              sum.count == 64, sum.allSatisfy({ "0123456789abcdef".contains($0) }) else { throw Failure("invalid file entry") }
        try safePath(p)
        guard seen.insert(p.lowercased()).inserted else { throw Failure("duplicate file \(p)") }
        total += size
        files.append(Entry(path: p, size: size, sha256: sum))
    }
    for d in deletes {
        try safePath(d)
        guard seen.insert(d.lowercased()).inserted else { throw Failure("conflicting delete \(d)") }
    }
    guard total <= maxPayload else { throw Failure("payload too large") }
    var before: [String: String?]? = nil
    if schema == 2 {
        guard let b = m["before"] as? [String: Any], Set(b.keys) == Set(files.map(\.path) + deletes) else { throw Failure("baseline list differs") }
        var parsed: [String: String?] = [:]
        for (k, v) in b {
            if v is NSNull { parsed[k] = .some(nil) } else if let s = v as? String { parsed[k] = .some(s) } else { throw Failure("invalid baseline") }
        }
        before = parsed
    }
    return Manifest(version: version, base: base, channel: channel, files: files, deletes: deletes, before: before)
}

func curl(_ args: [String], allowFile: Bool) -> Int32 {
    let p = Process()
    p.executableURL = URL(fileURLWithPath: "/usr/bin/curl")
    p.arguments = ["-fsSL", "--proto", allowFile ? "=https,file" : "=https", "--proto-redir", "=https", "--connect-timeout", "8"] + args
    p.standardOutput = FileHandle.nullDevice
    p.standardError = FileHandle.nullDevice
    do { try p.run() } catch { return -1 }
    p.waitUntilExit()
    return p.terminationStatus
}

/// nil when the address does not answer or has no such file.
func fetchSmall(_ url: String, allowFile: Bool, tmp: URL) -> Data? {
    let target = tmp.appendingPathComponent(UUID().uuidString)
    defer { try? FileManager.default.removeItem(at: target) }
    guard curl(["--max-time", "30", "--max-filesize", String(maxManifest), "-o", target.path, url], allowFile: allowFile) == 0 else { return nil }
    return try? Data(contentsOf: target)
}

// Central directory reader. Only stored and deflated entries, no zip64: releases stay under 2 GB and Python writes these.
struct ZipReader {
    let data: Data
    var entries: [String: (method: Int, compressed: Int, size: Int, offset: Int)] = [:]
    func u16(_ o: Int) -> Int { Int(data[o]) | Int(data[o + 1]) << 8 }
    func u32(_ o: Int) -> Int { u16(o) | u16(o + 2) << 16 }

    init(_ url: URL) throws {
        data = try Data(contentsOf: url, options: .alwaysMapped)
        var end = data.count - 22
        let floor = max(0, data.count - 22 - 65535)
        while end >= floor && !(data[end] == 0x50 && data[end + 1] == 0x4b && data[end + 2] == 5 && data[end + 3] == 6) { end -= 1 }
        guard end >= floor else { throw Failure("payload is not a zip") }
        let count = u16(end + 10); var at = u32(end + 16)
        for _ in 0..<count {
            guard at + 46 <= data.count, u32(at) == 0x02014b50 else { throw Failure("damaged zip directory") }
            let nameLength = u16(at + 28), extra = u16(at + 30), comment = u16(at + 32)
            guard at + 46 + nameLength <= data.count else { throw Failure("damaged zip directory") }
            let name = String(decoding: data[(at + 46)..<(at + 46 + nameLength)], as: UTF8.self)
            entries[name] = (u16(at + 10), u32(at + 20), u32(at + 24), u32(at + 42))
            at += 46 + nameLength + extra + comment
        }
    }

    func read(_ entry: Entry) throws -> Data {
        guard let e = entries[entry.path], e.size == entry.size else { throw Failure("zip differs from manifest: \(entry.path)") }
        guard e.offset + 30 <= data.count, u32(e.offset) == 0x04034b50 else { throw Failure("damaged zip entry") }
        let start = e.offset + 30 + u16(e.offset + 26) + u16(e.offset + 28)
        guard start + e.compressed <= data.count else { throw Failure("damaged zip entry") }
        let body = Data(data[start..<(start + e.compressed)])
        switch e.method {
        case 0: return body
        case 8:
            if e.size == 0 { return Data() }
            return try (body as NSData).decompressed(using: .zlib) as Data
        default: throw Failure("unsupported zip method")
        }
    }
}

func isPlainFile(_ url: URL) -> Bool {
    (try? FileManager.default.attributesOfItem(atPath: url.path)[.type] as? FileAttributeType) == .typeRegular
}

/// A path inside the client must not pass through a symlink.
func noLinks(_ client: URL, _ path: String) throws {
    var at = client
    for part in path.components(separatedBy: "/") {
        at.appendPathComponent(part)
        if (try? FileManager.default.attributesOfItem(atPath: at.path)[.type] as? FileAttributeType) == .typeSymbolicLink {
            throw Failure("symlink in client: \(path)")
        }
    }
}

// A file already at its target passes, which is what lets a run finish one that was interrupted.
func checkBaseline(_ m: Manifest, client: URL) throws {
    let targets = Dictionary(uniqueKeysWithValues: m.files.map { ($0.path, $0.sha256) })
    for path in m.files.map(\.path) + m.deletes {
        try noLinks(client, path)
        let url = client.appendingPathComponent(path)
        let exists = FileManager.default.fileExists(atPath: url.path)
        if exists && !isPlainFile(url) { throw Failure("not a file: \(path)") }
        if let t = targets[path], exists, try fileHash(url) == t { continue }
        if !targets.keys.contains(path) && !exists { continue }
        guard let before = m.before, let expected = before[path] else { continue }
        if let expected {
            guard exists, try fileHash(url) == expected else { throw Failure("local file differs from this update's base: \(path)") }
        } else if exists {
            throw Failure("update expected no file at: \(path)")
        }
    }
}

nonisolated(unsafe) var stopAsked: sig_atomic_t = 0

struct Undo {
    let client: URL, dir: URL, version: Int, files: [(path: String, had: Bool)]
    var note: URL { dir.appendingPathComponent("undo.json") }
    func kept(_ i: Int) -> URL { dir.appendingPathComponent(String(i)) }

    init(client: URL, work: URL, version: Int, paths: [String]) throws {
        let fm = FileManager.default, d = work.appendingPathComponent("undo")
        if fm.fileExists(atPath: d.path) { try fm.removeItem(at: d) }
        try fm.createDirectory(at: d, withIntermediateDirectories: true)
        var list: [(path: String, had: Bool)] = []
        for (i, p) in paths.enumerated() {
            let target = client.appendingPathComponent(p), had = isPlainFile(target)
            let to = d.appendingPathComponent(String(i))
            if had && link(target.path, to.path) != 0 {
                try fm.copyItem(at: target, to: to)
                chflags(to.path, 0)  // a locked file's copy is locked too and could not be removed
            }
            list.append((p, had))
        }
        self.client = client; dir = d; self.version = version; files = list
        let object: [String: Any] = ["client": client.path, "version": version, "files": list.map { ["path": $0.path, "had": $0.had] as [String: Any] }]
        try JSONSerialization.data(withJSONObject: object).write(to: note, options: .atomic)
    }

    /// nil: no stopped update of this client is noted.
    init?(client: URL, work: URL) throws {
        dir = work.appendingPathComponent("undo"); self.client = client
        guard let raw = try? Data(contentsOf: dir.appendingPathComponent("undo.json")),
              let o = try? JSONSerialization.jsonObject(with: raw) as? [String: Any], o["client"] as? String == client.path,
              let v = o["version"] as? Int, let list = o["files"] as? [[String: Any]] else { return nil }
        version = v
        files = list.compactMap { f in (f["path"] as? String).map { ($0, f["had"] as? Bool ?? true) } }
        for f in files { try safePath(f.path); try noLinks(client, f.path) }
    }

    /// Last changed first, so the lists go back before the pictures they name disappear. False: some files could not go back.
    func putBack() -> Bool {
        var whole = true
        for (i, f) in files.enumerated().reversed() {
            let target = client.appendingPathComponent(f.path)
            if !f.had {
                if unlink(target.path) != 0 && errno != ENOENT { whole = false }
                continue
            }
            var old = stat(), now = stat()
            guard stat(kept(i).path, &old) == 0 else { continue }  // already put back by an earlier try
            if stat(target.path, &now) == 0 && old.st_dev == now.st_dev && old.st_ino == now.st_ino { continue }  // never replaced
            if old.st_size == now.st_size, let a = try? fileHash(kept(i)), let b = try? fileHash(target), a == b { continue }  // held, kept as a copy
            do { try moveFile(kept(i), target) } catch { whole = false }
        }
        if whole { forget() }
        return whole
    }

    /// The note goes first: without it the kept files mean nothing.
    func forget() {
        if unlink(note.path) == 0 || errno == ENOENT { try? FileManager.default.removeItem(at: dir) }
    }
}

/// Renames, also over an existing file; on another volume it copies beside the target first.
func moveFile(_ from: URL, _ target: URL) throws {
    if rename(from.path, target.path) == 0 { return }
    let fm = FileManager.default
    let near = target.deletingLastPathComponent().appendingPathComponent(".gwupdate-\(UUID().uuidString)")
    do { try fm.copyItem(at: from, to: near) } catch { try? fm.removeItem(at: near); throw error }
    guard rename(near.path, target.path) == 0 else { try? fm.removeItem(at: near); throw Failure("could not replace \(target.lastPathComponent)") }
    try? fm.removeItem(at: from)
}

func install(_ m: Manifest, payload: URL, client: URL, work: URL) throws {
    let fm = FileManager.default
    try checkBaseline(m, client: client)
    let zip = try ZipReader(payload)
    let stage = work.appendingPathComponent("stage-\(m.version)")
    try? fm.removeItem(at: stage)
    try fm.createDirectory(at: stage, withIntermediateDirectories: true)
    defer { try? fm.removeItem(at: stage) }
    guard try fm.attributesOfFileSystem(forPath: work.path)[.systemFreeSize] as? Int ?? .max > m.files.reduce(64 << 20, { $0 + $1.size }) else {
        throw Failure("not enough disk space")
    }
    // Everything is unpacked and checked before the first file changes.
    var staged: [(Entry, URL)] = []
    for (i, entry) in m.files.enumerated() {
        let body = try zip.read(entry)
        guard hex(SHA256.hash(data: body)) == entry.sha256 else { throw Failure("checksum mismatch: \(entry.path)") }
        let url = stage.appendingPathComponent(String(i))
        try body.write(to: url)
        staged.append((entry, url))
    }
    let undo = try Undo(client: client, work: work, version: m.version, paths: m.files.map(\.path) + m.deletes)
    // GodsWar Native stops this helper after a minute. In the second in which the files change places the request is noted,
    // and obeyed as soon as the client is whole again.
    signal(SIGTERM) { _ in stopAsked = 1 }
    defer { signal(SIGTERM, SIG_DFL); if stopAsked != 0 { print("stopped on request, the client is whole"); exit(1) } }
    var at = ""
    do {
        for (entry, url) in staged {
            at = entry.path
            let target = client.appendingPathComponent(entry.path)
            try fm.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
            try moveFile(url, target)
        }
        for d in m.deletes {
            at = d
            let target = client.appendingPathComponent(d)
            if fm.fileExists(atPath: target.path) { try fm.removeItem(at: target) }
        }
        at = ".client-release"
        try writeAtomic("\(m.version)\n", client.appendingPathComponent(".client-release"))
    } catch {
        throw Failure("could not replace \(at); " + (undo.putBack() ? "the older files are back" : "some files are new and some old, the next start mends it"))
    }
    undo.forget()
}

func installedVersion(_ url: URL) -> Int {
    guard let t = try? String(contentsOf: url, encoding: .utf8), let v = Int(t.trimmingCharacters(in: .whitespacesAndNewlines)), v >= 1 else { return 1 }
    return v
}

func writeAtomic(_ text: String, _ url: URL) throws { try text.write(to: url, atomically: true, encoding: .utf8) }

func run() throws {
    let a = try parseArguments()
    guard let clientPath = a["--client"], let workPath = a["--work"], let channelURL = a["--channel-url"], let keyText = a["--public-key"],
          let keyData = Data(base64Encoded: keyText) else { throw Failure("usage: gwupdate --client DIR --work DIR --channel-url URL --public-key BASE64") }
    let channel = a["--channel"] ?? "stable"
    let allowFile = a["--allow-file-urls"] != nil
    let key = try Curve25519.Signing.PublicKey(rawRepresentation: keyData)
    let client = URL(fileURLWithPath: clientPath), work = URL(fileURLWithPath: workPath)
    let fm = FileManager.default
    try fm.createDirectory(at: work, withIntermediateDirectories: true)
    let marker = client.appendingPathComponent(".client-release")
    if let undo = try Undo(client: client, work: work) {
        if installedVersion(marker) == undo.version { undo.forget() } else {
            guard undo.putBack() else { throw Failure("an update was stopped half way and a file is in use") }
            print("an update was stopped half way; the older files are back")
        }
    }
    var current = installedVersion(marker)
    let base = channelURL.hasSuffix("/") ? channelURL : channelURL + "/"

    guard let hint = fetchSmall(base + "latest.json", allowFile: allowFile, tmp: work),
          let object = try? JSONSerialization.jsonObject(with: hint) as? [String: Any], let latest = object["version"] as? Int else {
        print("no update information; playing with release \(current)")
        return
    }
    if latest <= current { print("up to date at release \(current)"); return }
    if latest - current > maxStep { throw Failure("channel claims an implausible release \(latest)") }

    var candidate = current + 1
    while candidate <= latest {
        let folder = base + "\(candidate)/"
        guard let raw = fetchSmall(folder + "manifest.json", allowFile: allowFile, tmp: work) else { candidate += 1; continue }
        guard let signature = fetchSmall(folder + "manifest.sig", allowFile: allowFile, tmp: work) else { throw Failure("release \(candidate) has no signature") }
        let m = try parseManifest(raw, signature, key)
        guard m.channel == channel else { throw Failure("wrong update channel") }
        guard m.version == candidate else { throw Failure("manifest version differs from its folder") }
        guard m.base == current else { candidate += 1; continue }
        try checkBaseline(m, client: client)
        let total = m.files.reduce(0) { $0 + $1.size }
        let payload = work.appendingPathComponent("payload-\(m.version).zip")
        let limit: Int = total + total / 8 + 1_048_576 + m.files.count * 1024
        let arguments: [String] = ["--retry", "3", "--max-time", "3600", "--max-filesize", String(limit), "-C", "-", "-o", payload.path, folder + "payload.zip"]
        guard curl(arguments, allowFile: allowFile) == 0 else {
            throw Failure("download failed for release \(m.version); it resumes next time")
        }
        do {
            try install(m, payload: payload, client: client, work: work)
        } catch let f as Failure where f.message.hasPrefix("checksum") || f.message.contains("zip") {
            try? fm.removeItem(at: payload)
            throw f
        }
        try? fm.removeItem(at: payload)
        print("installed release \(m.version)")
        current = m.version
        candidate = current + 1
    }
    print("at release \(current)")
}

do { try run() } catch let f as Failure {
    print("update not installed: \(f.message)")
    exit(1)
} catch {
    print("update not installed: \(error)")
    exit(1)
}
