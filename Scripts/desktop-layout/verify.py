"""Compare real HWND/UIA observations with the archived geometry of the signed Mac window."""
import argparse
import hashlib
import json
import math
from io import BytesIO
from pathlib import Path

from PIL import Image, ImageChops, ImageCms, ImageStat

SIZES = {1280: 772, 1440: 820, 1024: 680}
FEATURES = {"dashboard": "Dashboard", "devices": "DeviceDiscovery", "usb": "UsbManagement",
            "transfers": "FileTransfer", "remote": "RemoteDesktop", "monitoring": "SystemMonitor", "settings": "Settings"}
CATEGORIES = ("general", "network", "device", "transfers", "remote", "monitoring", "security", "advanced")
SCENES = (*FEATURES, *("settings-" + key for key in CATEGORIES))


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def bounds(data, key):
    box = data["bounds"].get(key)
    if not isinstance(box, list) or len(box) != 4 or not all(isinstance(n, (int, float)) and math.isfinite(n) for n in box):
        raise ValueError("missing native bounds for " + key)
    if min(box[2:]) <= 0:
        raise ValueError("empty native bounds for " + key)
    return box


def check_discovery_ink(photo, data, scale, ink):
    with Image.open(photo) as native:
        image = native.convert("RGB")
        if profile := native.info.get("icc_profile"):
            image = ImageCms.profileToProfile(image, ImageCms.ImageCmsProfile(BytesIO(profile)), ImageCms.createProfile("sRGB"))
    pixels = image.load()
    dpi = data["dpi"] / 96
    errors = {}
    for key, expected in ink["icons"].items():
        x, y, width, _ = bounds(data, key)
        center = x + width / 2
        target = bytes.fromhex(expected["sRGB"])
        xs = range(max(0, round((center - 20 * scale) * dpi)), min(image.width, round((center + 20 * scale) * dpi)))
        ys = range(max(0, round((y + 4 * scale) * dpi)), min(image.height, round((y + 38 * scale) * dpi)))
        marked = [(px, py) for px in xs for py in ys if max(abs(a - b) for a, b in zip(pixels[px, py], target)) <= 12]
        if len(marked) < 4:
            errors[key + ".ink"] = {"expectedSRGB": expected["sRGB"], "matchingPixels": len(marked)}
            continue
        mx, my = zip(*marked)
        # The two renderers anti-alias vector edges at different pixel scales.
        for dimension, coordinates in (("width", mx), ("height", my)):
            extent = (max(coordinates) - min(coordinates) + 1) / (dpi * scale)
            if abs(extent - expected[dimension]) > 3:
                errors[key + "." + dimension] = {"expected": expected[dimension], "actual": round(extent, 2)}
    return errors


def check_discovery_selection(folder, width, scene, selected, ink):
    data = read(folder / (scene + ".json"))
    photo = folder / (scene + ".png")
    if data["scene"] != scene or data["feature"] != "DeviceDiscovery" or data["sha256"] != digest(photo) or data["rail"] != "refracted":
        raise ValueError("Missing native discovery selection evidence")
    dpi = data["dpi"] / 96
    scale = min(1, (width - 16) / (1280 - 16))
    with Image.open(photo) as image:
        rgb = image.convert("RGB")
        if rgb.size != tuple(data["frame"]):
            raise ValueError("Discovery mode frame dimensions changed")
        pixels = rgb.load()
        active = []
        for key, entry in ink["icons"].items():
            x, y, w, h = bounds(data, key)
            color = bytes.fromhex(entry["sRGB"])
            xs = range(max(0, round((x + w / 4) * dpi)), min(rgb.width, round((x + w * 3 / 4) * dpi)))
            ys = range(max(0, round((y + h - 6 * scale) * dpi)), min(rgb.height, round((y + h + 2 * scale) * dpi)))
            if xs and any(sum(max(abs(a-b) for a, b in zip(pixels[px, py], color)) <= 16 for px in xs) >= len(xs) * 0.8 for py in ys):
                active.append(key)
        if active != [selected]:
            raise ValueError(f"{scene} selected underline expected {selected}, observed {active}")


