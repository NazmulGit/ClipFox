#!/usr/bin/env swift
// Renders the ClipFox app icon as a 1024x1024 PNG.
//
// Usage: swift scripts/make_icon.swift out.png
//    or: swiftc -O -o /tmp/make_icon scripts/make_icon.swift && /tmp/make_icon out.png
//
// Design: macOS rounded square (inset 100 px, corner radius ~22% of the tile) in a deep midnight-indigo gradient
// with a soft warm glow, a faceted geometric fox head in an amber -> orange gradient with white cheeks, and a small
// white clipboard badge in the lower-right corner. No text. All shapes are flat polygons so the head stays readable
// at 16-32 px.

import AppKit
import CoreGraphics

let args = CommandLine.arguments
guard args.count == 2 else {
    fputs("usage: make_icon.swift out.png\n", stderr)
    exit(2)
}
let outPath = args[1]
let canvas: CGFloat = 1024

guard let colorSpace = CGColorSpace(name: CGColorSpace.sRGB) else {
    fputs("error: no sRGB colour space\n", stderr)
    exit(1)
}

guard let rep = NSBitmapImageRep(
    bitmapDataPlanes: nil,
    pixelsWide: Int(canvas),
    pixelsHigh: Int(canvas),
    bitsPerSample: 8,
    samplesPerPixel: 4,
    hasAlpha: true,
    isPlanar: false,
    colorSpaceName: .deviceRGB,
    bytesPerRow: 0,
    bitsPerPixel: 0
) else {
    fputs("error: could not allocate bitmap\n", stderr)
    exit(1)
}
rep.size = NSSize(width: canvas, height: canvas)

guard let nsContext = NSGraphicsContext(bitmapImageRep: rep) else {
    fputs("error: could not create graphics context\n", stderr)
    exit(1)
}
NSGraphicsContext.saveGraphicsState()
NSGraphicsContext.current = nsContext
let ctx = nsContext.cgContext
ctx.setShouldAntialias(true)
ctx.clear(CGRect(x: 0, y: 0, width: canvas, height: canvas))

func rgb(_ hex: UInt32, _ alpha: CGFloat = 1) -> CGColor {
    CGColor(srgbRed: CGFloat((hex >> 16) & 0xFF) / 255, green: CGFloat((hex >> 8) & 0xFF) / 255,
            blue: CGFloat(hex & 0xFF) / 255, alpha: alpha)
}

func polygon(_ pts: [CGPoint]) -> CGPath {
    let p = CGMutablePath()
    p.addLines(between: pts)
    p.closeSubpath()
    return p
}

func roundedRect(_ rect: CGRect, radius: CGFloat) -> CGPath {
    CGPath(roundedRect: rect, cornerWidth: radius, cornerHeight: radius, transform: nil)
}

func fillLinear(_ path: CGPath, _ colors: [CGColor], from: CGPoint, to: CGPoint) {
    ctx.saveGState()
    ctx.addPath(path)
    ctx.clip()
    if let g = CGGradient(colorsSpace: colorSpace, colors: colors as CFArray, locations: nil) {
        ctx.drawLinearGradient(g, start: from, end: to, options: [.drawsBeforeStartLocation, .drawsAfterEndLocation])
    }
    ctx.restoreGState()
}

func fill(_ path: CGPath, _ color: CGColor) {
    ctx.setFillColor(color)
    ctx.addPath(path)
    ctx.fillPath()
}

// MARK: - Tile

let inset: CGFloat = 100
let tile = CGRect(x: inset, y: inset, width: canvas - 2 * inset, height: canvas - 2 * inset)
let tileRadius = tile.width * 0.2237
let tilePath = roundedRect(tile, radius: tileRadius)

// Soft drop shadow beneath the tile.
ctx.saveGState()
ctx.setShadow(offset: CGSize(width: 0, height: -12), blur: 32, color: CGColor(gray: 0, alpha: 0.32))
fill(tilePath, rgb(0x1B1D3A))
ctx.restoreGState()

