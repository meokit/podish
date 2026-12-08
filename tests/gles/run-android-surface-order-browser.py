#!/usr/bin/env python3
"""Compare genuine below-window and on-top SurfaceViews and normal button input."""
import argparse
import importlib.util
import json
from pathlib import Path
import re
import sys
import time

HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE.parent/"android/games"))
from browser_launch import browser
from browser_geometry import BROWSER_WIDTH, BROWSER_HEIGHT, BROWSER_SIZE, browser_guest_geometry
from run import digest, write_json
from android_probe_apk import build_probe
from webgpu_inspector_capture import prepare_capture,save_capture,capture_summary
spec=importlib.util.spec_from_file_location("lifecycle_browser",HERE/"run-android-frame-lifecycle-browser.py")
lifecycle=importlib.util.module_from_spec(spec);spec.loader.exec_module(lifecycle)
PKG="org.podish.tests.surfaceorder"
ACT=PKG+".AndroidSurfaceOrderProbe"

GUEST='''#!/system/bin/sh
exec >/dev/kmsg 2>&1
PACKAGE=org.podish.tests.surfaceorder
emit() { echo "GAME_ADMISSION $*"; }
logs() { timeout 8 logcat -d -v raw -s PodishSurfaceOrder:V; }
dump_app() {
    emit "APP_LOG_BEGIN=$1"
    logs | while IFS= read -r line; do emit "APP $line"; done
    emit "APP_LOG_END=$1"
}
fail() { emit "BLOCKED $*"; dump_app final; emit DONE; exit 1; }
focus() {
    timeout 8 dumpsys window | grep -F mCurrentFocus | grep -F "$PACKAGE/" &&
    timeout 8 dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity' | grep -F "$PACKAGE/"
}
emit PROBE_STARTED
while :; do
    if [ "$(getprop sys.boot_completed)" = 1 ] &&
        timeout 8 service check package | grep -qx 'Service package: found' &&
        timeout 8 service check activity | grep -qx 'Service activity: found'; then
        emit BOOT_READY
        break
    fi
    sleep 2
done
emit INPUT_DEVICE_BEGIN
timeout 8 getevent -lp /dev/input/event2
timeout 8 dumpsys input | grep -F -A 10 'Podish Touchscreen' | head -40
emit INPUT_DEVICE_END
timeout 8 input keyevent KEYCODE_WAKEUP
timeout 8 wm dismiss-keyguard
timeout 90 pm install --user 0 /system/etc/podish-game.apk
rc=$?; emit INSTALL_RC=$rc
[ "$rc" = 0 ] || fail INSTALL
timeout 180 am start -W --user 0 -n "$PACKAGE/.AndroidSurfaceOrderProbe"
rc=$?; emit START_RC=$rc
[ "$rc" = 0 ] || fail START
ready=false
for i in $(seq 1 30); do
    raw="$(logs)"
    printf '%s\n' "$raw" | grep -F PROBE_FAIL && fail PRODUCER
    if printf '%s\n' "$raw" | grep -F 'VIEW_READY below' >/dev/null &&
       printf '%s\n' "$raw" | grep -F 'VIEW_READY above' >/dev/null; then
        ready=true;break
    fi
    sleep 2
done
$ready || fail PRODUCER
# Read actual geometry and layers; collect output even if focus is lost.
dump_app dual
timeout 15 dumpsys SurfaceFlinger | grep -F -B 3 -A 12 "$PACKAGE" | head -140 |
    while IFS= read -r line; do emit "SF_STATE $line"; done
emit CAPTURE_REQUEST=dual
sleep 10
focus || fail BUTTON_FOCUS
[ "$(wm size)" = 'Physical size: 540x320' ] || fail GEOMETRY
target="$(logs | grep -F BUTTON_TARGET | tail -1)"
set -- $target
[ "$1" = BUTTON_TARGET ] || fail TARGET
x=${2#x=};y=${3#y=}
case "$x" in ''|*[!0-9]*) fail TARGET_X ;; esac
case "$y" in ''|*[!0-9]*) fail TARGET_Y ;; esac
[ "$x" -lt 540 ] && [ "$y" -lt 320 ] || fail TARGET_BOUNDS
emit TOUCH_BEGIN $x $y
for i in $(seq 1 20); do
    raw="$(logs)"
    if printf '%s\n' "$raw" | grep -F BUTTON_DOWN >/dev/null &&
       printf '%s\n' "$raw" | grep -F BUTTON_UP >/dev/null &&
       printf '%s\n' "$raw" | grep -F BUTTON_CLICK >/dev/null; then
        emit TOUCH_DELIVERED
        dump_app touched
        emit CAPTURE_REQUEST=touched
        sleep 10
        emit COMPLETE
        emit DONE
        exit 0
    fi
    sleep 2
done
fail TOUCH_DELIVERY
'''


