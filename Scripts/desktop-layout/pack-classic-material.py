"""Pack the native Classic ultra-thin material response over an independent Display P3 color cube."""
import argparse
from io import BytesIO
from pathlib import Path
from PIL import Image, ImageCms

parser = argparse.ArgumentParser()
parser.add_argument("captures", type=Path)
parser.add_argument("output", type=Path)
args = parser.parse_args()
n = 17
atlas = bytearray(n*n*n*2*4)
target = ImageCms.getOpenProfile("/System/Library/ColorSync/Profiles/Display P3.icc")
for mode, name in enumerate(["light", "dark"]):
    for b in range(n):
        with Image.open(args.captures / f"{name}-{b}.png") as image:
            width,height=image.size
            if width/1444 != height/798:
                raise ValueError("The native material chart was stretched")
            samples=Image.new("RGB",(n,n))
            for g in range(n):
                for r in range(n):
                    x=(2*r+3)*width//38
                    y=(2*g+3)*height//38
                    samples.putpixel((r,g),image.getpixel((x,y))[:3])
            colors=ImageCms.profileToProfile(samples,BytesIO(image.info["icc_profile"]),target).convert("RGB")
        for g in range(n):
            for r in range(n):
                offset=4*((mode*n+g)*n*n+b*n+r)
                atlas[offset:offset+4]=bytes((*colors.getpixel((r,g)),255))
args.output.write_bytes(atlas)
