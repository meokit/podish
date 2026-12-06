#!/usr/bin/env python3
"""Summarize actual normal WebGPU Inspector render state offline."""
import argparse
import json
from pathlib import Path
import re

from webgpu_inspector_capture import capture_metadata


def ref(value):
    return str(value["__id"]) if isinstance(value,dict) and "__id" in value else None


def referenced_textures(value,objects):
    """Resolve actual texture-view refs inside a bind group or attachment."""
    out=set()
    if isinstance(value,list):
        for v in value: out.update(referenced_textures(v,objects))
    elif isinstance(value,dict):
        if ref(value):
            obj=objects.get(ref(value),{})
            if obj.get("type")=="Texture":
                out.add(ref(value))
            elif obj.get("type")=="TextureView":
                texture=ref(obj.get("texture"))
                if texture: out.add(texture)
        else:
            for v in value.values(): out.update(referenced_textures(v,objects))
    return out


def render_passes(meta):
    objects=meta["objects"]
    passes=[]
    active={}
    for ordinal,command in enumerate(meta["commands"]):
        method=command["method"]
        args=command.get("args",[])
        key=str(command.get("object"))
        if method=="beginRenderPass":
            desc=args[0]
            p={
                "begin_ordinal":ordinal,
                "begin_command":command.get("commandId",command.get("index")),
                "attachments":[{"texture_ids":sorted(referenced_textures(a.get("view"),objects)),
                                "resolve_texture_ids":sorted(referenced_textures(a.get("resolveTarget"),objects)),
                                "load":a.get("loadOp"),"store":a.get("storeOp"),"clear":a.get("clearValue")}
                               for a in desc.get("colorAttachments",[]) if a],
                "draws":[],"state":{"pipeline":None,"viewport":None,"scissor":None,"bind_groups":{}}}
            passes.append(p)
            active[str(command["result"])]=p
            continue
        if key not in active: continue
        p=active[key];state=p["state"]
        if method=="end":
            active.pop(key)
            continue
        if method=="setPipeline":
            state["pipeline"]=ref(args[0])
        elif method in ("setViewport","setScissorRect"):
            state["viewport" if method=="setViewport" else "scissor"]=args
        elif method=="setBindGroup":
            group=ref(args[1]);state["bind_groups"][str(args[0])]=group
        elif method.startswith("draw"):
            pipeline=objects.get(state["pipeline"],{}).get("descriptor",{})
            fragment=pipeline.get("fragment",{})
            texture_ids=set()
            for group in state["bind_groups"].values():
                texture_ids.update(referenced_textures(objects.get(group,{}).get("descriptor",{}),objects))
            p["draws"].append({"ordinal":ordinal,"command":command.get("commandId",command.get("index")),"method":method,
                               "args":args,"pipeline":state["pipeline"],
                               "fragment_shader":ref(fragment.get("module")),
                               "targets":fragment.get("targets",[]),"viewport":state["viewport"],
                               "scissor":state["scissor"],"texture_ids":sorted(texture_ids),
                               "depth_stencil":pipeline.get("depthStencil")})
    return [{k:v for k,v in p.items() if k!="state"} for p in passes]


def texture_samples(path,meta):
    """Read only few known diagnostic pixels; payload bytes aren't modified."""
    table=meta["payloadTable"]
    samples=[]
    with path.open("rb") as source:
        header=source.readline(128).split()
        # WGPUCAP v1 aligns its binary section to 8 bytes after JSON.
        start=(source.tell()+int(header[2])+7)//8*8
        for key,obj in meta["objects"].items():
            if obj.get("type")!="Texture" or obj.get("format") not in ("rgba8unorm","bgra8unorm"):
                continue
            w,h=obj.get("width"),obj.get("height")
            if not isinstance(w,int) or not isinstance(h,int) or not (w>0 and h>0):
                continue
            if (w,h)==(540,320):
                points=[[16,160],[16,159],[167,192],[167,127],[368,192],[368,127],
                        [27,224],[27,95],[513,224],[513,95]]
            elif (w,h) in ((173,129),(181,131),(96,64)):
                points=[[w//2,h//2],[0,0]]
            else:
                continue
            row_pitch=(w*4+255)//256*256
            for data in obj.get("passData",[])+obj.get("mipData",[]):
                if data.get("mipLevel")!=0 or "__payloadId" not in data: continue
                index=data["__payloadId"]
                if not isinstance(index,int) or not 0<=index<len(table): continue
                if not table[index]: continue
                offset,length=table[index]
                if length<row_pitch*(h-1)+w*4 or offset<0 or start+offset+length>path.stat().st_size:
                    continue
                colors=[]
                for x,y in points:
                    source.seek(start+offset+y*row_pitch+x*4)
                    rgba=list(source.read(4))
                    if obj["format"]=="bgra8unorm": rgba[0],rgba[2]=rgba[2],rgba[0]
                    colors.append(rgba)
                samples.append({"texture_id":key,"label":obj.get("label"),"width":w,"height":h,
                                "inspector_pass_id":data.get("passId"),"payload_id":index,
                                "points":points,"rgba":colors,
                                "tagged_background":all(v==[19,43,79,255] for v in colors[:2]) if w==540 else None})
    return samples


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("capture",type=Path)
    p.add_argument("--out",type=Path,required=True)
    a=p.parse_args()
    meta=capture_metadata(a.capture)
    labels={key:{"label":obj.get("label"),"size":[obj.get("width"),obj.get("height")],
                   "format":obj.get("format")} for key,obj in meta["objects"].items()
            if obj.get("type")=="Texture"}
    report={"texture_labels":labels,"render_passes":render_passes(meta),
            "texture_samples":texture_samples(a.capture,meta),"validation_errors":meta.get("validationErrors",[])}
    with a.out.open("x") as stream: json.dump(report,stream,indent=2);stream.write("\n")


if __name__=="__main__":main()