def check_workspace_actions(page, data, scale):
    expected = {
        "devices": {"Skybridge.Discovery.ScanToolbar": ("DeviceDiscoveryScan", ("ExtendedSearch", "ManualConnect", "scan", "Refresh"))},
        "transfers": {f"Skybridge.FileTransfer.{area}": ("FileTransfer", ("SelectFiles", "SelectFolder"))
                      for area in ("QuickPickers", "DropPickers")},
        "remote": {f"Skybridge.RemoteDesktop.{area}": ("RemoteDesktop", ("RecommendedConnect", "AdvancedConnect"))
                   for area in ("SessionChoices", "PreviewChoices")},
    }[page]
    issues = {}
    for group, (surface, keys) in expected.items():
        buttons = data.get("actionRows", {}).get(group, [])
        actual = [b["id"].removeprefix("WorkspaceAction." + surface + ".") for b in buttons]
        order = tuple("scan" if k in ("StartScan", "StopScan") else k for k in actual)
        if order != keys:
            issues[group] = {"expected": keys, "actual": actual}
            continue
        for button in buttons:
            rect = button.get("rect", [])
            if not button["named"] or len(rect) != 4 or min(rect[2:]) < 20 * scale:
                issues[button["id"]] = "Missing accessible label or clickable area"
    return issues


def dashboard_glass_edge(photo, label, scale):
    # The frozen wallpaper is teal at the first card. Its signed Mac rim
    # brightens green/blue; a separate white contour spikes the red channel.
    # Anchor to the real card label so the same probe follows native scaling.
    with Image.open(photo) as native:
        image = native.convert("RGB")
        if profile := native.info.get("icc_profile"):
            image = ImageCms.profileToProfile(image, ImageCms.ImageCmsProfile(BytesIO(profile)),
                                              ImageCms.createProfile("sRGB"))
    x, y = label[:2]
    length = max(1, round(3 * scale))
    readings = {}
    for side in ("top", "left"):
        if side == "top":
            lines = [(round(x+35*scale), a, round(x+115*scale), a+1)
                     for a in range(round(y-62*scale), round(y-33*scale))]
        else:
            lines = [(a, round(y-3*scale), a+1, round(y+12*scale))
                     for a in range(round(x-26*scale), round(x-8*scale))]
        red = [ImageStat.Stat(image.crop(line)).median[0] for line in lines]
        readings[side] = max(red[i] - max(red[i-length], red[i+length])
                             for i in range(length, len(red)-length))
    return readings


def check_topbar(data, width, scale):
    # The signed Mac shows three 200 x 24 pt measurements, an intrinsic
    # connection label, a 32 pt bell and the trailing brush/menu on one line.
    names = ("headerIp", "headerSpeed", "headerLatency", "headerConnection", "headerBell", "headerTheme")
    boxes = [bounds(data, key) for key in names]
    result = {}
    centers = [y + h / 2 for _, y, _, h in boxes]
    for i, (key, (x, y, w, h)) in enumerate(zip(names, boxes)):
        if abs(centers[i] - centers[0]) > 2 * scale:
            result[key + ".row"] = centers[i]
        if i < 3 and (abs(w / scale - 200) > 2 or abs(h / scale - 24) > 2):
            result[key + ".size"] = [w, h]
        if i:
            gap = (x - boxes[i-1][0] - boxes[i-1][2]) / scale
            if abs(gap - (8, 8, 8, 12, 10)[i-1]) > 2:
                result[key + ".gap"] = gap
    if abs(boxes[4][2] / scale - 32) > 2 or abs(boxes[4][3] / scale - 32) > 2:
        result["headerBell.size"] = boxes[4][2:]
    if abs(boxes[5][2] / scale - 36) > 2 or abs(boxes[5][3] / scale - 32) > 2:
        result["headerTheme.size"] = boxes[5][2:]
    # The Win32 resizable window can reserve up to eight additional native DIPs.
    trailing = width - boxes[-1][0] - boxes[-1][2]
    if not 22 * scale <= trailing <= 26 * scale + 8:
        result["topbar.trailing"] = trailing
    if not 80 * scale <= centers[0] <= 90 * scale + 2:
        result["topbar.centerY"] = centers[0]
    return result


