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
    for page in range((n**3+39)//40):
        with Image.open(args.captures / f"{name}-{page}.png") as image:
            width,height=image.size
            if width/1280 != height/750:
                raise ValueError("The native material chart was stretched")
            # Crop before ICC conversion. The center of each uniform tile is separated
            # from its neighbors by at least 75 logical points of the same color.
            samples=Image.new("RGB",(8,5))
            for j in range(40):
                x=(2*(j%8)+1)*width//16
                y=(2*(j//8)+1)*height//10
                samples.putpixel((j%8,j//8),image.getpixel((x,y))[:3])
            profile=BytesIO(image.info["icc_profile"])
            colors=ImageCms.profileToProfile(samples,profile,target).convert("RGB")
        for j in range(40):
            i=page*40+j
            if i>=n**3:break
            r,g,b=i%n,i//n%n,i//(n*n)
            offset=4*((mode*n+g)*n*n+b*n+r)
            atlas[offset:offset+4]=bytes((*colors.getpixel((j%8,j//8)),255))
args.output.write_bytes(atlas)
