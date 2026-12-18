import Foundation

// The local API owns LAN access. A paired app never receives a household login,
// a remote URL or image access. State changes are serialized on the main queue.
final class GuardLink: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    private var token: String?
    private var generation = 0
    private var lastPoll = Date.distantPast
    private var lastPulse: String?
    private var polling = false
    private var lastPerson = Date.distantPast
    var paired: Bool { token != nil }
    var status: ((String) -> Void)?
    private lazy var session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForResource = 5
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        config.urlCache = nil
        return URLSession(configuration: config, delegate: self, delegateQueue: .main)
    }()
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }

    func unlink() {
        token = nil
        generation += 1
        polling = false
        lastPulse = nil
        lastPerson = .distantPast
        status?("Ghép Wi-Fi")
    }

    private func post(_ secret: String, type: String?, completion: @escaping (Int, [String: Any]) -> Void) {
        let path = type == nil ? "claim" : "signal"
        let endpoint = URL(string: "http://127.0.0.1:8080/api/guard/quick-camera/\(path)?laptop=1")!
        var request = URLRequest(url: endpoint)
        request.httpMethod = "POST"
        request.setValue("Camera " + secret, forHTTPHeaderField: "Authorization")
        if let type {
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = try? JSONEncoder().encode(["type":type])
        }
        let expected = generation
        session.dataTask(with: request) { data, response, _ in
            DispatchQueue.main.async {
                guard expected == self.generation else { return }
                let json = data.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String:Any] }
                completion((response as? HTTPURLResponse)?.statusCode ?? 0, json ?? [:])
            }
        }.resume()
    }

    func pair(_ code: String) {
        unlink()
        guard code.count == 64, code.allSatisfy({ $0.isHexDigit }) else { status?("Mã sai · Ghép lại"); return }
        status?("Đang ghép…")
        post(code, type: nil) { code, json in
            guard code == 200, let secret = json["secret"] as? String, secret.count == 64,
                  secret.allSatisfy({ $0.isHexDigit }) else { self.status?("Lỗi · Ghép lại"); return }
            self.token = secret
            self.status?("Đã ghép Wi-Fi")
        }
    }

    func report(_ type: String) {
        guard let token else { return }
        if type == "person_seen" {
            guard Date().timeIntervalSince(lastPerson) >= 30 else { return }
            lastPerson = Date()
        }
        post(token, type: type) { code, _ in
            if code != 200 { self.status?("Lỗi gửi Wi-Fi") }
        }
    }

    func poll(onPulse: @escaping () -> Void) {
        guard let token, !polling, Date().timeIntervalSince(lastPoll) >= 3 else { return }
        polling = true
        lastPoll = Date()
        post(token, type: "poll") { code, json in
            self.polling = false
            if code == 401 { self.unlink(); self.status?("Hết hạn · Ghép lại"); return }
            guard code == 200 else { self.status?("Mất kết nối"); return }
            self.status?("Đã ghép Wi-Fi")
            guard let pulse = json["pulse"] as? String, pulse != self.lastPulse else { return }
            self.lastPulse = pulse
            onPulse()
        }
    }
}