def compare(folder, width, scene, reference):
    data = read(folder / f"{scene}.json")
    photo = folder / f"{scene}.png"
    problems = {}
    page = "settings" if scene.startswith("settings") else scene
    if (data["scene"] != scene or data["feature"] != FEATURES[page] or data["theme"] != "custom"
            or data["sha256"] != digest(photo)):
        raise ValueError(f"{scene}: inconsistent native evidence")
    dpi = data["dpi"] / 96
    with Image.open(photo) as image:
        if image.size != tuple(data["frame"]) or dpi <= 0:
            raise ValueError(f"{scene}: invalid screenshot bounds")
        width_dip, height_dip = (n / dpi for n in image.size)
        if abs(width_dip - width) > 2 or abs(height_dip - SIZES[width]) > 2:
            raise ValueError(f"{scene}: wrong HWND size")
        if min(ImageStat.Stat(image.convert("RGB").resize((64, 64))).stddev) < 8:
            raise ValueError(f"{scene}: empty or unpainted screenshot")
    nav_reference = read(Path(__file__).with_name("signed-mac-workspace-content.json"))
    size_key = str(max(width, 1280))
    nav = nav_reference["sidebarSelection"][size_key]
    if (nav_reference["signedMacCDHash"] != reference["mac"]["CDHash"] or
            nav["sourceSHA256"][page] != reference["windows"][size_key]["scenes"][page]["imageSHA256"]):
        raise ValueError("Navigation ink is tied to a different signed Mac capture")
    scale = min(1, (width - 16) / (1280 - 16))
    if scene in ("dashboard", "transfers"):
        problems.update(check_topbar(data, width, scale))
    if page == "dashboard":
        label = [v * dpi for v in bounds(data, "metric0")]
        peaks = dashboard_glass_edge(photo, label, scale * dpi)
        if max(peaks.values()) > 12:
            problems["dashboard.glass.whiteOutline"] = peaks
    # WinUI can report a transient double-height list item immediately after resizing.
    # Sample the same signed-Mac interior coordinates, including its measured row pitch.
    sample_x = 8 + (nav["sampleX"] - 8) * scale
    sample_y = 1 + (nav["firstRowY"] + list(FEATURES).index(page) * nav["rowStep"] - 1) * scale
    x, y, w, h = bounds(data, "selectedNavigation")
    if not (x <= sample_x <= x + w and y <= sample_y <= y + h):
        problems["selectedNavigation.position"] = [x,y,w,h]
    with Image.open(photo) as img:
        patch = img.convert("RGB").crop(tuple(round(v * dpi) for v in
            (sample_x - 5 * scale, sample_y - 5 * scale, sample_x + 5 * scale, sample_y + 5 * scale)))
        extrema = patch.getextrema()
        if any(max(abs(lo-target), abs(hi-target)) > 6 for (lo,hi), target in zip(extrema, nav["sRGB"])):
            problems["selectedNavigation.color"] = {"expected": nav["sRGB"], "channelRanges": extrema}
    if page == "settings":
        selection = CATEGORIES.index(scene[9:]) if scene.startswith("settings-") else 0
        if data["selectedCategory"] != selection:
            raise ValueError(f"{scene}: wrong settings category")
    if page in ("devices", "transfers") and data["rail"] != "refracted":
        problems["glass"] = {"expected": "refracted", "actual": data["rail"]}
    # Native resize frames remain physical. Only their client content is uniformly scaled.
    if page == "devices":
        ink = read(Path(__file__).with_name("signed-mac-discovery-ink.json"))
        for size in ("1280", "1440"):
            if (ink["signedMacCDHash"] != reference["mac"]["CDHash"] or
                    ink["sourceDeviceScreenshots"][size] != reference["windows"][size]["scenes"]["devices"]["imageSHA256"]):
                raise ValueError("Discovery glyph reference does not match the signed Mac photos.")
        problems.update(check_discovery_ink(photo, data, scale, ink))
    ref_width = str(max(width, 1280))
    mac_scene = reference["windows"][ref_width]["scenes"][scene]
    expected = dict(mac_scene["anchors"])
    if page in ("devices", "transfers", "remote"):
        content = read(Path(__file__).with_name("signed-mac-workspace-content.json"))
        native = content["windows"][ref_width][scene]
        if content["signedMacCDHash"] != reference["mac"]["CDHash"] or native["sourceSHA256"] != mac_scene["imageSHA256"]:
            raise ValueError(f"{scene}: content bounds belong to another signed product")
        expected.update(native["anchors"])
        problems.update(check_workspace_actions(page, data, scale))


    def check(key, val, target, tolerance):
        if abs(val - target) > tolerance:
            problems[key] = {"expected": round(target, 2), "actual": round(val, 2), "tolerance": tolerance}

    for key, ref in expected.items():
        try:
            actual = bounds(data, key)
        except ValueError as exc:
            problems[key] = str(exc)
            continue
        x, y, w, h = actual
        if x < 0 or y < 0 or x + w > width_dip + 1 or y + h > height_dip + 1:
            problems[key + ".visible"] = actual
        target = [8 + (ref[0] - 8) * scale, 1 + (ref[1] - 1) * scale, ref[2] * scale, ref[3] * scale]
        # Native text can have different advances in Segoe UI and San Francisco. Compare the
        # baseline's leading/top edges; compare all four edges of interactive controls.
        button = key.startswith(("tab", "mode", "category"))
        symbol = key == "dropSymbol"
        if symbol:
            check(key + ".cx", x + w / 2, target[0] + target[2] / 2, 10 * scale)
        else:
            check(key + ".x", x, target[0], (7 if button else 12) * scale)
        check(key + ".y", y, target[1], (7 if button else 12) * scale)
        if button or symbol:
            check(key + ".width", w, target[2], 7 * scale)
            check(key + ".height", h, target[3], 7 * scale)
    if page == "transfers":
        try:
            left, right, drop = (bounds(data, key) for key in ("tab0", "tab1", "drop"))
            check("tab1.aligned", right[1], left[1], 2 * scale)
            check("tab1.contiguous", right[0], left[0] + left[2], 2 * scale)
            if min(drop[2:]) < 45 * scale or drop[1] < left[1] + left[3] - 1:
                problems["drop.order"] = drop
        except ValueError as exc:
            problems["drop.order"] = str(exc)
    if page == "monitoring":
        try:
            # Offscreen WinUI text need not have a bounding rectangle. Prove the order
            # through the visible live panel, a real wheel scroll to its named diagnostic
            # action, and a return to the original heading in the same window.
            last = bounds(data, "metric5")
            if data["bounds"].get("diagnostics") and bounds(data, "diagnostics")[1] <= last[1] + last[3]:
                problems["diagnostics.order"] = "diagnostics precede the real-time overview"
            scroll = read(folder / "monitor-scroll.json")
            if (scroll["initiallyVisible"] or not scroll["revealed"] or not scroll["actionVisible"]
                    or not scroll["restored"] or scroll["wheelNotches"] <= 0
                    or not (folder / "monitor-diagnostics.png").is_file()):
                problems["diagnostics.scroll"] = scroll
        except (OSError, ValueError, KeyError) as exc:
            problems["diagnostics.order"] = str(exc)
    return problems


