import { dotnet } from './_framework/dotnet.js';
import { createStaticAngleDispatch } from './static-angle-dispatch.mjs';
import { BrowserGlesContract, GlesOp, PgOp, GlToken } from './gles-contract.mjs';
import commands from './angle-webgpu/gles-commands.mjs';

const words = (...values) => {
    const args = new Uint32Array(BrowserGlesContract.ArgumentWords);
    args.set(values);
    return args;
};
const check = (ok, message) => { if (!ok) throw new Error(message); };
self.onmessage = async ({data: canvas}) => {
    try {
        const runtime = await dotnet.create();
        void runtime.runMain();
        const angle = runtime.Module;
        const exports = await runtime.getAssemblyExports('Podish.Browser.dll');
        check(exports.Podish.Browser.BrowserExports.GetRuntimeInfo() === 'Podish.Core loaded: Podish.Core',
            'Managed runtime is not live');
        for (const [name] of Object.values(commands))
            check(typeof angle['_GL_' + name.slice(2)] === 'function', 'Missing native export ' + name);
        self.postMessage('Generated GL exports: ' + Object.keys(commands).length + ' PASS');
        const host = await createStaticAngleDispatch(angle, canvas);
        const call = (op, c, args = words(), payload = new Uint8Array(), surface = 0) =>
            host.gles(op, c, surface, surface, args, payload);
        const surface = await host.create(16,16);
        check(surface > 0, 'Display allocation failed');
        const c2 = await call(PgOp.PG_CREATE_CONTEXT, 0, words(0,0,2));
        const c3 = await call(PgOp.PG_CREATE_CONTEXT, 0, words(0,0,3));
        check(c2 > 0 && c3 > 0 && c2 !== c3, 'Context allocation failed');
        for (const [context, version, color] of [[c2,2,[1,0,0,1]], [c3,3,[0,1,0,1]]]) {
            check(await call(PgOp.PG_MAKE_CURRENT, context, words(), new Uint8Array(), surface) === 0,
                'Make current failed');
            const floats = new Float32Array(BrowserGlesContract.ArgumentWords);
            floats.set(color);
            const set = call(GlesOp.GlClearColor, context, new Uint32Array(floats.buffer), new Uint8Array(), surface);
            const clear = call(GlesOp.GlClear, context, words(GlToken.GL_COLOR_BUFFER_BIT), new Uint8Array(), surface);
            check(!host.tryGetError(context,surface,surface).completed, 'Sync call reentered pending context');
            check(await set === 0 && await clear === 0, 'Clear failed');
            const pixels = new Uint8Array(4);
            check(await call(GlesOp.GlReadPixels, context, words(0,0,1,1,GlToken.GL_RGBA,GlToken.GL_UNSIGNED_BYTE),
                pixels,surface) === 0, 'Readback status failed');
            check(color.every((v,i) => pixels[i] === v*255), 'Incorrect ES' + version + ' pixels: ' + pixels);
            const error = host.tryGetError(context,surface,surface);
            check(error.completed && error.result === 0, 'Sync GL error failed');
            check(!host.tryGetError(context === c2 ? c3 : c2, surface, surface).completed,
                'Sync query attempted an EGL rebind');
            self.postMessage('Actual dispatcher ES' + version + ' pixels and sync query PASS');
        }
        check(await host.present(surface) === true, 'Presentation failed');
        // Same queue handles context teardown and the last resource release.
        check(await call(PgOp.PG_MAKE_CURRENT, 0) === 0, 'Unbind failed');
        check(await call(PgOp.PG_DESTROY_CONTEXT, 0, words(c2)) === 0, 'ES2 destroy failed');
        check(await call(PgOp.PG_DESTROY_CONTEXT, 0, words(c3)) === 0, 'ES3 destroy failed');
        check(await host.destroy(surface) === true, 'Surface destroy failed');
        await host.close();
        self.postMessage('Presentation, teardown, drain PASS');
        self.postMessage('EXIT 0');
    } catch (error) {
        self.postMessage(String(error?.stack ?? error));
        self.postMessage('EXIT 1');
    }
};