def instrument(root,cfg):
    lifecycle.instrument_display(root,cfg)
    path=root/"angle-webgpu-display.mjs"
    source=path.read_text()
    replacements=[
        ("    let probeDisplaySequence = 0;", """    let probeDisplaySequence = 0;
    const probeDimensions = new Set(['173x129','181x131']);
    const probeImages = new Set();
    function probeBuffer(id) { const b=buffers.get(id); return b && probeDimensions.has(`${b.width}x${b.height}`); }"""),
        ("            buffers.set(id, { width, height, handle, surface, source });",
         """            buffers.set(id, { width, height, handle, surface, source });
            if (probeBuffer(id)) console.info(`PROBE_BUFFER_CREATE id=${id} size=${width}x${height}`);"""),
        ("            if (op === 5)\n                return await this.present(id, completion) ? 0 : -2;",
         """            if (op === 5)
                return await this.present(id, completion) ? 0 : -2;
            if (op === 21 && probeBuffer(draw)) console.info(`PROBE_SURFACE_SUBMIT draw=${draw} ctx=${current}`);"""),
        ("                case 20:\n                    return angle._podish_angle_webgpu_image(buffers.get(args[0]).handle);",
         """                case 20: {
                    const image=angle._podish_angle_webgpu_image(buffers.get(args[0]).handle);
                    if (probeBuffer(args[0])) {
                        probeImages.add(image);
                        console.info(`PROBE_IMAGE_IMPORT buffer=${args[0]} image=${image} ctx=${current}`);
                    }
                    return image;
                }"""),
        ("                    if (op === 15 || op === 16) {",
         """                    if (op === 156 && probeBuffer(draw)) console.info(`PROBE_READBACK draw=${draw} ctx=${current}`);
                    if (op === 15 || op === 16) {
                        if (probeImages.has(args[1])) console.info(`PROBE_IMAGE_TARGET image=${args[1]} ctx=${current} target=${args[0]}`);"""),
    ]
    # Match the exact same diagnostic locations in both archived numeric
    # runtimes and the named contract. Do not relax the uniqueness gate.
    if "from './gles-contract.mjs'" in source:
        names = {
            "op === 5)": "op === BrowserGlesContract.DisplayPresentAsync)",
            "op === 21 &&": "op === PgOp.PG_FINISH_ANDROID_BUFFER &&",
            "case 20:": "case PgOp.PG_IMPORT_ANDROID_BUFFER:",
            "op === 15 || op === 16": "op === PgOp.PG_IMAGE_RENDERBUFFER || op === PgOp.PG_IMAGE_TEXTURE",
        }
        def named(text):
            for number, symbol in names.items():
                text = text.replace(number, symbol)
            return text
        replacements = [(named(old), named(new)) for old,new in replacements]
    for old,new in replacements:
        if source.count(old)!=1: raise ValueError("Display source changed; review layer diagnostic")
        source=source.replace(old,new)
    if cfg.get("inspector",{}).get("rearm_public_local_capture"):
        source=source.replace("probeImages.add(image);","""probeImages.add(image);
                        const targetBuffer=buffers.get(args[0]);
                        noteInspectorTargetImport(targetBuffer.width,targetBuffer.height);""")
    if cfg.get("sample_layer_colors"):
        # This separate, fresh synthetic trial is a few valid GPU copies
        # from known-size test textures, not a frame-timing measurement.
        source=source.replace(
            "    const probeImages = new Set();",
            """    const probeImages = new Set();
    const colorSamples = new Map();
    async function sampleProbeColor(id) {
        const b = buffers.get(id);
        if (!b || !probeImages.size || b.width !== 540 || b.height !== 320)
            return;
        const count = colorSamples.get(id) ?? 0;
        if (count >= 6 || (performance.now() - (b.lastProbeSample ?? -10000)) < 500)
            return;
        colorSamples.set(id, count + 1);
        b.lastProbeSample = performance.now();
        // Two Y orientations, below-view center, above-view center
        // and a background control. Root has a unique synthetic RGB tag.
        const points = [[16,160],[16,159],[167,192],[167,127],[368,192],[368,127]];
        const read = device.createBuffer({size: 256 * points.length,
            usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ});
        try {
            const commands = device.createCommandEncoder();
            points.forEach(([x,y],i) => commands.copyTextureToBuffer(
                {texture:b.texture,origin:[x,y,0]},
                {buffer:read,offset:i*256,bytesPerRow:256,rowsPerImage:1},
                [1,1,1]));
            device.queue.submit([commands.finish()]);
            await read.mapAsync(GPUMapMode.READ);
            const bytes = new Uint8Array(read.getMappedRange());
            const rgba = points.map((p,i) => Array.from(bytes.slice(i*256,i*256+4)));
            console.info(`PROBE_LAYER_COLORS id=${id} n=${count+1} points=${JSON.stringify(points)} rgba=${JSON.stringify(rgba)}`);
            read.unmap();
        } catch(e) {
            console.warn(`PROBE_LAYER_SAMPLE_ERROR id=${id} ${e}`);
        } finally { read.destroy(); }
    }""")
        source=source.replace(
            "buffers.set(id, { width, height, handle, surface, source });",
            "buffers.set(id, { width, height, handle, surface, source, texture });")
        source=source.replace(
            "                    return image;\n                }",
            "                    void sampleProbeColor(args[0]);\n                    return image;\n                }")
    if cfg.get("canvas_clear_control"):
        source=source.replace(
            "const points = [[16,160],[16,159],[167,192],[167,127],[368,192],[368,127]];",
            "const points = [[16,160],[16,159],[167,192],[167,127],[368,192],[368,127],"
            "[27,224],[27,95],[513,224],[513,95]];")
    if cfg.get("trace_gl_state"):
        # Record only selected ordinary GL state/operation arguments on
        # synthetic-size full-window surfaces. Never log pointer payloads.
        marker="    const probeImages = new Set();"
        source=source.replace(marker,marker+"""
    let probeViewAllocated=false, probeStateCount=0;
    const probeStateArgs={
        glEnable:[0], glDisable:[0], glBlendFunc:[0,1],
        glBlendFuncSeparate:[0,1,2,3], glBlendEquation:[0], glBlendEquationSeparate:[0,1],
        glColorMask:[0,1,2,3], glClear:[0], glClearColor:[0,1,2,3],
        glScissor:[0,1,2,3], glViewport:[0,1,2,3], glBindFramebuffer:[0,1],
        glUseProgram:[0], glDrawArrays:[0,1,2], glDrawElements:[0,1,2],
        glDrawArraysInstanced:[0,1,2,3], glDrawElementsInstanced:[0,1,2,4],
        glBindBuffer:[0,1], glBufferData:[0,1,3], glBufferSubData:[0,1,2],
        glMapBufferRange:[0,1,2,3], glFlushMappedBufferRange:[0,1,2],
        glUnmapBuffer:[0], glVertexAttribPointer:[0,1,2,3,4],
        glEnableVertexAttribArray:[0], glDisableVertexAttribArray:[0],
        glFlush:[], glFinish:[], glInvalidateFramebuffer:[0,1]
    };
    function traceProbeState(op,current,draw,args) {
        const b=buffers.get(draw);
        if (!probeViewAllocated || !b || b.width!==540 || b.height!==320 || probeStateCount>=6000)
            return;
        const name=commands[op]?.[0], fields=probeStateArgs[name];
        if (!fields) return;
        const values=name==="glClearColor" ? new Float32Array(args.buffer,args.byteOffset,args.length) : args;
        console.info(`PROBE_GL_STATE n=${++probeStateCount} ctx=${current} draw=${draw} name=${name} args=${JSON.stringify(fields.map(i=>values[i]))}`);
    }""")
        source=source.replace("if (probeBuffer(id)) console.info(","if (probeBuffer(id)) probeViewAllocated=true;\n            if (probeBuffer(id)) console.info(")
        source=source.replace("        async gles(op, current, draw, read, args, payload) {",
                              "        async gles(op, current, draw, read, args, payload) {\n            traceProbeState(op,current,draw,args);")
    if cfg.get("trace_clear_geometry"):
        # Fresh synthetic Activity only. Track bounded already-staged
        # vertex/index uploads, never dereference a guest address. Record
        # only a few decoded float2 positions from normal zero-blend draws.
        marker="    function traceProbeState(op,current,draw,args) {"
        source=source.replace(marker,"""    const geometryContexts=new Map();
    let geometryEvents=0;
    function traceClearGeometry(op,current,draw,args,payload) {
        const b=buffers.get(draw);
        if (!probeViewAllocated || !b || b.width!==540 || b.height!==320 || geometryEvents>=64)
            return;
        if (!geometryContexts.has(current)) {
            if (geometryContexts.size>=8) return;
            geometryContexts.set(current,{array:0,vao:0,vaos:new Map(),buffers:new Map(),zero:false,blend:null,program:0});
        }
        const s=geometryContexts.get(current), name=commands[op]?.[0];
        if (name==="glBindVertexArray") s.vao=args[0];
        if (!s.vaos.has(s.vao)) {
            if (s.vaos.size>=16) return;
            s.vaos.set(s.vao,{element:0,position:null});
        }
        const vao=s.vaos.get(s.vao);
        if (name==="glUseProgram") s.program=args[0];
        if (name==="glEnable" && args[0]===0x0be2) s.blend=true;
        if (name==="glDisable" && args[0]===0x0be2) s.blend=false;
        if (name==="glBindBuffer") {
            if (args[0]===0x8892) s.array=args[1];
            if (args[0]===0x8893) vao.element=args[1];
        }
        const id=args[0]===0x8892?s.array:args[0]===0x8893?vao.element:0;
        if (name==="glBufferData" && id) {
            if (args[1]>131072 || (!s.buffers.has(id) && s.buffers.size>=16)) {
                s.buffers.delete(id);return;
            }
            const bytes=new Uint8Array(args[1]), known=new Uint8Array(args[1]);
            if (payload.length===args[1]) { bytes.set(payload);known.fill(1); }
            s.buffers.set(id,{bytes,known});
        }
        if (name==="glBufferSubData" && id && s.buffers.has(id)) {
            const target=s.buffers.get(id), offset=args[1], count=args[2];
            if (payload.length===count && offset+count<=target.bytes.length) {
                target.bytes.set(payload,offset);target.known.fill(1,offset,offset+count);
            }
        }
        if (name==="glVertexAttribPointer" && args[0]===0)
            vao.position=(s.array && args[1]===2 && args[2]===0x1406 && args[4]===12 && !args[9])
                ?{buffer:s.array,offset:args[5],stride:12}:null;
        if (name==="glBlendFunc") s.zero=args[0]===0 && args[1]===0;
        if (name==="glBlendFuncSeparate") s.zero=args[0]===0 && args[1]===0 && args[2]===0 && args[3]===0;
        if (!s.zero || s.blend!==true || !vao.position || !["glDrawArrays","glDrawElements"].includes(name))
            return;
        const count=name==="glDrawArrays"?args[2]:args[1];
        if (!count || count>24) return;
        const vertices=s.buffers.get(vao.position.buffer);
        if (!vertices) return;
        const covered=(entry,offset,length)=>offset+length<=entry.bytes.length &&
            entry.known.subarray(offset,offset+length).every(x=>x===1);
        let indices=[];
        if (name==="glDrawArrays") indices=Array.from({length:count},(_,i)=>args[1]+i);
        else {
            const elements=s.buffers.get(vao.element), offset=args[3];
            if (!elements || args[2]!==0x1403 || !covered(elements,offset,count*2)) return;
            const view=new DataView(elements.bytes.buffer);
            indices=Array.from({length:count},(_,i)=>view.getUint16(offset+2*i,true));
        }
        const data=new DataView(vertices.bytes.buffer), positions=[];
        for(const index of indices) {
            const offset=vao.position.offset+index*vao.position.stride;
            if (!covered(vertices,offset,8)) return;
            const xy=[data.getFloat32(offset,true),data.getFloat32(offset+4,true)];
            if (!xy.every(Number.isFinite)) return;
            positions.push(xy);
        }
        geometryEvents++;
        console.info(`PROBE_CLEAR_GEOMETRY ctx=${current} draw=${draw} program=${s.program} name=${name} indices=${JSON.stringify(indices)} xy=${JSON.stringify(positions)}`);
    }
"""+marker)
        source=source.replace("traceProbeState(op,current,draw,args);",
                              "traceProbeState(op,current,draw,args);\n            traceClearGeometry(op,current,draw,args,payload);")
    # The diagnostic uses fixed-size centered views, with full-screen root.
    # Preserve the synthetic fixture's points relative to their geometry.
    source=source.replace("b.width !== 540 || b.height !== 320",
                          f"b.width !== {BROWSER_WIDTH} || b.height !== {BROWSER_HEIGHT}")
    source=source.replace("b.width!==540 || b.height!==320",
                          f"b.width!=={BROWSER_WIDTH} || b.height!=={BROWSER_HEIGHT}")
    source=source.replace("[[16,160],[16,159],[167,192],[167,127],[368,192],[368,127]]",
                          json.dumps(LAYER_POINTS,separators=(",",":")))
    source=source.replace("[[16,160],[16,159],[167,192],[167,127],[368,192],[368,127],[27,224],[27,95],[513,224],[513,95]]",
                          json.dumps(CANVAS_CLEAR_POINTS,separators=(",",":")))
    path.write_text(source)
    cfg["test_layer_trace_sha256"]=digest(path)


