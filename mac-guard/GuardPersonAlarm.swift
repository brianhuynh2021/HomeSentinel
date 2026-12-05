import Foundation

enum GuardPersonAlarm {
    static func shouldStop(armed: Bool, lastSeen: Date, started: Date, now: Date) -> Bool {
        !armed || now.timeIntervalSince(lastSeen) >= 3 || now.timeIntervalSince(started) >= 15
    }
}