def check_distinct_settings(folder, width):
    """The detail pane must actually repaint when the native category selection changes."""
    scale = (width - 16) / 1264 if width < 1280 else 1
    counts = {}
    panes = {}
    for key in CATEGORIES:
        row = read(folder / f"settings-{key}.json")
        dpi = row["dpi"] / 96
        left = (8 + (590 - 8) * scale) * dpi
        top = (1 + (240 - 1) * scale) * dpi
        with Image.open(folder / f"settings-{key}.png") as frame:
            region = (int(left), int(top), int(frame.width - 90 * scale * dpi), int(frame.height - 50 * scale * dpi))
            panes[key] = frame.crop(region).convert("L")
    for i, first in enumerate(CATEGORIES):
        for second in CATEGORIES[i + 1:]:
            delta = ImageChops.difference(panes[first], panes[second])
            changed = sum(delta.histogram()[12:])
            if changed < 0.005 * delta.width * delta.height:
                counts[first + "/" + second] = changed
    return counts


def negative_witness(folder, baseline, reference):
    """Require both specified control displacements in the separately rendered build."""
    width = 1280
    failed = compare(folder / str(width), width, "transfers", reference)
    if set(failed) != {"tab1.y", "tab1.aligned", "headerTheme.row"}:
        raise ValueError(f"Unexpected result for the displaced History and appearance buttons: {failed}")
    a, b = (read(p / "1280/transfers.json") for p in (baseline, folder))
    source, mutated = (read(p / "product.json") for p in (baseline, folder))
    if (not mutated["negative"] or source["negative"] or source["commit"] != mutated["commit"] or
            source["backgroundSHA256"] != mutated["backgroundSHA256"] or
            source["bundleSHA256"] == mutated["bundleSHA256"]):
        raise ValueError("Counterexample must be a distinct build from the same commit and wallpaper")
    for key in ("tab0", "drop", "dropSymbol"):
        if any(abs(x - y) > 1 for x, y in zip(bounds(a, key), bounds(b, key))):
            raise ValueError("Unrelated geometry changed in the counterexample: " + key)
    before, after = (bounds(d, "tab1") for d in (a, b))
    if abs((after[1] - before[1]) - 36) > 1:
        raise ValueError("Rendered history displacement differs from the injected 36 DIPs")
    with Image.open(baseline / "1280/transfers.png") as im1, Image.open(folder / "1280/transfers.png") as im2:
        x, y, w, h = before
        ratio = a["dpi"] / 96
        rect = tuple(round(n * ratio) for n in (x, y, x + w, y + h + 36))
        delta = ImageChops.difference(im1.convert("RGB").crop(rect), im2.convert("RGB").crop(rect))
        count = sum(n for d, n in enumerate(delta.convert("L").histogram()) if d >= 12)
        if count < 80:
            raise ValueError("The two native photos do not show the moved History button")
        old_theme, new_theme = (bounds(d, "headerTheme") for d in (a, b))
        if abs(new_theme[1] - old_theme[1] + 32) > 1 or bounds(a, "headerBell") != bounds(b, "headerBell"):
            raise ValueError("Appearance did not move up 32 DIPs independently of the bell")
        tx, ty, tw, th = old_theme
        region = tuple(round(v * ratio) for v in (tx, ty - 32, tx + tw, ty + th))
        delta = ImageChops.difference(im1.convert("RGB").crop(region), im2.convert("RGB").crop(region))
        theme_pixels = sum(n for d, n in enumerate(delta.convert("L").histogram()) if d >= 12)
        if theme_pixels < 30:
            raise ValueError("The native photos do not show the displaced appearance button")
    return {"rejected": sorted(failed), "deltaY": after[1] - before[1], "changedPixels": count,
            "themeDeltaY": new_theme[1] - old_theme[1], "themeChangedPixels": theme_pixels}