# Parse only the exact synthetic marker; no interpretation of unrelated
# system textures, and no orientation claim based on one candidate pixel.
DX=(BROWSER_WIDTH-540)//2
DY=(BROWSER_HEIGHT-320)//2
LAYER_POINTS=[[16,160+DY],[16,159+DY],[167+DX,192+DY],[167+DX,127+DY],
              [368+DX,192+DY],[368+DX,127+DY]]
LAYER_TAG=[19,43,79,255]
CANVAS_CLEAR_POINTS=LAYER_POINTS+[[27,224+BROWSER_HEIGHT-320],[27,95],
                                  [513,224+BROWSER_HEIGHT-320],[513,95]]


def parse_layer_samples(console):
    samples=[]
    for line in console.splitlines():
        match=re.search(r"PROBE_LAYER_COLORS id=(\d+) n=(\d+) points=(.+) rgba=(.+)$",line)
        if not match: continue
        try:
            points,rgba=map(json.loads,match.groups()[2:])
        except json.JSONDecodeError:
            continue
        if points not in (LAYER_POINTS,CANVAS_CLEAR_POINTS) or not isinstance(rgba,list) or len(rgba)!=len(points):
            continue
        if not all(isinstance(p,list) and len(p)==4 and all(type(v)==int and 0<=v<=255 for v in p)
                   for p in rgba):
            continue
        tagged=all(all(abs(a-b)<=2 for a,b in zip(pixel,LAYER_TAG)) for pixel in rgba[:2])
        samples.append({"buffer_id":int(match[1]),"sample":int(match[2]),"points":points,
                        "rgba":rgba,"tagged_parent_candidate":tagged})
    return samples


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for name in ("out","sdk","wwwroot","base-image","chrome"):
        p.add_argument("--"+name,type=lambda s:Path(s).expanduser().resolve(),required=True)
    p.add_argument("--sample-layer-colors",action="store_true",
                   help="Separate synthetic GPU color diagnostic; not a benchmark")
    p.add_argument("--canvas-clear-control",action="store_true",help="Add separate public Canvas CLEAR/SRC draws")
    p.add_argument("--inspector-bundle",type=lambda s:Path(s).expanduser().resolve(),
                   help="Opt in to pinned local Inspector, synthetic diagnostic only")
    p.add_argument("--inspector-rearm",action="store_true",
                   help="Bounded public capture pairs around normal GPU operations")
    p.add_argument("--trace-gl-state",action="store_true",
                   help="Bounded ordinary GL state trace, separate from Inspector")
    p.add_argument("--trace-clear-geometry",action="store_true",
                   help="Decode bounded synthetic zero-blend draw geometry from already-staged uploads")
    a=p.parse_args()
    if a.canvas_clear_control and not a.sample_layer_colors: p.error("--canvas-clear-control requires --sample-layer-colors")
    if a.inspector_bundle and not a.canvas_clear_control:
        p.error("--inspector-bundle requires --sample-layer-colors --canvas-clear-control")
    if a.inspector_rearm and not a.inspector_bundle:
        p.error("--inspector-rearm requires --inspector-bundle")
    if a.trace_gl_state and (not a.canvas_clear_control or a.inspector_bundle):
        p.error("--trace-gl-state requires synthetic Canvas control and no Inspector")
    if a.trace_clear_geometry and not a.trace_gl_state:
        p.error("--trace-clear-geometry requires --trace-gl-state")
    if a.out.is_relative_to(HERE.parents[1]): p.error("Use an external artifact directory")
    a.out.mkdir(parents=True)
    a.apk=build_probe(a.out,a.sdk,PKG,ACT,HERE/"AndroidSurfaceOrderProbe.java","surface-order.apk",landscape=True)
    a.timeout=None;a.dismiss_system_dialog=False
    captures={};clicked=False
    def hook(page,canvas,markers,images,timestamps,cfg,started):
        nonlocal clicked
        for stage in ("dual","touched"):
            if stage not in captures and f"GAME_ADMISSION CAPTURE_REQUEST={stage}" in markers:
                path=a.out/(stage+".png");canvas.screenshot(path=str(path),timeout=10000)
                images.append(path);timestamps[path.name]=round(time.monotonic()-started,3)
                captures[stage]={"path":path.name,"sha256":digest(path),
                                 "host_elapsed_seconds":timestamps[path.name]}
        if not clicked:
            for line in markers:
                m=re.fullmatch(r"GAME_ADMISSION TOUCH_BEGIN (\d+) (\d+)",line)
                if not m: continue
                clicked=True;x,y=map(int,m.groups())
                box=canvas.bounding_box()
                if box and 0<=x<BROWSER_WIDTH and 0<=y<BROWSER_HEIGHT:
                    canvas.click(position={"x":x*box["width"]/BROWSER_WIDTH,"y":y*box["height"]/BROWSER_HEIGHT},timeout=10000)
                    cfg["touch"]={"guest":[x,y],"source":"real canvas pointer"}
                break
    cfg={"backend":"browser-angle","apk_sha256":digest(a.apk),"diagnostic_only":True}
    cfg["sample_layer_colors"]=a.sample_layer_colors
    cfg["canvas_clear_control"]=a.canvas_clear_control
    cfg["trace_gl_state"]=a.trace_gl_state
    cfg["trace_clear_geometry"]=a.trace_clear_geometry
    guest=GUEST if not a.sample_layer_colors else GUEST.replace(
        '-n "$PACKAGE/.AndroidSurfaceOrderProbe"',
        '-n "$PACKAGE/.AndroidSurfaceOrderProbe" --ez tag_background true')
    if a.canvas_clear_control:
        guest=guest.replace("--ez tag_background true","--ez tag_background true --ez canvas_clear true")
    def prepare(root,cfg):
        if a.inspector_bundle:
            cfg["inspector"]=prepare_capture(root,a.inspector_bundle,[(173,129),(181,131)],
                                            presents=2 if a.inspector_rearm else 4,
                                            rearm=a.inspector_rearm)
        instrument(root,cfg)
    log,_=browser(a,{"id":"surface-order"},a.out,cfg,browser_guest_geometry(guest),probe_prepare=prepare,probe_hook=hook,
                  probe_receive=save_capture if a.inspector_bundle else None)
    markers=log.splitlines();app_logs=lifecycle.stage_app_logs(markers)
    app=lifecycle.combine_app_logs(app_logs,"")
    (a.out/"app-extracted.log").write_text(app)
    view={}
    for name,x,y,w,h in re.findall(r"VIEW_GEOMETRY (below|above) x=(\d+) y=(\d+) w=(\d+) h=(\d+)",app_logs.get("dual",app)):
        view[name]=tuple(map(int,(x,y,w,h)))
    if "dual" in captures:
        from PIL import Image
        im=Image.open(a.out/captures["dual"]["path"]).convert("RGB")
        for name,expected in (("below",(37,173,91)),("above",(220,56,144))):
            if name not in view: continue
            x,y,w,h=view[name]
            if not (w>0 and h>0 and 0<=x<x+w<=im.width and 0<=y<y+h<=im.height):
                captures["dual"][name]={"view":view[name],"match":False,"reason":"Geometry outside capture"}
                continue
            rgb=im.getpixel((x+w//2,y+h//2))
            captures["dual"][name]={"view":view[name],"rgb":rgb,"expected":expected,
                                   "match":all(abs(a-b)<=8 for a,b in zip(rgb,expected))}
    result={"producer":{"below":"VIEW_READY below" in app,"above":"VIEW_READY above" in app},
            "captures":captures,"input_delivered":"GAME_ADMISSION TOUCH_DELIVERED" in markers,
            "guest_complete":"GAME_ADMISSION COMPLETE" in markers,
            "blockers":[line for line in markers if line.startswith("GAME_ADMISSION BLOCKED")],
            "scope":"Diagnostic dual SurfaceView order control, not game or default-layer workaround"}
    pixels=all(captures.get("dual",{}).get(name,{}).get("match",False) for name in ("below","above"))
    result["status"]="PASS" if (all(result["producer"].values()) and pixels and
                                result["input_delivered"] and result["guest_complete"]) else "BLOCKED_OR_FAILED"
    if a.sample_layer_colors:
        samples=parse_layer_samples((a.out/"console.log").read_text(errors="replace"))
        write_json(a.out/"layer-color-samples.json",samples)
        result["layer_color_samples"]={"count":len(samples),"tagged_parent_candidates":
            sum(s["tagged_parent_candidate"] for s in samples),"path":"layer-color-samples.json",
            "geometry_matches_points":view=={"below":(81,128,173,129),"above":(278,127,181,131)},
            "canvas_clear_root":re.findall(r"CANVAS_CLEAR hw=(\w+) root=(\d+,\d+) size=(\d+,\d+)",app)}
    if a.inspector_bundle:
        target=a.out/"target.wgpuc"
        if target.is_file():
            try:
                result["inspector"]=capture_summary(target)
            except (ValueError,OSError,KeyError) as exc:
                result["inspector"]={"status":"INVALID_CAPTURE","reason":str(exc)}
        else:
            result["inspector"]={"status":"CAPTURE_NOT_SAVED"}
    write_json(a.out/"config.json",cfg);write_json(a.out/"summary.json",result)
    printable=dict(result)
    if "validation_errors" in printable.get("inspector",{}):
        printable["inspector"]={k:v for k,v in printable["inspector"].items() if k!="validation_errors"}
        printable["inspector"]["validation_error_count"]=len(result["inspector"]["validation_errors"])
    print(printable)
    return 0 if result["status"]=="PASS" else 1


if __name__=="__main__":
    sys.exit(main())
