"""Render the Mac Dashboard's four original SwiftUI views at repeatable, API-off instants."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile

PAGES = ["StarryBackground", "DeepSpaceBackground", "AuroraBackgroundV2", "ClassicBackgroundV2"]
arguments = argparse.ArgumentParser()
arguments.add_argument("mac_checkout", type=Path)
arguments.add_argument("signed_app", type=Path)
arguments.add_argument("output", type=Path)
args = arguments.parse_args()
signed = subprocess.run(["codesign", "-dvvv", args.signed_app], check=True, capture_output=True, text=True).stderr
subprocess.run(["codesign", "--verify", "--deep", "--strict", args.signed_app], check=True)
cdhash = re.search(r"^CDHash=(\w+)$", signed, re.M)[1]
layout = json.loads(Path(__file__).with_name("signed-mac.json").read_text())
if cdhash != layout["mac"]["CDHash"]:
    raise ValueError("The signed Mac reference differs from the approved main window")
source = args.mac_checkout / "Sources/SkyBridgeCompassApp"
args.output.mkdir(parents=True, exist_ok=False)
inputs = {name: (source / (name + ".swift")).read_bytes() for name in [*PAGES, "ThemeConfiguration"]}
with tempfile.TemporaryDirectory() as directory:
    build = Path(directory)
    for name in PAGES:
        original = inputs[name].decode().replace("import SkyBridgeCore", "")
        # Only replace the scheduler. Canvas paths, stock colors, blends, blur, material and the
        # complete view hierarchy are compiled from the reference checkout for every capture.
        pattern = r"let baseFPS = settingsManager.performanceMode.targetFPS\s+TimelineView\(.+?\{ timeline in\s+let elapsed = [^\n]+\s+let time = bgControl.throttledAnimationTime\(elapsed, baseFPS: baseFPS\)"
        frozen, count = re.subn(pattern, "Group {\n                    let time = bgControl.elapsed", original)
        if count != 1:
            raise ValueError(f"Could not freeze the single TimelineView in {name}")
        (build / (name + ".swift")).write_text(frozen)

    theme = inputs["ThemeConfiguration"].decode()
    start = theme.index("enum AppTheme:")
    end = theme.index("// MARK: - 计算属性", start)
    enum_text = theme[start:end].rstrip()
    support = """
import SwiftUI
import AppKit
struct WeatherInfo { struct Condition { let needsFogEffect: Bool }; let condition: Condition; let windSpeed, humidity: Double }
final class SettingsManager: ObservableObject {}
final class BackgroundControlManager: ObservableObject {
    static let shared = BackgroundControlManager()
    let isPaused = false
    let backgroundOpacity = 1.0
    var elapsed = 0.0
}
final class ThemeConfiguration: ObservableObject {
    var currentTheme: AppTheme = .starryNight
    ENUM
}
""".replace("ENUM", enum_text)
    (build / "Support.swift").write_text(support)
    main = Path(__file__).with_name("wallpaper-reference.swift")
    exe = build / "mac-scene"
    subprocess.run(["xcrun", "swiftc", "-O", "-parse-as-library", *sorted(build.glob("*.swift")), main, "-o", exe], check=True)
    subprocess.run([exe, args.output], check=True)
manifest = {"signedMacCDHash": cdhash, "timeSource": "fixed elapsed seconds in original SwiftUI Canvas views", "weatherAPI": False,
            "inputs": {key: hashlib.sha256(data).hexdigest() for key, data in inputs.items()}}
(args.output / "source.json").write_text(json.dumps(manifest, indent=2) + "\n")
