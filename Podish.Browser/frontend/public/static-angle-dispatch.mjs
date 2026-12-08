// Opt-in static host dispatch. The default Worker transport is unchanged.
import { GlesOp, PgOp } from './gles-contract.mjs';
import { createGpuDisplay } from './angle-webgpu-display.mjs';

// One queue per linked ANGLE instance, not one queue per context: even
// different contexts share EGL current state and the Emscripten native
// software stack. Never reenter it while a JSPI call is suspended.
export class StaticAngleCallQueue {
    #tail = Promise.resolve();
    #pending = 0;
    #closing = false;
    #failure = null;

    fail(error) {
        this.#failure ??= error instanceof Error ? error : new Error(String(error));
    }

    #checkOpen() {
        if (this.#failure) throw this.#failure;
        if (this.#closing) throw new Error('Static ANGLE dispatcher is closing');
    }

    enqueue(work) {
        this.#checkOpen();
        ++this.#pending;
        // Always start on a later Promise turn, away from the managed
        // syscall stack. Keep the gate occupied until actual settlement.
        const result = this.#tail.then(async () => {
            if (this.#failure) throw this.#failure;
            try {
                const value = await work();
                if (this.#failure) throw this.#failure;
                return value;
            } catch (error) {
                this.fail(error);
                throw error;
            }
        }).finally(() => --this.#pending);
        this.#tail = result.catch(() => {});
        return result;
    }

    // Only for an independently qualified non-suspending native operation.
    // Busy is not an error and must not execute or replay a call.
    trySync(work) {
        this.#checkOpen();
        if (this.#pending !== 0) return { completed: false };
        ++this.#pending;
        let transferred = false;
        try {
            const result = work();
            if (result && typeof result.then === 'function') {
                // A wrongly classified export must not leave an untracked
                // suspended native stack. Poison, but drain its real result.
                transferred = true;
                this.#tail = Promise.resolve(result).finally(() => --this.#pending).catch(() => {});
                throw new Error('Synchronous ANGLE export suspended');
            }
            if (typeof result !== 'number' || !Number.isInteger(result))
                throw new Error('Invalid synchronous ANGLE result');
            if (this.#failure) throw this.#failure;
            return { completed: true, result };
        } catch (error) {
            this.fail(error);
            throw error;
        } finally {
            if (!transferred) --this.#pending;
        }
    }

    async close() {
        this.#closing = true;
        await this.#tail;
        if (this.#failure) throw this.#failure;
    }
}

// All input/output buffers belong to the trusted host caller until the
// result settles. This layer does not accept guest pointers. The managed
// transport must perform its usual ownership/span/output verification.
export async function createStaticAngleDispatch(angle, canvas) {
    const display = await createGpuDisplay(angle, canvas);
    const queue = new StaticAngleCallQueue();
    display.deviceLost.then(info => queue.fail(new Error('Static ANGLE device lost: ' + info.reason)));
    let knownBinding = null;
    const invalidate = work => queue.enqueue(() => {
        knownBinding = null;
        return work();
    });
    return {
        // Only the audited query on an already-bound context may return
        // synchronously. Anything else goes through the async dispatcher;
        // do not perform even an EGL rebind from a claimed sync call.
        tryGetError(context, draw, read) {
            if (knownBinding == null || knownBinding[0] !== context ||
                knownBinding[1] !== draw || knownBinding[2] !== read)
                return { completed: false };
            return queue.trySync(() => display.getErrorSync(context, draw, read));
        },
        gles: (op, context, draw, read, args, payload) => invalidate(async () => {
            const result = await display.gles(op, context, draw, read, args, payload);
            // Conservative qualification: only these completed operations
            // establish a known binding for the subsequent direct query.
            if (context && result === 0 &&
                (op === PgOp.PG_MAKE_CURRENT || op === GlesOp.GlReadPixels))
                knownBinding = [context, draw, read];
            return result;
        }),
        create: (width, height) => invalidate(() => display.create(width, height)),
        destroy: id => invalidate(() => display.destroy(id)),
        present: id => invalidate(() => display.present(id)),
        renderTest: (id, first, second) => invalidate(() => display.renderTest(id, first, second)),
        submitFence: (op, context, draw, read, id, completion) => invalidate(
            () => display.submitFence(op, context, draw, read, id, completion)),
        // The caller must explicitly dispose its owned resources before
        // closing; neither loss nor a waiting timeout authorizes freeing
        // memory while an external ANGLE invocation is still active.
        async close() {
            try { await queue.close(); }
            finally { await display.waitForQueue(); }
        },
    };
}
