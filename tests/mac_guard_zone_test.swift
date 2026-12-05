import Foundation
import CoreGraphics

@main struct ZoneTests {
 static func main() {
  let z = GuardZone.from(CGRect(x: 0.25, y: 0.25, width: 0.5, height: 0.5))!
  precondition(GuardZone.from(CGRect(x: 0.2, y: 0.2, width: 0.01, height: 0.5)) == nil)
  precondition(GuardZone(x: .nan, y: 0, width: 1, height: 1).valid == false)
  let baseline = [UInt8](repeating: 0, count: 64 * 48)
  var outside = baseline
  for y in 0..<10 { for x in 0..<10 { outside[y * 64 + x] = 255 } }
  precondition(!z.moved(previous: baseline, current: outside))
  var inside = baseline
  for y in 15..<25 { for x in 20..<35 { inside[y * 64 + x] = 255 } }
  precondition(z.moved(previous: baseline, current: inside))
  precondition(!z.moved(previous: inside, current: inside))
  precondition(!z.moved(previous: [], current: inside))
  print("PASS: zone bounds, outside movement, inside movement and stillness")
 }
}
