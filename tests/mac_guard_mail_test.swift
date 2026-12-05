import Foundation

@main
struct GuardMailTest {
    static func main() throws {
        let config = try GuardMailConfig.make(sender: " Sender@Gmail.com ", recipients: "one@example.com; TWO@example.com\none@example.com")
        precondition(config.sender == "sender@gmail.com")
        precondition(config.recipients == ["one@example.com", "two@example.com"])
        do {
            _ = try GuardMailConfig.make(sender: "sender@gmail.com", recipients: "good@example.com\nBcc:bad@example.com")
            preconditionFailure("header injection accepted")
        } catch is GuardMailError { }
        let jpeg = Data([0xff, 0xd8, 0x00, 0xff, 0xd9])
        let mail = try GuardMailer.mime(config: config, reason: .motion, jpeg: jpeg, now: Date(timeIntervalSince1970: 0), boundary: "synthetic-boundary")
        let text = String(decoding: mail, as: UTF8.self)
        precondition(text.contains("To: undisclosed-recipients:;\r\n"))
        precondition(!text.contains("one@example.com") && !text.contains("two@example.com"))
        precondition(text.contains("Content-Disposition: attachment; filename=\"guard-photo.jpg\""))
        precondition(text.contains(jpeg.base64EncodedString()))
        precondition(text.contains("--synthetic-boundary--\r\n"))
        let testPhoto = try GuardMailer.mime(config: config, reason: .testPhoto, jpeg: jpeg, boundary: "synthetic-boundary")
        let testText = String(decoding: testPhoto, as: UTF8.self)
        precondition(testText.contains("Content-Disposition: attachment; filename=\"guard-photo.jpg\""))
        precondition(testText.contains(jpeg.base64EncodedString()))
        do {
            _ = try GuardMailer.mime(config: config, reason: .testPhoto, jpeg: nil)
            preconditionFailure("test photo without an image accepted")
        } catch is GuardMailError { }
        let lost = try GuardMailer.mime(config: config, reason: .cameraLost, jpeg: nil, boundary: "synthetic-boundary")
        precondition(!String(decoding: lost, as: UTF8.self).contains("Content-Disposition: attachment"))
        let credential = try GuardMailer.curlCredential(config.sender, password: "abc\"def")
        precondition(String(decoding: credential, as: UTF8.self).contains("abc\\\"def"))
        print("PASS: native Gmail validation, hidden recipients, JPEG MIME and camera-loss mail")
    }
}
