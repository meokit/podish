"""Mechanical Android system-dialog interaction, not visual or gameplay QA."""
import re
import xml.etree.ElementTree as ET

def immersive_ok_target(xml, width, height):
    # Android 13 framework immersive_mode_cling.xml uses android:id/ok.
    # Accept exactly one visible/in-bounds, enabled clickable system button.
    try:
        tree=ET.fromstring(xml)
    except ET.ParseError:
        return None
    candidates=[]
    for node in tree.iter("node"):
        a=node.attrib
        if (a.get("resource-id")!="android:id/ok" or a.get("package")!="android"
                or a.get("class")!="android.widget.Button" or a.get("enabled")!="true"
                or a.get("clickable")!="true"):
            continue
        m=re.fullmatch(r"\[(\d+),(\d+)\]\[(\d+),(\d+)\]",a.get("bounds",""))
        if not m:
            continue
        x1,y1,x2,y2=map(int,m.groups())
        if 0<=x1<x2<=width and 0<=y1<y2<=height:
            candidates.append(((x1+x2)//2,(y1+y2)//2))
    return candidates[0] if len(candidates)==1 else None
