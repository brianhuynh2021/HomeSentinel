import Foundation
import CryptoKit

@main struct ArchiveTest {
    static func main() throws {
        let files = FileManager.default
        let dir = files.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? files.removeItem(at: dir) }
        let archive = try GuardArchive(directory: dir, key: SymmetricKey(size: .bits256))
        let now = Date()
        let jpeg = Data("synthetic-frame-1234".utf8)
        for i in 0...20 { try archive.save(jpeg, reason: "person", now: now.addingTimeInterval(Double(i))) }
        let list = try GuardArchive.prune(dir, now: now)
        precondition(list.count == 20)
        let entry = try archive.read(list[0], now: now)
        precondition(entry.jpeg == jpeg && entry.reason == "person")
        let ciphertext = try Data(contentsOf: list[0])
        precondition(ciphertext.range(of: Data("person".utf8)) == nil)
        try ciphertext.write(to: list[1])
        precondition((try? archive.read(list[1])) == nil)
        var changed = ciphertext
        changed[15] ^= 1
        try changed.write(to: list[0])
        precondition((try? archive.read(list[0])) == nil)
        let unrelated = dir.appendingPathComponent("notes.txt")
        try jpeg.write(to: unrelated)
        let remaining = try GuardArchive.prune(dir, now: now.addingTimeInterval(86500))
        precondition(remaining.isEmpty && files.fileExists(atPath: unrelated.path))
        print("Archive OK")
    }
}
