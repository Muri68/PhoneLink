// Draws the PhoneLink icon. Usage: swift assets/make-icon.swift <output.iconset>
import AppKit

func color(_ hex: Int, _ a: CGFloat = 1) -> CGColor {
    CGColor(srgbRed: CGFloat(hex >> 16 & 255) / 255, green: CGFloat(hex >> 8 & 255) / 255, blue: CGFloat(hex & 255) / 255, alpha: a)
}
func rounded(_ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, _ r: CGFloat) -> CGPath {
    CGPath(roundedRect: CGRect(x: x, y: y, width: w, height: h), cornerWidth: r, cornerHeight: r, transform: nil)
}
func gradient(_ c: CGContext, _ path: CGPath, _ top: Int, _ bottom: Int) {
    let b = path.boundingBox
    c.saveGState(); c.addPath(path); c.clip()
    let g = CGGradient(colorsSpace: CGColorSpace(name: CGColorSpace.sRGB), colors: [color(top), color(bottom)] as CFArray, locations: [0, 1])!
    c.drawLinearGradient(g, start: CGPoint(x: b.minX, y: b.maxY), end: CGPoint(x: b.maxX, y: b.minY), options: [])
    c.restoreGState()
}
/// A horizontal arrow from x0 to x1 (either direction).
func arrow(_ c: CGContext, _ x0: CGFloat, _ x1: CGFloat, _ y: CGFloat) {
    let d: CGFloat = x1 > x0 ? -1 : 1
    c.move(to: CGPoint(x: x0, y: y)); c.addLine(to: CGPoint(x: x1, y: y))
    c.move(to: CGPoint(x: x1 + d * 46, y: y + 46)); c.addLine(to: CGPoint(x: x1, y: y)); c.addLine(to: CGPoint(x: x1 + d * 46, y: y - 46))
    c.strokePath()
}

// 1024-point canvas, origin at the bottom left.
func draw(_ c: CGContext) {
    let plate = rounded(100, 100, 824, 824, 186)
    c.saveGState()
    c.setShadow(offset: CGSize(width: 0, height: -10), blur: 24, color: color(0x000000, 0.3))
    c.addPath(plate); c.setFillColor(color(0x1B4FD8)); c.fillPath()
    c.restoreGState()
    gradient(c, plate, 0x19C3B2, 0x2338C9)

    // Laptop
    c.setFillColor(color(0xFFFFFF))
    c.addPath(rounded(206, 372, 520, 366, 40)); c.fillPath()
    c.addPath(rounded(164, 306, 604, 48, 24)); c.fillPath()
    gradient(c, rounded(236, 402, 460, 306, 18), 0x14306E, 0x0B1B45)

    // Link arrows on the laptop screen
    c.setLineWidth(30); c.setLineCap(.round); c.setLineJoin(.round)
    c.setStrokeColor(color(0x4FE3D0)); arrow(c, 296, 514, 618)
    c.setStrokeColor(color(0xFFFFFF)); arrow(c, 514, 296, 494)

    // Phone in front, with a gap cut around it
    let cut = rounded(570, 226, 260, 440, 62)
    gradient2(c, cut, plate)
    c.setFillColor(color(0xFFFFFF)); c.addPath(rounded(594, 250, 212, 392, 44)); c.fillPath()
    gradient(c, rounded(616, 272, 168, 348, 26), 0x4FE3D0, 0x2A6BF0)
    c.setFillColor(color(0xFFFFFF, 0.95)); c.addPath(rounded(668, 290, 64, 12, 6)); c.fillPath()
}
/// Repaints the plate's own gradient inside `cut`, so the gap matches the background.
func gradient2(_ c: CGContext, _ cut: CGPath, _ plate: CGPath) {
    c.saveGState(); c.addPath(cut); c.clip(); gradient(c, plate, 0x19C3B2, 0x2338C9); c.restoreGState()
}

let out = CommandLine.arguments[1]
try FileManager.default.createDirectory(atPath: out, withIntermediateDirectories: true)
for (points, scale) in [(16, 1), (16, 2), (32, 1), (32, 2), (128, 1), (128, 2), (256, 1), (256, 2), (512, 1), (512, 2)] {
    let px = points * scale
    let c = CGContext(data: nil, width: px, height: px, bitsPerComponent: 8, bytesPerRow: 0,
                      space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    c.interpolationQuality = .high
    c.scaleBy(x: CGFloat(px) / 1024, y: CGFloat(px) / 1024)
    draw(c)
    let png = NSBitmapImageRep(cgImage: c.makeImage()!).representation(using: .png, properties: [:])!
    try png.write(to: URL(fileURLWithPath: "\(out)/icon_\(points)x\(points)\(scale == 2 ? "@2x" : "").png"))
}
