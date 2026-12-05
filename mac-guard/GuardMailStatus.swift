import Foundation

struct GuardMailStatus {
    private(set) var lastCompleted = 0
    private(set) var failure: String?
    mutating func complete(sequence: Int, error: String?) -> Bool {
        guard sequence > lastCompleted else { return false }
        lastCompleted = sequence
        failure = error
        return true
    }
}
