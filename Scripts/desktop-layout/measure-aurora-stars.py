"""Read the native small-star light against nearby sky, including stars on sector boundaries."""
import json
from io import BytesIO
from pathlib import Path
import sys
from PIL import Image, ImageCms

source, output = map(Path, sys.argv[1:])
frames = []
for file in sorted(source.glob("m3-w*-t*.png")):
    _,width,time = file.stem.split("-")
    width=int(width[1:]); time=int(time[1:])/100
    height=772 if width==1280 else 820
    im=Image.open(file)
    rgb=ImageCms.profileToProfile(im.convert("RGB"),BytesIO(im.info["icc_profile"]),ImageCms.createProfile("sRGB"))
    lum=rgb.resize((width,height),Image.Resampling.BOX).convert("L")
    stars=[]
    for i in range(50):
        state=(i*100*6364136223846793005+1)%(1<<64)
        x=int(width*state/((1<<64)-1))
        state=(state*6364136223846793005+1)%(1<<64)
        y=int(height*.6*state/((1<<64)-1))
        peak,cx,cy=max((lum.getpixel((xx,yy)),xx,yy) for yy in range(y,min(y+3,height)) for xx in range(x,min(x+3,width)))
        # Points near x=0 are real. Use a symmetric vertical reference in that case.
        if cy<6 or cy>=height-6:continue
        bg=(lum.getpixel((cx,cy-5))+lum.getpixel((cx,cy+5)))/2
        if peak-bg>=32:stars.append([cx,cy,round(peak-bg)])
    if len(stars)<12:raise ValueError(f"Too few genuine native stars in {file.name}")
    frames.append(dict(width=width,time=time,stars=stars))
if len(frames)!=6:raise ValueError("Six native aurora frames required")
with output.open("x") as f:json.dump(frames,f,separators=(",",":"))
