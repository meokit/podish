"""Pinned official Inspector Local Capture on a private synthetic publish."""
import hashlib
import json
from collections import Counter
from pathlib import Path
import shutil

REVISION="8217806e2555a032b677f7d0061870246c8c6d89"
BUNDLE_SHA256="1dd91af6fc37c88f3eaa931159a77a5b4881a9b04b20b80be418c2f65af3494c"
BUNDLE_URL=f"https://raw.githubusercontent.com/brendan-duncan/webgpu_inspector/{REVISION}/extensions/chrome/webgpu_inspector.js"
CAPTURE_PATH="/__podish_inspector_capture/target.wgpuc"
MAX_CAPTURE_BYTES=128*1024*1024


def checked_bundle(bundle):
    bundle=Path(bundle).resolve(strict=True)
    if hashlib.sha256(bundle.read_bytes()).hexdigest()!=BUNDLE_SHA256:
        raise ValueError("Inspector bundle does not match pinned SHA256")
    return bundle


def save_capture(handler,out):
    """One exact bounded localhost POST, accepted only by opt-in runner."""
    if handler.path!=CAPTURE_PATH:
        handler.send_error(404)
        return
    try:
        length=int(handler.headers.get("Content-Length","0"))
    except ValueError:
        length=0
    if not 0<length<=MAX_CAPTURE_BYTES:
        handler.send_error(413)
        return
    path=out/"target.wgpuc"
    if path.exists():
        handler.send_error(409)
        return
    handler.connection.settimeout(30)
    try:
        with path.open("xb") as stream:
            remaining=length
            while remaining:
                data=handler.rfile.read(min(1024*1024,remaining))
                if not data:
                    raise IOError("Incomplete capture")
                stream.write(data)
                remaining-=len(data)
    except OSError:
        handler.send_error(400)
        return
    handler.send_response(201)
    handler.send_header("Content-Length","0")
    handler.end_headers()


