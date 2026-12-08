import { makeStorage, commonClock } from "./protocol.mjs";
const origin = performance.timeOrigin;
const now = () => commonClock(origin);
const status = document.getElementById("status");
let busy = false;

function slot(url) {
    const worker = new Worker(new URL(url, import.meta.url), {type:"module"});
    const received = new Map(), listeners = new Map();
    const receive = message => {
        received.set(message.type, message);
        for (const [type, cb] of listeners) if (type === message.type || message.type === "failure") cb(message);
    };
    worker.onmessage = ({data}) => receive(data);
    worker.onerror = e => receive({type:"failure", error:e.message || "worker error"});
    return {
        send: (data, transfer=[]) => worker.postMessage(data, transfer),
        get: type => received.get(type),
        wait: (type, ms, {ignoreFailure=false}={}) => new Promise((resolve,reject) => {
            const existing = received.get(type) ?? (!ignoreFailure && received.get("failure"));
            if (existing) {
                existing.type === "failure" && type !== "failure" ? reject(Error(existing.error)) : resolve(existing);
                return;
            }
            const done = message => {
                if (ignoreFailure && message.type === "failure" && type !== "failure") return;
                clearTimeout(timer); listeners.delete(type);
                message.type === "failure" && type !== "failure" ? reject(Error(message.error)) : resolve(message);
            };
            const timer = setTimeout(() => { listeners.delete(type); reject(Error("timeout: "+type)); }, ms);
            listeners.set(type, done);
        }),
        terminate: () => worker.terminate(),
    };
}

