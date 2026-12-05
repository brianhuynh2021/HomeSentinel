import Darwin
import Foundation
import Security

struct GuardMailConfig: Codable, Equatable {
    let sender: String
    let recipients: [String]

    static func emailIsValid(_ value: String) -> Bool {
        guard value.count <= 254, !value.isEmpty else { return false }
        return value.range(of: #"^[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}$"#, options: [.regularExpression, .caseInsensitive]) != nil
    }

    static func make(sender rawSender: String, recipients rawRecipients: String) throws -> GuardMailConfig {
        let sender = rawSender.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard emailIsValid(sender) else { throw GuardMailError("Gmail gửi không hợp lệ.") }
        var recipients: [String] = []
        for value in rawRecipients.components(separatedBy: CharacterSet(charactersIn: ",;\n")) {
            let email = value.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if email.isEmpty { continue }
            guard emailIsValid(email) else { throw GuardMailError("Có email nhận không hợp lệ.") }
            if !recipients.contains(email) { recipients.append(email) }
        }
        guard (1...5).contains(recipients.count) else { throw GuardMailError("Nhập từ 1 đến 5 email nhận cảnh báo.") }
        return GuardMailConfig(sender: sender, recipients: recipients)
    }
}

struct GuardMailBootstrap: Codable {
    let sender: String
    let recipients: [String]
    let appPassword: String
}

struct GuardMailError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

enum GuardMailStore {
    private static let service = "local.homesentinel.guard.gmail.v2"
    static let directory = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent("Library/Application Support/HomeSentinel Guard", isDirectory: true)
    static let configURL = directory.appendingPathComponent("mail-config.json")
    static let bootstrapURL = directory.appendingPathComponent("mail-bootstrap.json")

    static func load() -> GuardMailConfig? {
        guard let data = try? Data(contentsOf: configURL),
              let saved = try? JSONDecoder().decode(GuardMailConfig.self, from: data),
              let checked = try? GuardMailConfig.make(sender: saved.sender, recipients: saved.recipients.joined(separator: ",")) else { return nil }
        return checked
    }

    static func ready() -> Bool {
        // A Keychain read can show an access prompt. Never perform one during
        // application launch or a timer callback.
        load() != nil
    }

    static func verifyPassword() throws {
        guard let config = load() else { throw GuardMailError("Hãy cài Gmail gửi và email nhận trong ứng dụng.") }
        _ = try password(for: config.sender)
    }

    static func save(sender: String, recipients: String, appPassword: String?) throws {
        let config = try GuardMailConfig.make(sender: sender, recipients: recipients)
        let cleaned = appPassword?.filter { !$0.isWhitespace } ?? ""
        if cleaned.isEmpty {
            guard (try? password(for: config.sender)) != nil else {
                throw GuardMailError("Nhập App Password cho Gmail gửi.")
            }
        } else {
            guard cleaned.count >= 8, !cleaned.contains("\r"), !cleaned.contains("\n") else {
                throw GuardMailError("App Password không hợp lệ.")
            }
            try setPassword(cleaned, for: config.sender)
        }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let data = try JSONEncoder().encode(config)
        try data.write(to: configURL, options: .atomic)
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: configURL.path)
    }

    static func importBootstrapIfPresent() {
        guard let data = try? Data(contentsOf: bootstrapURL),
              let bootstrap = try? JSONDecoder().decode(GuardMailBootstrap.self, from: data) else { return }
        if let config = load(), (try? password(for: config.sender)) != nil {
            try? FileManager.default.removeItem(at: bootstrapURL)
            return
        }
        do {
            try save(sender: bootstrap.sender, recipients: bootstrap.recipients.joined(separator: ","), appPassword: bootstrap.appPassword)
            try? FileManager.default.removeItem(at: bootstrapURL)
        } catch {
            // Keep the protected one-time import file so setup can be retried.
        }
    }

    static func password(for sender: String) throws -> String {
        var query = keychainQuery(for: sender)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        query[kSecUseAuthenticationUI as String] = kSecUseAuthenticationUIFail
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecInteractionNotAllowed {
            throw GuardMailError("Keychain cần cấp quyền lại sau khi cập nhật ứng dụng. Hãy nhập lại App Password trong Cài Gmail.")
        }
        guard status == errSecSuccess, let data = result as? Data, let password = String(data: data, encoding: .utf8), !password.isEmpty else {
            throw GuardMailError("Chưa có App Password trong Keychain.")
        }
        return password
    }

    private static func keychainQuery(for sender: String) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: service,
         kSecAttrAccount as String: sender]
    }

    private static func setPassword(_ password: String, for sender: String) throws {
        let query = keychainQuery(for: sender)
        let data = Data(password.utf8)
        let status = SecItemUpdate(query as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        if status == errSecSuccess { return }
        guard status == errSecItemNotFound else { throw GuardMailError("Không lưu được App Password vào Keychain (\(status)).") }
        var item = query
        item[kSecValueData as String] = data
        let added = SecItemAdd(item as CFDictionary, nil)
        guard added == errSecSuccess else { throw GuardMailError("Không lưu được App Password vào Keychain (\(added)).") }
    }
}

enum GuardMailReason: String {
    case motion
    case person
    case windowMotion = "window_motion"
    case cameraLost = "camera_lost"
    case test
    case testPhoto = "test_photo"

    var subject: String {
        switch self {
        case .windowMotion: return "HomeSentinel: chuyển động tại cửa sổ"
        case .person: return "HomeSentinel: phát hiện người"
        case .motion: return "HomeSentinel: phát hiện chuyển động"
        case .cameraLost: return "HomeSentinel: camera bị ngắt"
        case .testPhoto: return "HomeSentinel: ảnh thử từ camera"
        case .test: return "HomeSentinel: email thử từ ứng dụng Mac"
        }
    }

