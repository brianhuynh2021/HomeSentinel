import Foundation
import CoreGraphics

struct GuardZone: Codable, Equatable {
    let x: Double, y: Double, width: Double, height: Double
    var valid: Bool { x.isFinite && y.isFinite && width.isFinite && height.isFinite && x >= 0 && y >= 0 && width >= 0.05 && height >= 0.05 && x + width <= 1.00001 && y + height <= 1.00001 }
    var rect: CGRect { CGRect(x: x, y: y, width: width, height: height) }
    static func from(_ r: CGRect) -> GuardZone? {
        let rect = r.standardized.intersection(CGRect(x: 0, y: 0, width: 1, height: 1))
        guard !rect.isNull else { return nil }
        let zone = GuardZone(x: rect.minX, y: rect.minY, width: rect.width, height: rect.height)
        return zone.valid ? zone : nil
    }
    func moved(previous: [UInt8], current: [UInt8], columns: Int = 64, rows: Int = 48) -> Bool {
        guard valid, previous.count == columns * rows, current.count == columns * rows else { return false }
        let x0 = max(0, min(columns, Int(floor(x * Double(columns)))))
        let x1 = max(0, min(columns, Int(ceil((x + width) * Double(columns)))))
        let y0 = max(0, min(rows, Int(floor(y * Double(rows)))))
        let y1 = max(0, min(rows, Int(ceil((y + height) * Double(rows)))))
        guard x0 < x1 && y0 < y1 else { return false }
        var changed = 0, count = 0
        for y in y0..<y1 { for x in x0..<x1 {
            let i = y * columns + x; count += 1
            if abs(Int(previous[i]) - Int(current[i])) > 30 { changed += 1 }
        }}
        return Double(changed) / Double(count) > 0.15
    }
}