window.schedulerBenchEnvironment = () => ({
    isolated:crossOriginIsolated, sab:typeof SharedArrayBuffer === "function",
    waitAsync:typeof Atomics.waitAsync === "function", pageOrigin:origin,
    userAgent:navigator.userAgent, hardwareConcurrency:navigator.hardwareConcurrency,
    visibility:document.visibilityState
});
window.runCase = async spec => {
    if (busy) throw Error("Only one case at a time");
    busy = true;
    const result = {spec, environment:window.schedulerBenchEnvironment(), startedMs:now(),
        ok:false, errors:[], clocks:[], guest:null, host:null};
    let guest, host;
    try {
        if (!crossOriginIsolated || typeof SharedArrayBuffer !== "function")
            throw Error("COOP/COEP cross-origin isolation required");
        const storage = makeStorage(), channel = new MessageChannel();
        host = slot("./host-worker.mjs"); guest = slot("./bench-worker.mjs");
        host.send({type:"init",storage,origin,spec,guestPort:channel.port1},[channel.port1]);
        guest.send({type:"init",storage,origin,spec,hostPort:channel.port2},[channel.port2]);
        const [gReady,hReady] = await Promise.all([guest.wait("ready",30000),host.wait("ready",5000)]);
        result.guestReady = gReady; result.hostReady = hReady;
        // Check both clock domains against the page's monotonic axis. No
        // cross-worker Date.now() or inferred latency from instruction count.
        for (const [name,s] of [["host",host],["guest",guest]]) {
            const lower = now();
            s.send({type:"probe"});
            const probe = await s.wait("probe",5000);
            const upper = now();
            result.clocks.push({realm:name,lower,at:probe.atMs,upper,
                ok:probe.atMs >= lower-.1 && probe.atMs <= upper+.1});
        }
        guest.send({type:"run"});
        result.guest = await guest.wait("result", ["fair","host"].includes(spec.kind) ? 20000 : 12000);
        // A success is host consumption through the normal output IRQ pump,
        // not page/guest result arrival or a manual drain.
        if (!["fair","host"].includes(spec.kind)) {
            result.host = (await host.wait("host-result",3000)).host;
            host.send({type:"snapshot"});
            result.host = (await host.wait("snapshot",1000)).host;
        }
        else {
            host.send({type:"snapshot"});
            result.host = (await host.wait("snapshot",1000)).host;
        }
        const m = result.guest.managed;
        const fail = text => result.errors.push(text);
        if (m.kind !== spec.kind || m.count !== spec.count || m.variant !== spec.variant || m.seed !== spec.seed ||
            m.trace !== spec.trace || m.jit !== spec.jit || m.mode !== (spec.mode ?? "sync")) fail("managed case mismatch");
        if (m.mode === "sync" && m.yieldTicks.length) fail("synchronous arm yielded");
        if (result.guest.jsYieldMs.length !== m.yieldTicks.length) fail("host and managed yield counts differ");
        if (spec.warmup && !result.guest.warmupRaw) fail("missing warmup evidence");
        if (result.guest.inputDrops || result.guest.outputDrops || result.host.inputDrops || result.host.outputDrops) fail("SAB ring drop");
        if (spec.trace && (!m.slices.length || m.slices.some(r => ![1_000_000,250_000].includes(r.Quota)))) fail("unexpected Browser quota / no trace");
        if (["fair","host"].includes(spec.kind)) {
            if (m.tasks.length !== spec.count || m.iterations !== spec.amount ||
                m.tasks.some(t=>!t.exited || t.exit!==0)) fail("fixed work incomplete");
            if (spec.kind === "host") {
                const expected = spec.count * spec.amount;
                if (m.hostCalls !== expected || m.hostCompleted !== expected ||
                    m.hostPending !== (spec.variant === "marked-async" ? expected : 0))
                    fail("host ioctl count or suspension mismatch");
            }
        } else {
            if (m.replies !== spec.amount || result.host.receives.length !== spec.amount ||
                result.guest.sent.length !== spec.amount || result.guest.sent.some((r,i)=>!r || r.id!==i) ||
                result.host.receives.some((r,i)=>r.id!==i)) fail("incomplete output");
            if (spec.kind !== "timer") {
                if (m.received !== spec.amount || result.host.rows.length !== spec.amount ||
                    result.guest.takes.some((r,i)=>!r || r.id!==i) ||
                    result.host.rows.some((r,i)=>r.id!==i || r.publishMs===null || r.receiveMs===null))
                    fail("incomplete input");
            }
            if (spec.kind === "io") {
                if (m.reads!==spec.amount || !m.consumerExited || m.consumerExit!==0 ||
                    m.records.some(r=>r.WriteRc!==8 || !r.Read || !r.Reply)) fail("real guest IO incomplete");
                if (spec.trace && m.records.some(r=>r.Inline===0 && (!r.Ready || !r.Guest))) fail("blocked request trace missing");
            }
            if (spec.kind === "timer" && m.records.some(r=>!r.Due || !r.Reply)) fail("timer incomplete");
            if (spec.variant === "retry" && result.guest.counters.inputTakes < 2)
                fail("128-packet retry path not observed");
        }
        const b=m.clockBefore, a=m.clockAfter;
        if (!b || !a || !(m.frequency>0)) fail("clock anchors missing");
        else {
            const bmid=(b.loMs+b.hiMs)/2, amid=(a.loMs+a.hiMs)/2;
            const drift=amid-(bmid+(a.tick-b.tick)*1000/m.frequency);
            result.clockQuality={driftMs:drift, beforeBracketMs:b.hiMs-b.loMs, afterBracketMs:a.hiMs-a.loMs,
                ok:result.clocks.every(x=>x.ok) && Number.isSafeInteger(b.tick) && Number.isSafeInteger(a.tick) && Math.abs(drift)<=0.5 &&
                    b.hiMs-b.loMs<=0.5 && a.hiMs-a.loMs<=0.5 && a.tick>=b.tick};
        }
        if (!result.clockQuality?.ok) result.clockWarning="cross-clock uncertainty; retain raw, exclude only flagged cross-realm stage claims";
        result.ok = !result.errors.length;
    } catch (e) {
        result.errors.push(String(e?.message ?? e));
        result.guest ??= guest?.get("failure") ?? guest?.get("result") ?? null;
        result.host ??= host?.get("failure")?.host ?? host?.get("host-result")?.host ?? null;
        if (!result.host && host) {
            try {
                host.send({type:"snapshot"});
                result.host = (await host.wait("snapshot",1000,{ignoreFailure:true})).host;
            } catch { result.errors.push("host partial snapshot unavailable"); }
        }
    } finally {
        guest?.terminate(); host?.terminate();
        result.endedMs=now(); busy=false;
        status.textContent = JSON.stringify({spec,ok:result.ok,errors:result.errors,clockWarning:result.clockWarning});
    }
    return result;
};
status.textContent = JSON.stringify(window.schedulerBenchEnvironment());
