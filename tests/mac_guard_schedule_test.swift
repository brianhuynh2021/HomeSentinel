import Foundation

@main
struct GuardScheduleTest {
    static func main() {
        precondition(GuardSchedule.contains(10 * 60, start: 9 * 60, end: 17 * 60))
        precondition(!GuardSchedule.contains(17 * 60, start: 9 * 60, end: 17 * 60))
        precondition(GuardSchedule.contains(23 * 60, start: 22 * 60, end: 5 * 60))
        precondition(GuardSchedule.contains(4 * 60 + 59, start: 22 * 60, end: 5 * 60))
        precondition(!GuardSchedule.contains(5 * 60, start: 22 * 60, end: 5 * 60))
        precondition(!GuardSchedule.contains(10 * 60, start: 10 * 60, end: 10 * 60))
        print("PASS: native schedule day, overnight, end boundary and invalid hours")
    }
}