// Midnight indigo (top) -> deeper navy (bottom). CG's origin is bottom-left.
fillLinear(tilePath, [rgb(0x2B2D5C), rgb(0x151633)],
           from: CGPoint(x: canvas / 2, y: tile.maxY), to: CGPoint(x: canvas / 2, y: tile.minY))

// Warm glow behind the head, and a faint top sheen.
ctx.saveGState()
ctx.addPath(tilePath)
ctx.clip()
if let glow = CGGradient(colorsSpace: colorSpace, colors: [rgb(0xFF8A3D, 0.30), rgb(0xFF8A3D, 0)] as CFArray, locations: [0, 1]) {
    ctx.drawRadialGradient(glow, startCenter: CGPoint(x: 512, y: 520), startRadius: 0,
                           endCenter: CGPoint(x: 512, y: 520), endRadius: 400, options: [])
}
if let sheen = CGGradient(colorsSpace: colorSpace, colors: [CGColor(gray: 1, alpha: 0.10), CGColor(gray: 1, alpha: 0)] as CFArray,
                          locations: [0, 1]) {
    ctx.drawLinearGradient(sheen, start: CGPoint(x: 512, y: tile.maxY), end: CGPoint(x: 512, y: tile.midY + 60), options: [])
}
ctx.restoreGState()

// MARK: - Fox head (geometric)

// Key points (y up). The head is centred horizontally and sits slightly above the tile centre.
let cx: CGFloat = 512
let leftEarTip = CGPoint(x: 300, y: 822)
let rightEarTip = CGPoint(x: 724, y: 822)
let leftEarOuter = CGPoint(x: 246, y: 548)
let rightEarOuter = CGPoint(x: 778, y: 548)
let leftEarInner = CGPoint(x: 432, y: 650)
let rightEarInner = CGPoint(x: 592, y: 650)
let crown = CGPoint(x: cx, y: 676)
let leftCheek = CGPoint(x: 196, y: 470)
let rightCheek = CGPoint(x: 828, y: 470)
let chin = CGPoint(x: cx, y: 214)

let amberTop = rgb(0xFFB547)
let orangeMid = rgb(0xFF7A2E)
let orangeLow = rgb(0xE8501F)

// Whole head silhouette (ears + face) with a soft shadow so it lifts off the tile.
let head = polygon([leftEarTip, leftEarInner, crown, rightEarInner, rightEarTip, rightEarOuter, rightCheek, chin,
                    leftCheek, leftEarOuter])
ctx.saveGState()
ctx.setShadow(offset: CGSize(width: 0, height: -14), blur: 30, color: CGColor(gray: 0, alpha: 0.35))
fill(head, orangeMid)
ctx.restoreGState()
fillLinear(head, [amberTop, orangeMid, orangeLow], from: CGPoint(x: cx, y: 822), to: CGPoint(x: cx, y: 214))

// Facets: the right half and the outer cheek planes slightly darker, the forehead slightly lighter.
fill(polygon([crown, rightEarInner, rightEarTip, rightEarOuter, rightCheek, chin]), rgb(0x8A1E00, 0.16))
fill(polygon([leftEarOuter, leftCheek, CGPoint(x: 330, y: 520)]), rgb(0x8A1E00, 0.14))
fill(polygon([rightEarOuter, rightCheek, CGPoint(x: 694, y: 520)]), rgb(0x8A1E00, 0.14))
fill(polygon([leftEarInner, crown, rightEarInner, CGPoint(x: cx, y: 560)]), rgb(0xFFFFFF, 0.10))

// Inner ears.
let innerShade = rgb(0x7A2A12)
fill(polygon([CGPoint(x: 318, y: 760), CGPoint(x: 296, y: 600), CGPoint(x: 408, y: 650)]), innerShade)
fill(polygon([CGPoint(x: 706, y: 760), CGPoint(x: 728, y: 600), CGPoint(x: 616, y: 650)]), innerShade)

