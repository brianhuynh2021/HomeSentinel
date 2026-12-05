import Foundation

@main struct Test {
    static func main() {
        let start = Date(timeIntervalSince1970: 1000)
        func stop(_ armed: Bool, _ lastSeen: Double, _ now: Double) -> Bool {
            GuardPersonAlarm.shouldStop(armed: armed, lastSeen: start.addingTimeInterval(lastSeen), started: start, now: start.addingTimeInterval(now))
        }
        precondition(!stop(true, 1, 3))
        precondition(stop(true, 1, 4))
        precondition(stop(true, 14, 15))
        precondition(stop(false, 1, 1))
        print("Person alarm timing passed")
    }
}
