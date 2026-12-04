"""Measure public wallpaper pixels only, using the original fixed-time SwiftUI window captures."""
from io import BytesIO
from pathlib import Path
import argparse
import gzip
import hashlib
import json

from PIL import Image, ImageCms, ImageFilter

parser = argparse.ArgumentParser()
parser.add_argument("capture", type=Path)
parser.add_argument("output", type=Path)
args = parser.parse_args()
cols, rows = 64, 40
source = json.loads((args.capture / "source.json").read_text())
result = {**source, "columns": cols, "rows": rows, "frames": []}
for width, height in [(1280, 772), (1440, 820)]:
    for time in [25, 200, 640]:
        for mode in range(1, 5):
            name = f"m{mode}-w{width}-t{time}.png"
            data = (args.capture / name).read_bytes()
            image = Image.open(BytesIO(data))
            if image.width / width != image.height / height or not image.info.get("icc_profile"):
                raise ValueError(f"Invalid native render dimensions or missing display profile for {name}")
            srgb = ImageCms.profileToProfile(image.convert("RGB"), BytesIO(image.info["icc_profile"]), ImageCms.createProfile("sRGB")).convert("RGB")
            logical = srgb.resize((width, height), Image.Resampling.BOX)
            pixels = logical.load()
            # Exact, nonoverlapping logical cells in both implementations. Preserve the entire periphery.
            samples = bytearray()
            for row in range(rows):
                top, bottom = row * height // rows, (row + 1) * height // rows
                for column in range(cols):
                    left, right = column * width // cols, (column + 1) * width // cols
                    count = (bottom-top)*(right-left)
                    rgb = [0, 0, 0]
                    for y in range(top, bottom):
                        for x in range(left, right):
                            a,b,c=pixels[x,y]
                            rgb[0]+=a; rgb[1]+=b; rgb[2]+=c
                    samples.extend((v + count//2)//count for v in rgb)
            # Pin point-like stars separately from the background averages. Choose the sharpest
            # positive spot per spatial sector from the independent Mac image. A broad glow cannot pass.
            probes = []
            if mode != 4:
                bright = logical.convert("L")
                smooth = bright.filter(ImageFilter.GaussianBlur(3))
                from PIL import ImageChops
                peaks = ImageChops.subtract(bright,smooth)
                for by in range(3):
                    for bx in range(4):
                        x0 = bx*width//4+8
                        y0 = by*height//3+8
                        region = peaks.crop((x0,y0,(bx+1)*width//4-8,(by+1)*height//3-8))
                        _,hi=region.getextrema()
                        if hi<32:continue
                        pos=region.tobytes().index(hi)
                        probes.append([x0+pos%region.width,y0+pos//region.width,hi])
            result["frames"].append({"theme": mode, "width": width, "height": height, "time": time/100,
                                     "referencePNG": hashlib.sha256(data).hexdigest(),
                                     "meanRGB": samples.hex(), "stars": probes})
with args.output.open("xb") as output:
    output.write(gzip.compress(json.dumps(result, separators=(",",":")).encode(),mtime=0))
