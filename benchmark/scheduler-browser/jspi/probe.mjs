// Run in one dedicated Worker, with no other Wasm/managed activation.
self.onmessage = async ({data: {bytes, plan}}) => {
    try {
        if (!WebAssembly.Suspending || !WebAssembly.promising)
            throw new Error("JSPI unavailable");
        const mod = await WebAssembly.compile(bytes);
        for (const c of plan) {
            let next;
            let channel;
            if (c.wait === "microtask") {
                next = i => new Promise(resolve => queueMicrotask(() => resolve(i+1)));
            } else if (c.wait === "message") {
                channel = new MessageChannel();
                let pending;
                channel.port1.onmessage = e => {
                    const resolve = pending;
                    pending = undefined;
                    resolve(e.data);
                };
                next = i => new Promise(resolve => {
                    if (pending) throw new Error("overlapping wait");
                    pending = resolve;
                    channel.port2.postMessage(i+1);
                });
            } else if (c.wait === "timer") {
                next = i => new Promise(resolve => setTimeout(() => resolve(i+1), 0));
            } else throw new Error("unknown wait kind");
            const instance = await WebAssembly.instantiate(mod, {
                env: {step: new WebAssembly.Suspending(next)}
            });
            const jspi = WebAssembly.promising(instance.exports.run);
            const js = async n => {
                let sum = 0;
                for (let i=0; i<n; ++i) sum += await next(i);
                return sum;
            };
            const run = c.mode === "jspi" ? jspi : js;
            const valid = (n, sum) => sum === n*(n+1)/2;
            if (!valid(16, await run(16))) throw new Error("warmup checksum");
            const begin = performance.now();
            const sum = await run(c.n);
            const ms = performance.now()-begin;
            if (!valid(c.n, sum)) throw new Error("checksum");
            channel?.port1.close();
            channel?.port2.close();
            self.postMessage({c, sum, ms});
        }
        self.postMessage({done:true});
    } catch (e) { self.postMessage({error:String(e), stack:e.stack}); }
};