    var description: String {
        switch self {
        case .windowMotion: return "Webcam ghi nhận chuyển động trong vùng cửa sổ đã chọn. Hãy kiểm tra trực tiếp."
        case .person: return "Webcam ghi nhận người trước camera. Hãy kiểm tra trực tiếp."
        case .motion: return "Webcam ghi nhận chuyển động. Hãy kiểm tra trực tiếp."
        case .cameraLost: return "Webcam ngừng cung cấp hình. Hãy kiểm tra máy và camera."
        case .testPhoto: return "Đây là ảnh thử từ webcam HomeSentinel Guard, không phải cảnh báo."
        case .test: return "Đây là email thử cấu hình từ ứng dụng HomeSentinel Guard trên Mac."
        }
    }
}

enum GuardMailer {
    static func mime(config: GuardMailConfig, reason: GuardMailReason, jpeg: Data?, now: Date = Date(), boundary: String = UUID().uuidString) throws -> Data {
        if (reason == .motion || reason == .person || reason == .windowMotion || reason == .testPhoto) && jpeg == nil { throw GuardMailError("Thiếu ảnh chuyển động.") }
        if let jpeg {
            guard jpeg.count <= 350_000, jpeg.count >= 4, jpeg.starts(with: [0xff, 0xd8]), jpeg.suffix(2).elementsEqual([0xff, 0xd9]) else {
                throw GuardMailError("Ảnh JPEG không hợp lệ hoặc quá lớn.")
            }
        }
        let date = DateFormatter()
        date.locale = Locale(identifier: "en_US_POSIX")
        date.timeZone = TimeZone(secondsFromGMT: 0)
        date.dateFormat = "EEE, dd MMM yyyy HH:mm:ss Z"
        let localDate = DateFormatter()
        localDate.locale = Locale(identifier: "vi_VN")
        localDate.dateStyle = .short
        localDate.timeStyle = .medium
        let body = "\(reason.description) Thời điểm: \(localDate.string(from: now))." + (reason == .test || reason == .testPhoto ? "" : " Đây là cảnh báo chuyển động/camera, không xác nhận có người lạ.")
        var lines = [
            "From: HomeSentinel <\(config.sender)>",
            "To: undisclosed-recipients:;",
            "Subject: =?UTF-8?B?\(Data(reason.subject.utf8).base64EncodedString())?=",
            "Date: \(date.string(from: now))",
            "MIME-Version: 1.0",
            "Content-Type: multipart/mixed; boundary=\"\(boundary)\"",
            "",
            "--\(boundary)",
            "Content-Type: text/plain; charset=UTF-8",
            "Content-Transfer-Encoding: base64",
            "",
            encodedLines(Data(body.utf8))
        ]
        if let jpeg {
            lines += ["--\(boundary)", "Content-Type: image/jpeg; name=\"guard-photo.jpg\"", "Content-Disposition: attachment; filename=\"guard-photo.jpg\"", "Content-Transfer-Encoding: base64", "", encodedLines(jpeg)]
        }
        lines += ["--\(boundary)--", ""]
        return Data(lines.joined(separator: "\r\n").utf8)
    }

    static func curlCredential(_ sender: String, password: String) throws -> Data {
        guard !sender.contains("\r"), !sender.contains("\n"), !password.contains("\r"), !password.contains("\n") else {
            throw GuardMailError("Thông tin Gmail không hợp lệ.")
        }
        let value = "\(sender):\(password)".replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"")
        return Data("user = \"\(value)\"\n".utf8)
    }

    static func send(reason: GuardMailReason, jpeg: Data?) throws {
        guard let config = GuardMailStore.load() else { throw GuardMailError("Hãy cài Gmail gửi và email nhận trong ứng dụng.") }
        let password = try GuardMailStore.password(for: config.sender)
        let message = try mime(config: config, reason: reason, jpeg: jpeg)
        let privateDir = FileManager.default.temporaryDirectory.appendingPathComponent("HomeSentinelGuard-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: privateDir, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: privateDir) }
        let mailFile = privateDir.appendingPathComponent("alert.eml")
        try message.write(to: mailFile, options: .atomic)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/curl")
        var arguments = ["--silent", "--show-error", "--fail", "--proto", "=smtps", "--url", "smtps://smtp.gmail.com:465", "--ssl-reqd", "--connect-timeout", "8", "--max-time", "20", "--mail-from", config.sender]
        for recipient in config.recipients { arguments += ["--mail-rcpt", recipient] }
        arguments += ["--upload-file", mailFile.path, "--config", "-"]
        process.arguments = arguments
        let input = Pipe()
        process.standardInput = input
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        do { try process.run() }
        catch { throw GuardMailError("Không mở được chương trình gửi Gmail trên Mac.") }
        do {
            try input.fileHandleForWriting.write(contentsOf: curlCredential(config.sender, password: password))
            try input.fileHandleForWriting.close()
        } catch {
            try? input.fileHandleForWriting.close()
            process.terminate()
            throw GuardMailError("Không chuyển được thông tin Gmail cho chương trình gửi email.")
        }
        process.waitUntilExit()
        guard process.terminationStatus == 0 else {
            throw GuardMailError("Gmail chưa nhận email (mã \(process.terminationStatus)). Kiểm tra App Password và kết nối mạng.")
        }
    }

    private static func encodedLines(_ data: Data) -> String {
        data.base64EncodedString(options: [.lineLength76Characters, .endLineWithCarriageReturn, .endLineWithLineFeed])
    }
}
