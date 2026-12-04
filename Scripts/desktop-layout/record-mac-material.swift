import AppKit
import SwiftUI
import Foundation

// Sample the native material on uniform colors, independently of any wallpaper or frame.
// Each page holds one blue slice. Red and green vary smoothly along orthogonal axes,
// with a replicated border, so the native backdrop blur does not mix unrelated swatches.
@main @MainActor struct MaterialSwatches {
    static let n = 17, cols = 19, rows = 19
    static func main() {
        let destination = URL(fileURLWithPath: CommandLine.arguments[1])
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        let rect = NSRect(x: 48, y: 60, width: 1444, height: 798)
        let window = NSWindow(contentRect: rect, styleMask: [.borderless], backing: .buffered, defer: false)
        window.hasShadow = false
        window.isOpaque = true
        window.backgroundColor = .black
        window.colorSpace = .sRGB
        let pages = n
        var index = 0
        func next() {
            if index == pages*2 { app.terminate(nil); return }
            let dark = index >= pages, page = index % pages
            index += 1
            window.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
            let chart = ZStack {
                Canvas { context, size in
                    for row in 0..<rows { for col in 0..<cols {
                        let r=Double(min(16,max(0,col-1)))/16, g=Double(min(16,max(0,row-1)))/16, b=Double(page)/16
                        let cell = CGRect(x:col*76,y:row*42,width:76,height:42)
                        context.fill(Path(cell),with:.color(Color(.displayP3,red:r,green:g,blue:b)))
                    } }
                }
                Rectangle().fill(.ultraThinMaterial).opacity(0.3).blendMode(.overlay)
            }.environment(\.colorScheme,dark ? .dark : .light)
            window.contentView=NSHostingView(rootView:chart)
            window.orderBack(nil)
            window.displayIfNeeded()
            DispatchQueue.main.asyncAfter(deadline:.now()+0.14) {
                let name = "\(dark ? "dark" : "light")-\(page).png"
                let p=Process()
                p.executableURL=URL(fileURLWithPath:"/usr/sbin/screencapture")
                p.arguments=["-x","-o","-l",String(window.windowNumber),destination.appendingPathComponent(name).path]
                do { try p.run(); p.waitUntilExit() } catch { exit(3) }
                guard p.terminationStatus==0 else {exit(3)}
                next()
            }
        }
        DispatchQueue.main.async { next() }; app.run()
    }
}