// White cheeks / muzzle: a "W" mask across the lower face, meeting at the chin.
let mask = polygon([leftCheek, CGPoint(x: 372, y: 446), CGPoint(x: cx, y: 360), CGPoint(x: 652, y: 446), rightCheek, chin])
fillLinear(mask, [rgb(0xFFFFFF), rgb(0xFFF1E4)], from: CGPoint(x: cx, y: 470), to: CGPoint(x: cx, y: 214))
// Subtle shade on the right half of the mask keeps the faceted look.
fill(polygon([CGPoint(x: cx, y: 360), CGPoint(x: 652, y: 446), rightCheek, chin]), rgb(0xC9A58A, 0.18))

// Eyes: slanted almond shapes.
let eyeColor = rgb(0x1A1B33)
func eye(center: CGPoint, mirror: Bool) {
    let s: CGFloat = mirror ? -1 : 1
    let p = CGMutablePath()
    p.move(to: CGPoint(x: center.x - 44 * s, y: center.y + 14))
    p.addQuadCurve(to: CGPoint(x: center.x + 40 * s, y: center.y - 2), control: CGPoint(x: center.x, y: center.y + 46))
    p.addQuadCurve(to: CGPoint(x: center.x - 44 * s, y: center.y + 14), control: CGPoint(x: center.x - 4 * s, y: center.y - 30))
    p.closeSubpath()
    fill(p, eyeColor)
    // Tiny highlight.
    fill(CGPath(ellipseIn: CGRect(x: center.x - 6 + 6 * s, y: center.y + 8, width: 14, height: 14), transform: nil), rgb(0xFFFFFF, 0.9))
}
eye(center: CGPoint(x: 404, y: 512), mirror: false)
eye(center: CGPoint(x: 620, y: 512), mirror: true)

// Nose at the chin.
let nose = CGMutablePath()
nose.move(to: CGPoint(x: cx - 40, y: 262))
nose.addLine(to: CGPoint(x: cx + 40, y: 262))
nose.addQuadCurve(to: CGPoint(x: cx, y: 210), control: CGPoint(x: cx + 30, y: 222))
nose.addQuadCurve(to: CGPoint(x: cx - 40, y: 262), control: CGPoint(x: cx - 30, y: 222))
nose.closeSubpath()
fill(nose, eyeColor)

// MARK: - Clipboard badge (lower right)

let badge = CGRect(x: 706, y: 156, width: 168, height: 206)
// Ring in the tile colour separates the badge from anything behind it.
fill(roundedRect(badge.insetBy(dx: -14, dy: -14), radius: 46), rgb(0x171836))
ctx.saveGState()
ctx.setShadow(offset: CGSize(width: 0, height: -6), blur: 14, color: CGColor(gray: 0, alpha: 0.35))
fill(roundedRect(badge, radius: 32), rgb(0xFFFFFF))
ctx.restoreGState()
// Text lines in the fox orange.
for (i, w) in [CGFloat(104), 104, 66].enumerated() {
    let y = badge.maxY - 86 - CGFloat(i) * 38
    fill(roundedRect(CGRect(x: badge.minX + 32, y: y, width: w, height: 18), radius: 9), rgb(0xFF7A2E, i == 0 ? 1 : 0.75))
}
// Clip straddling the top edge.
let clip = CGRect(x: badge.midX - 46, y: badge.maxY - 26, width: 92, height: 50)
fill(roundedRect(clip.insetBy(dx: -8, dy: -8), radius: 22), rgb(0x171836))
fill(roundedRect(clip, radius: 16), rgb(0xFFB547))

NSGraphicsContext.restoreGraphicsState()

// MARK: - Write PNG

guard let png = rep.representation(using: .png, properties: [:]) else {
    fputs("error: PNG encoding failed\n", stderr)
    exit(1)
}
do {
    try png.write(to: URL(fileURLWithPath: outPath), options: .atomic)
} catch {
    fputs("error: could not write \(outPath): \(error)\n", stderr)
    exit(1)
}
print("wrote \(outPath) (\(Int(canvas))x\(Int(canvas)))")
