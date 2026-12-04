import AppKit
import Foundation
import SwiftUI

@main
@MainActor
struct WallpaperReference {
    static func main() {
        let dest = URL(fileURLWithPath: CommandLine.arguments[1])
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        let window = NSWindow(contentRect: NSRect(x: 30,y: 80,width: 1280,height: 772),
                              styleMask: [.borderless], backing: .buffered, defer: false)
        window.hasShadow = false
        window.backgroundColor = .black
        window.colorSpace = .sRGB
        window.appearance = NSAppearance(named: .darkAqua)
        let theme = ThemeConfiguration(), settings = SettingsManager()
        let modes: [ThemeConfiguration.AppTheme] = [.starryNight,.deepSpace,.aurora,.classic]
        let frames = [NSSize(width:1280,height:772),NSSize(width:1440,height:820)].flatMap { size in
            [0.25,2.0,6.4].flatMap { t in (0..<modes.count).map { (size,t,$0) } }
        }
        var index = 0
        func renderNext() {
            guard index < frames.count else { app.terminate(nil); return }
            let (size,time,mode) = frames[index]; index += 1
            BackgroundControlManager.shared.elapsed = time
            theme.currentTheme = modes[mode]
            let scene: AnyView
            switch mode {
            case 0: scene = AnyView(StarryBackground())
            case 1: scene = AnyView(DeepSpaceBackground(weather:nil))
            case 2: scene = AnyView(AuroraBackgroundV2(weather:nil))
            default: scene = AnyView(ClassicBackgroundV2(weather:nil))
            }
            let view = scene.frame(width:size.width,height:size.height)
                .environmentObject(theme).environmentObject(settings).environment(\.colorScheme,.dark)
            window.setContentSize(size)
            window.contentView = NSHostingView(rootView:view)
            window.orderBack(nil)
            window.displayIfNeeded()
            DispatchQueue.main.asyncAfter(deadline:.now()+0.35) {
                let file = "m\(mode+1)-w\(Int(size.width))-t\(Int((time*100).rounded())).png"
                let shot = Process()
                shot.executableURL = URL(fileURLWithPath:"/usr/sbin/screencapture")
                shot.arguments = ["-x","-o","-l",String(window.windowNumber),dest.appendingPathComponent(file).path]
                do { try shot.run(); shot.waitUntilExit() } catch { fatalError("Native window capture failed: \(error)") }
                guard shot.terminationStatus == 0 else { exit(3) }
                renderNext()
            }
        }
        DispatchQueue.main.async { renderNext() }
        app.run()
    }
}
