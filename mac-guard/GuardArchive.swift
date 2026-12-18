import CryptoKit
import Foundation
import Security

// Call on one serial queue. Never write a temporary plaintext image.
struct GuardArchive {
    struct Entry: Codable {
        let time: Date
        let reason: String
        let jpeg: Data
    }
    enum Failure: Error { case key, invalid }
    let directory: URL
    let key: SymmetricKey
    private let files = FileManager.default
    static let lifetime: TimeInterval = 86400

    static func open(directory: URL) throws -> GuardArchive {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: "local.homesentinel.guard.photos.v1",
            kSecAttrAccount as String: "photos"
        ]
        var result: CFTypeRef?
        var read = query
        read[kSecReturnData as String] = true
        let status = SecItemCopyMatching(read as CFDictionary, &result)
        let key: SymmetricKey
        if status == errSecItemNotFound {
            key = SymmetricKey(size: .bits256)
            var add = query
            add[kSecValueData as String] = key.withUnsafeBytes { Data($0) }
            add[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
            guard SecItemAdd(add as CFDictionary, nil) == errSecSuccess else { throw Failure.key }
        } else {
            guard status == errSecSuccess, let data = result as? Data, data.count == 32 else { throw Failure.key }
            key = SymmetricKey(data: data)
        }
        return try GuardArchive(directory: directory, key: key)
    }

    init(directory: URL, key: SymmetricKey) throws {
        self.directory = directory
        self.key = key
        try files.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        guard try directory.resourceValues(forKeys: [.isSymbolicLinkKey]).isSymbolicLink != true,
              files.isWritableFile(atPath: directory.path) else { throw Failure.invalid }
    }

    // Only managed files participate. The filename is also authenticated.
    static func prune(_ directory: URL, now: Date = Date()) throws -> [URL] {
        let files = FileManager.default
        guard files.fileExists(atPath: directory.path) else { return [] }
        guard try directory.resourceValues(forKeys: [.isSymbolicLinkKey]).isSymbolicLink != true else { throw Failure.invalid }
        let urls = try files.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)
            .filter { $0.lastPathComponent.range(of: #"^[0-9]{13}-[A-F0-9-]{36}\.hsphoto$"#, options: .regularExpression) != nil }
            .sorted { $0.lastPathComponent > $1.lastPathComponent }
        var kept = [URL]()
        for url in urls {
            let stamp = Double(url.lastPathComponent.prefix(13)) ?? 0
            if now.timeIntervalSince1970 - stamp / 1000 >= lifetime || kept.count >= 20 {
                try files.removeItem(at: url)
            } else { kept.append(url) }
        }
        return kept
    }

    func save(_ jpeg: Data, reason: String, now: Date = Date()) throws {
        guard !jpeg.isEmpty, jpeg.count <= 2_000_000 else { throw Failure.invalid }
        let name = "\(Int64(now.timeIntervalSince1970 * 1000))-\(UUID().uuidString).hsphoto"
        let clear = try JSONEncoder().encode(Entry(time: now, reason: reason, jpeg: jpeg))
        guard let box = try AES.GCM.seal(clear, using: key, authenticating: Data(name.utf8)).combined else { throw Failure.invalid }
        try box.write(to: directory.appendingPathComponent(name), options: .atomic)
        _ = try Self.prune(directory, now: now)
    }

    func read(_ url: URL, now: Date = Date()) throws -> Entry {
        let info = try url.resourceValues(forKeys: [.fileSizeKey, .isRegularFileKey])
        guard info.isRegularFile == true, let size = info.fileSize, size <= 3_000_000 else { throw Failure.invalid }
        let box = try AES.GCM.SealedBox(combined: Data(contentsOf: url))
        let data = try AES.GCM.open(box, using: key, authenticating: Data(url.lastPathComponent.utf8))
        let entry = try JSONDecoder().decode(Entry.self, from: data)
        guard now.timeIntervalSince(entry.time) < Self.lifetime else { throw Failure.invalid }
        return entry
    }
}
