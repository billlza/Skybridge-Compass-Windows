"""Project native AX bounds from the signed Mac capture. Never export account or device text."""
import argparse
import hashlib
import json
import plistlib
import subprocess
from pathlib import Path

SIZES = ((1280, 772), (1440, 820))
CATEGORIES = ("general", "network", "device", "transfers", "remote", "monitoring", "security", "advanced")
PAGES = ("dashboard", "devices", "usb", "transfers", "remote", "monitoring", "settings")
SCENES = (*PAGES, *("settings-" + key for key in CATEGORIES))
CATEGORY_LABELS = ("通用","网络","设备","文件传输","远程桌面","系统监控","权限","高级")

def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def project(scene, rows):
    anchors = {}
    def find(key, role, labels, within=lambda r: r[0] > 300 and r[1] > 118):
        candidates = [n["rect"] for n in rows if n["role"] == role and n.get("rect")
                      and n["rect"][2] > 0 and n["rect"][3] > 0 and within(n["rect"])
                      and labels.intersection({n["name"],n["desc"],n["text"],n.get("id")})]
        if len(candidates) != 1: raise ValueError((scene,key,len(candidates)))
        anchors[key] = candidates[0]
    if scene == "dashboard":
        for i,title in enumerate(("在线设备","远程会话","传输任务","系统状态")):
            find("metric"+str(i),"AXStaticText",{title},lambda r:r[0]>300 and 147<r[1]<240)
    elif scene == "devices":
        for i,title in enumerate(("账号设备","近距扫描","扫码连接","iCloud","智能连接码")):
            find("mode"+str(i),"AXButton",{title},lambda r:r[0]>300 and 118<r[1]<230)
    elif scene == "usb":
        find("title","AXStaticText",{"USB 管理"})
        for i,title in enumerate(("MFi 认证","Android 设备","存储设备","设备总数")):
            find("metric"+str(i),"AXStaticText",{title},lambda r:r[0]>300 and 240<r[1]<350)
    elif scene == "transfers":
        for i,title in enumerate(("传输","历史")): find("tab"+str(i),"AXButton",{title})
        find("dropSymbol","AXImage",{"plus.circle.dashed","plus.circle"})
    elif scene == "remote":
        find("active","AXStaticText",{"Active Sessions"})
        find("preview","AXStaticText",{"Preview"})
    elif scene == "monitoring":
        find("title","AXStaticText",{"实时监控","Live Snapshot"})
        for i,title in enumerate(("CPU","已用内存","磁盘占用","网络吞吐量","GPU","系统热压力")):
            find("metric"+str(i),"AXStaticText",{title},lambda r:r[0]>330 and 310<r[1]<630)
    else:
        find("toolbarTitle", "AXStaticText", {"设置"}, lambda r: 350 < r[0] < 420 and 145 < r[1] < 185)
        find("navigationHeading", "AXStaticText", {"设置"}, lambda r: 320 < r[0] < 355 and 200 < r[1] < 244)
        category = scene.removeprefix("settings-") if scene!="settings" else "general"
        for i,title in enumerate(CATEGORY_LABELS):
            ns=[n for n in rows if n["role"]=="AXStaticText" and n.get("rect") and 308<n["rect"][0]<525 and 240<n["rect"][1]<560 and (n["text"] or n["name"])==title]
            if len(ns)!=1:raise ValueError((scene,title,len(ns)))
            row=ns[0]
            while row["p"]>=0 and row["role"]!="AXRow":row=rows[row["p"]]
            if row["role"]!="AXRow" or bool(row.get("selected"))!=(category==CATEGORIES[i]):raise ValueError((scene,title,"selection"))
            anchors["category"+str(i)]=row["rect"]
        heads=sorted((n for n in rows if n["role"]=="AXHeading" and n.get("rect") and n["rect"][0]>550 and n["rect"][1]>175),key=lambda n:n["rect"][1])
        if not heads:raise ValueError((scene,"settings section heading"))
        anchors["firstGroup"]=heads[0]["rect"]
    return anchors

def main():
    a=argparse.ArgumentParser(description=__doc__)
    for key in ("app","captures","background","output"):a.add_argument("--"+key,type=Path,required=True)
    args=a.parse_args()
    receipt=json.loads((args.captures/"mac-capture-result.json").read_bytes())
    subprocess.run(["codesign","--verify","--deep","--strict",args.app],check=True)
    sig=subprocess.run(["codesign","-dvvv",args.app],check=True,stderr=subprocess.PIPE,text=True).stderr.splitlines()
    signed={k: next(s.split("=",1)[1] for s in sig if s.startswith(k+"=")) for k in ("CDHash","Identifier","TeamIdentifier")}
    if signed!=receipt["signature"] or signed["Identifier"]!="com.skybridge.compass.pro" or receipt["wallpaperSHA256"]!=digest(args.background):
        raise ValueError("Signed product or wallpaper differs from the capture")
    info=plistlib.loads((args.app/"Contents/Info.plist").read_bytes())
    result={"schema":1,"mac":dict(signed,build=info["CFBundleVersion"]),"backgroundSHA256":digest(args.background),"windows":{}}
    for width,height in SIZES:
        folder=args.captures/f"mac-{width}"; inventory=json.loads((folder/"inventory.json").read_bytes())
        if len(inventory)!=len(SCENES) or {x["id"] for x in inventory}!=set(SCENES):raise ValueError("Incomplete Mac scenes")
        scenes={}
        for item in inventory:
            name=item["id"];ax=json.loads((folder/(name+".json")).read_bytes())
            if ax["frame"]!=[width,height] or item["window"]!=ax["frame"] or digest(folder/(name+".png"))!=item["sha256"]:
                raise ValueError((name,"Mac frame provenance"))
            scenes[name]={"imageSHA256":item["sha256"],"anchors":project(name,ax["nodes"])}
        result["windows"][str(width)]={"size":[width,height],"scenes":scenes}
    args.output.write_text(json.dumps(result,indent=2,sort_keys=True)+"\n")
if __name__=="__main__": main()