def prepare_capture(root,bundle,dimensions,presents=2,rearm=False):
    """Initialize before ANGLE device; capture one bounded synthetic window."""
    bundle=checked_bundle(bundle)
    shutil.copyfile(bundle,root/"podish-debug-inspector.js")
    worker=root/"angle-webgpu-worker.mjs"
    source=worker.read_text()
    if "let modulePromise;" not in source:
        raise ValueError("Worker source changed")
    worker.write_text("import './podish-debug-inspector.js';\n"+source.replace(
        "let modulePromise;", """const inspector = self.webgpuInspector;
if (!inspector) throw new Error("Inspector unavailable in ANGLE worker");
inspector.initialize();
console.info("PODISH_INSPECTOR_INITIALIZED");
let modulePromise;""",1))
    # Inspector sends its own worker events during adapter creation.
    # The copied Podish handshake must only accept the actual ready reply.
    probe=root/"angle-webgpu-probe.mjs"
    probe_source=probe.read_text()
    ready="candidate.onmessage = event => resolve(event.data.ready);"
    if probe_source.count(ready)!=1:
        raise ValueError("Probe handshake source changed")
    probe.write_text(probe_source.replace(ready,
        'candidate.onmessage = event => { if (typeof event.data?.ready === "boolean") resolve(event.data.ready); };'))
    display=root/"angle-webgpu-display.mjs"
    source=display.read_text()
    marker="    let hasPresented = false;"
    create="        create(width, height) {"
    submit="            device.queue.submit([commands.finish()]);"
    if any(source.count(x)!=1 for x in (marker,create,submit)):
        raise ValueError("Display source changed")
    # Limit capture to one begin/end, bounded number of output presents
    # and worker elapsed time. No page, user profile or runtime traffic.
    dims=" || ".join(f"(width==={w} && height==={h})" for w,h in dimensions)
    source=source.replace(marker,marker+"""
    let captureActive=false, captureDone=false, capturePresents=0, captureTimer;
    async function finishCapture(reason) {
        if (!captureActive) return;
        captureActive=false;
        captureDone=true;
        clearTimeout(captureTimer);
        try {
            self.webgpuInspector.endFrameCapture();
            const stream=await self.webgpuInspector.saveCaptureData(undefined,{download:false});
            const data=self.webgpuInspector.captureStreamToBlob(stream);
            if (data.size > """+str(MAX_CAPTURE_BYTES)+""") throw new Error("Capture exceeds limit");
            const reply=await fetch('"""+CAPTURE_PATH+"""',{method:'POST',body:data});
            if (!reply.ok) throw new Error("Capture receiver "+reply.status);
            console.info("PODISH_INSPECTOR_SAVED",reason,data.size);
        } catch(e) { console.warn("PODISH_INSPECTOR_SAVE_ERROR",String(e)); }
    }
    function beginCapture() {
        if (captureActive || captureDone) return;
        self.webgpuInspector.beginFrameCapture({maxBufferSize:2097152,maxTextureSize:2097152});
        captureActive=true;
        console.info("PODISH_INSPECTOR_BEGIN");
        captureTimer=setTimeout(()=>void finishCapture("deadline"),10000);
    }""")
    source=source.replace(create,create+"\n            if ("+dims+") beginCapture();")
    source=source.replace(submit,submit+"""
            if (captureActive && ++capturePresents >= """+str(presents)+""")
                void finishCapture("present-limit");""")
    if rearm:
        # In a message-driven worker Inspector can infer an idle frame-end
        # after a submit. Use the documented paired local API for selected
        # normal draw/clear/fence operations, not private Inspector state.
        source=source.replace("    function beginCapture() {","""    let capturePairs=0;
    const captureImports=new Set();
    function noteInspectorTargetImport(width,height) {
        captureImports.add(`${width}x${height}`);
    }
    function rearmCapture() {
        if (!captureActive) return;
        if (++capturePairs > 256) {
            void finishCapture("pair-limit");
            return;
        }
        self.webgpuInspector.endFrameCapture();
        self.webgpuInspector.beginFrameCapture({maxBufferSize:2097152,maxTextureSize:2097152});
    }
    function beginCapture() {""")
        source=source.replace("if (captureActive && ++capturePresents",
                              "if (captureActive && captureImports.size >= 2 && ++capturePresents")
        slots={
            "        async present(id, completion = null) {":"            rearmCapture();",
            "        async submitFence(op, current, draw, read, id, completion) {":"            if (op !== 5) rearmCapture();",
            "        async gles(op, current, draw, read, args, payload) {":
                """            if (/^gl(Draw|Clear|Flush|Finish|ReadPixels)/.test(commands[op]?.[0] ?? ""))
                rearmCapture();""",
        }
        for slot,body in slots.items():
            if source.count(slot)!=1:
                raise ValueError("Display operation changed")
            source=source.replace(slot,slot+"\n"+body)
    label="label: 'Android GPU client target',"
    if source.count(label)!=1:
        raise ValueError("Texture label source changed")
    source=source.replace(label,"label: `Podish buffer ${nextId} ${width}x${height}`,")
    display.write_text(source)
    for path in (worker,display,probe):
        # Never serve stale precompressed variants from the copied publish.
        for suffix in (".gz",".br"): path.with_name(path.name+suffix).unlink(missing_ok=True)
    return {"revision":REVISION,"bundle_sha256":BUNDLE_SHA256,"bundle_url":BUNDLE_URL,
            "dimensions":dimensions,"present_limit":presents,"capture_timeout_seconds":10,
            "rearm_public_local_capture":rearm,"pair_limit":256 if rearm else None,
            "max_capture_bytes":MAX_CAPTURE_BYTES,"injected_worker_sha256":hashlib.sha256(worker.read_bytes()).hexdigest(),
            "injected_display_sha256":hashlib.sha256(display.read_bytes()).hexdigest(),
            "injected_probe_sha256":hashlib.sha256(probe.read_bytes()).hexdigest()}


def capture_metadata(path):
    """Read bounded WGPUCAP v1 metadata; raw GPU payload remains untouched."""
    with Path(path).open("rb") as source:
        header=source.readline(128).split()
        if len(header)!=3 or header[:2]!=[b"WGPUCAP",b"1"]:
            raise ValueError("Unexpected WGPUCAP header")
        length=int(header[2])
        if not 0<length<=MAX_CAPTURE_BYTES:
            raise ValueError("Invalid metadata length")
        data=source.read(length)
        if len(data)!=length:
            raise ValueError("Incomplete metadata")
        metadata=json.loads(data)
    if metadata.get("tool")!="webgpu_inspector":
        raise ValueError("Unexpected capture tool")
    return metadata


def capture_summary(path):
    metadata=capture_metadata(path)
    objects=metadata["objects"]
    commands=metadata["commands"]
    methods=Counter(c["method"] for c in commands)
    return {"tool_version":metadata["toolVersion"],"schema":metadata["schemaVersion"],
            "capture_sha256":hashlib.sha256(Path(path).read_bytes()).hexdigest(),
            "bytes":Path(path).stat().st_size,"objects":len(objects),"commands":len(commands),
            "methods":dict(methods),"validation_errors":metadata.get("validationErrors",[])}
