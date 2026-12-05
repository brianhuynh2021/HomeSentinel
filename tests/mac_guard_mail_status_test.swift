import Foundation
@main struct Test {
 static func main() {
  var status = GuardMailStatus()
  precondition(status.complete(sequence: 2, error: "offline"))
  precondition(status.failure == "offline")
  precondition(!status.complete(sequence: 1, error: nil))
  precondition(status.failure == "offline")
  precondition(status.complete(sequence: 3, error: nil))
  precondition(status.failure == nil)
  print("PASS: mail failure and out-of-order completion")
 }
}
