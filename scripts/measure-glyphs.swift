// Rasterize ASCII or Braille with macOS font fallback at 14 pt on a 2x display.
// Output contains each glyph’s ink fraction in a 2×3 or 2×4 grid.
import AppKit

let ascii = CommandLine.arguments.contains("--ascii")
let rows = ascii ? 3 : 4
let range = ascii ? 32..<127 : 0x2800..<0x2900
let families = ["Menlo", "Monaco", "Courier", ascii ? "SFMono-Regular" : "AppleSymbols"]
var coverage = [String: [[Double]]]()
for name in families {
    guard let font = NSFont(name: name, size: 28) else { continue }
    let width = Int(ceil(("M" as NSString).size(withAttributes: [.font: font]).width))
    let height = Int(ceil(font.ascender - font.descender + font.leading))
    coverage[name] = range.map { code in
        let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: width, pixelsHigh: height,
                                      bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                      colorSpaceName: .deviceRGB, bytesPerRow: width * 4, bitsPerPixel: 32)!
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
        let glyph = String(UnicodeScalar(code)!) as NSString
        glyph.draw(at: .zero, withAttributes: [.font: font, .foregroundColor: NSColor.white])
        var ink = Array(repeating: 0.0, count: 2 * rows)
        var area = Array(repeating: 0.0, count: 2 * rows)
        for y in 0..<height {
            for x in 0..<width {
                let region = 2 * (rows * y / height) + (2 * x / width)
                ink[region] += Double(bitmap.bitmapData![(y * width + x) * 4 + 3])
                area[region] += 255
            }
        }
        return zip(ink, area).map { $0 / $1 }
    }
}
FileHandle.standardOutput.write(try JSONEncoder().encode(coverage))
