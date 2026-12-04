import AppKit
import SwiftUI
import Foundation

// Sample the native material on uniform colors, independently of any wallpaper or frame.
// Each center is surrounded by 80 horizontal and 75 vertical points of that same color.
@main @MainActor struct MaterialSwatches {
    static let n = 17, cols = 8, rows = 5
    static func main() {
        let destination = URL(fileURLWithPath: CommandLine.arguments[1])
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        let rect = NSRect(x: 48, y: 60, width: 1280, height: 750)
        let window = NSWindow(contentRect: rect, styleMask: [.borderless], backing: .buffered, defer: false)
        window.hasShadow = false
        window.isOpaque = true
        window.backgroundColor = .black
        window.colorSpace = .displayP3
        let pages = (n*n*n+rows*cols-1)/(rows*cols)
        var index = 0
        func next() {
            if index == pages*2 { app.terminate(nil); return }
            let dark = index >= pages, page = index % pages
            index += 1
            window.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
            let chart = ZStack {
                Canvas { context, size in
                    for row in 0..<rows { for col in 0..<cols {
                        let i = min(n*n*n-1, page*cols*rows+row*cols+col)
                        let r=Double(i%n)/16, g=Double(i/n%n)/16, b=Double(i/(n*n))/16
                        let cell = CGRect(x:col*160,y:row*150,width:160,height:150)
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
