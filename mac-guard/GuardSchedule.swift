import Foundation

enum GuardSchedule {
    static func contains(_ minute: Int, start: Int, end: Int) -> Bool {
        guard (0..<1440).contains(minute), (0..<1440).contains(start), (0..<1440).contains(end), start != end else { return false }
        return start < end ? minute >= start && minute < end : minute >= start || minute < end
    }
}