def main():
    a = argparse.ArgumentParser(description=__doc__)
    a.add_argument("positive", type=Path)
    a.add_argument("--negative", type=Path)
    a.add_argument("--report", required=True, type=Path)
    args = a.parse_args()
    root = Path(__file__).resolve().parent
    reference = read(root / "signed-mac.json")
    product = read(args.positive / "product.json")
    if (not product["commit"] or product["negative"] or digest(root / "background.png") != reference["backgroundSHA256"]
            or product["backgroundSHA256"] != reference["backgroundSHA256"]):
        raise ValueError("Positive product provenance mismatch")
    report = {"product": product, "mac": reference["mac"], "failures": {}, "scenes": {}}
    for width in SIZES:
        folder = args.positive / str(width)
        for scene in SCENES:
            key = f"{width}/{scene}"
            try:
                errors = compare(folder, width, scene, reference)
                report["scenes"][key] = read(folder / (scene + ".json"))["sha256"]
            except (OSError, ValueError, KeyError) as exc:
                errors = {"capture": str(exc)}
            if errors:
                report["failures"][key] = errors
        for scene, selected in (("devices", "mode1"), ("devices-code", "mode4"), ("devices-qr", "mode2")):
            try:
                check_discovery_selection(folder, width, scene, selected, read(root / "signed-mac-discovery-ink.json"))
            except (OSError, ValueError, KeyError) as exc:
                report["failures"][f"{width}/{scene}/selection"] = str(exc)
        try:
            clicks = read(folder / "tab-clicks.json")
            if [(r["button"], r["visible"], r["insetPixels"], r["firstClick"]) for r in clicks] != [
                    ("Skybridge.FileTransfer.Tab.History", "Skybridge.FileTransfer.HistoryHeading", 9, True),
                    ("Skybridge.FileTransfer.Tab.Transfer", "Skybridge.FileTransfer.DropSymbol", 9, True)]:
                raise ValueError("Unexpected physical tab selections")
        except (OSError, ValueError, KeyError) as exc:
            report["failures"][f"{width}/transfer-tab-clicks"] = str(exc)
        if all(f"{width}/settings-{cat}" in report["scenes"] for cat in CATEGORIES):
            duplicate = check_distinct_settings(folder, width)
            if duplicate:
                report["failures"][f"{width}/settings-photo-selection"] = duplicate
    if args.negative:
        try:
            report["counterexample"] = negative_witness(args.negative, args.positive, reference)
        except (OSError, ValueError, KeyError) as exc:
            report["failures"]["counterexample"] = str(exc)
    args.report.parent.mkdir(exist_ok=True, parents=True)
    args.report.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    for key, failure in report["failures"].items():
        print(key, failure)
    print(f"{len(report['scenes'])} native photos, {len(report['failures'])} failed scenes or controls")
    raise SystemExit(bool(report["failures"]))


if __name__ == "__main__":
    main()
