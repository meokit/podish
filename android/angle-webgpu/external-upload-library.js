// Private Emscripten import for a single host-owned GLES upload invocation.
// Reads a trusted SAB payload view, not a guest pointer or an ANGLE allocation.
mergeInto(LibraryManager.library, {
    podish_write_external_upload__deps: ['$WebGPU'],
    podish_write_external_upload__sig: 'ipiiiiii',
    podish_write_external_upload__postset: "Module['podishResidentScatter'] = 1;",
    podish_write_external_upload: function (bufferPtr, token, length, rowBytes, rows, pitch, allocationSize) {
        const maxBytes = 64 * 1024 * 1024, rowAlignment = 256;
        bufferPtr >>>= 0;
        token >>>= 0;
        length >>>= 0;
        rowBytes >>>= 0;
        rows >>>= 0;
        pitch >>>= 0;
        allocationSize >>>= 0;
        if (!bufferPtr || !token || !rows || !rowBytes || rowBytes % 4 ||
            rowBytes > maxBytes || pitch > maxBytes || pitch < rowBytes ||
            pitch !== Math.ceil(rowBytes / rowAlignment) * rowAlignment ||
            rows > Math.floor(maxBytes / pitch) || allocationSize > maxBytes ||
            allocationSize !== pitch * rows || length !== rowBytes * rows || length < 4096)
            return -1;
        const source = Module['podishExternalUpload'];
        if (!source || source.token !== token || source.claimed)
            return -1;
        let segments;
        if (source.payload instanceof Uint8Array &&
            source.payload.buffer instanceof SharedArrayBuffer) {
            segments = [source.payload];
        } else if (Array.isArray(source.segments) && source.segments.length > 0 &&
                   source.segments.length <= maxBytes / 4096 + 1) {
            segments = source.segments;
        } else return -1;
        let total = 0;
        const backing = segments[0]?.buffer;
        for (const segment of segments) {
            if (!(segment instanceof Uint8Array) || !(backing instanceof SharedArrayBuffer) ||
                segment.buffer !== backing || !segment.length || segment.length > length - total)
                return -1;
            total += segment.length;
        }
        if (total !== length) return -1;

        // Single-use, synchronous claim. Once claimed, every failure discards
        // this update; the caller never falls back/retries against that buffer.
        source.claimed = true;
        try {
            const buffer = WebGPU.getJsObject(bufferPtr);
            const callbacks = WebGPU.Internals.bufferOnUnmaps[bufferPtr];
            if (!(buffer instanceof GPUBuffer) || buffer.mapState !== 'mapped' ||
                buffer.usage !== (GPUBufferUsage.COPY_SRC | GPUBufferUsage.COPY_DST) ||
                buffer.size !== allocationSize || !Array.isArray(callbacks) || callbacks.length !== 0)
                return -1;
            const mapped = buffer.getMappedRange(0, allocationSize);
            if (!(mapped instanceof ArrayBuffer) || mapped.byteLength !== allocationSize)
                return -1;
            const target = new Uint8Array(mapped);
            if (pitch === rowBytes) {
                let offset = 0;
                for (const segment of segments) {
                    target.set(segment, offset);
                    offset += segment.length;
                }
            } else {
                let row = 0, column = 0;
                for (const segment of segments) {
                    let offset = 0;
                    while (offset < segment.length) {
                        const count = Math.min(rowBytes - column, segment.length - offset);
                        target.set(segment.subarray(offset, offset + count), row * pitch + column);
                        offset += count;
                        column += count;
                        if (column === rowBytes) {
                            target.fill(0, row * pitch + rowBytes, (row + 1) * pitch);
                            row++;
                            column = 0;
                        }
                    }
                }
                if (row !== rows || column) return -1;
            }
            return 1;
        } catch {
            return -1;
        }
    },
});

// A separate source slot for Buffer operations. Both handles come from the
// current validated BufferWgpu operation; no arbitrary heap pointer is
// accepted. Queue writes refuse a multi-span scatter *before* claiming,
// in which case C++ uses one fresh mapped GPU staging allocation.
mergeInto(LibraryManager.library, {
    podish_write_external_buffer__deps: ['$WebGPU'],
    podish_write_external_buffer__sig: 'ippiiii',
    podish_write_external_buffer: function (bufferPtr, queuePtr, token, offset, length, allocationSize) {
        const maxBytes = 16 * 1024 * 1024;
        bufferPtr >>>= 0;
        queuePtr >>>= 0;
        token >>>= 0;
        offset >>>= 0;
        length >>>= 0;
        allocationSize >>>= 0;
        if (!bufferPtr || !token || length < 256 * 1024 || length > maxBytes ||
            length % 4 || offset > allocationSize || length > allocationSize - offset)
            return -1;
        const source = Module['podishExternalBufferUpload'];
        if (!source || source.token !== token || source.claimed ||
            !Array.isArray(source.segments) || source.segments.length === 0 ||
            source.segments.length > maxBytes / 4096 + 1)
            return -1;
        const backing = source.segments[0]?.buffer;
        if (!(backing instanceof SharedArrayBuffer)) return -1;
        let total = 0;
        for (const segment of source.segments) {
            if (!(segment instanceof Uint8Array) || segment.buffer !== backing ||
                !segment.length || segment.length > length - total)
                return -1;
            total += segment.length;
        }
        if (total !== length) return -1;

        try {
            const buffer = WebGPU.getJsObject(bufferPtr);
            if (!(buffer instanceof GPUBuffer) || buffer.size !== allocationSize)
                return -1;
            if (queuePtr) {
                const queue = WebGPU.getJsObject(queuePtr);
                if (!(queue instanceof GPUQueue) || buffer.mapState !== 'unmapped' ||
                    !(buffer.usage & GPUBufferUsage.COPY_DST) || offset % 4)
                    return -1;
                // Multiple queue.writeBuffer calls were slower than a
                // single mapped GPU staging snapshot on the measured runtime.
                // Refuse before claim; a single span keeps the direct queue path.
                if (source.segments.length !== 1)
                    return 0;
                source.claimed = true;
                queue.writeBuffer(buffer, offset, source.segments[0], 0, length);
                source.route = 'queue';
                return 1;
            }

            const callbacks = WebGPU.Internals.bufferOnUnmaps[bufferPtr];
            if (offset % 8 || buffer.mapState !== 'mapped' ||
                !Array.isArray(callbacks) || callbacks.length !== 0)
                return -1;
            source.claimed = true;
            const mapped = buffer.getMappedRange(offset, length);
            if (!(mapped instanceof ArrayBuffer) || mapped.byteLength !== length)
                return -1;
            const target = new Uint8Array(mapped);
            let position = 0;
            for (const segment of source.segments) {
                target.set(segment, position);
                position += segment.length;
            }
            source.route = buffer.usage === (GPUBufferUsage.COPY_SRC | GPUBufferUsage.COPY_DST) ? 'staging' : 'mapped';
            return 1;
        } catch {
            return -1;
        }
    },
});

// Read only the actual temporary MAP_READ buffer of the normal GLES
// ReadPixels call. Destination identity is the real allocated ANGLE payload;
// it selects a call-scoped transport view, not a pointer to Guest memory.
mergeInto(LibraryManager.library, {
    podish_read_external_pixels__deps: ['$WebGPU'],
    podish_read_external_pixels__async: true,
    podish_read_external_pixels__sig: 'ippiiiii',
    podish_read_external_pixels: function (bufferPtr, destination, rowBytes, rows, pitch, allocationSize, reverseRows) {
        const output = Module['podishReadPixelsOutput'];
        destination >>>= 0;
        bufferPtr >>>= 0;
        rowBytes >>>= 0;
        rows >>>= 0;
        pitch >>>= 0;
        allocationSize >>>= 0;
        if (!output || output.attempted || !bufferPtr || !destination ||
            output.address !== destination || !(output.bytes instanceof Uint8Array) ||
            !rowBytes || !rows || rowBytes % 4 || rowBytes > pitch || pitch % 256 ||
            rowBytes * rows !== output.bytes.length || output.bytes.length > 16 * 1024 * 1024 ||
            pitch * rows !== allocationSize || allocationSize > 64 * 1024 * 1024 ||
            (reverseRows !== 0 && reverseRows !== 1))
            return 0;
        try {
            const buffer = WebGPU.getJsObject(bufferPtr);
            const callbacks = WebGPU.Internals.bufferOnUnmaps[bufferPtr];
            if (!(buffer instanceof GPUBuffer) || buffer.size !== allocationSize ||
                buffer.mapState !== 'mapped' ||
                buffer.usage !== (GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST) ||
                !Array.isArray(callbacks) || callbacks.length !== 0)
                return 0;
            // From here a map access was attempted; never replay the GL call.
            output.attempted = true;
            const mapped = buffer.getMappedRange(0, allocationSize);
            if (!(mapped instanceof ArrayBuffer) || mapped.byteLength !== allocationSize)
                return -1;
            const source = new Uint8Array(mapped);
            if (output.chooseTarget)
                return Asyncify.handleAsync(async () => {
                    try {
                        return output.deliver(output, source, rowBytes, rows, pitch,
                            reverseRows, await output.chooseTarget());
                    } catch { return -1; }
                });
            return output.deliver(output, source, rowBytes, rows, pitch, reverseRows, null);
        } catch {
            return output.attempted ? -1 : 0;
        }
    },
});

// A matched module can defer seeding the native output until the ordinary
// pack path. Clipping or GL pack state may advance the native pointer from
// the real allocation start while the entire original span remains relevant.
mergeInto(LibraryManager.library, {
    podish_seed_read_pixels_fallback__async: true,
    podish_seed_read_pixels_fallback__sig: 'ip',
    podish_seed_read_pixels_fallback__postset: 'Module["podishLazyReadbackFallback"] = true;',
    podish_seed_read_pixels_fallback: function (destination) {
        const output = Module['podishReadPixelsOutput'];
        destination >>>= 0;
        if (!output?.seedFallback || output.attempted || destination < output.address ||
            destination - output.address >= output.bytes.length) return 0;
        return Asyncify.handleAsync(async () => {
            try { return await output.seedFallback() ? 1 : -1; }
            catch { return -1; }
        });
    },
});

// Only the validated read-only MapBufferRange backend calls this import.
// The actual GPU buffer remains mapped until the scoped delivery returns.
mergeInto(LibraryManager.library, {
    podish_read_external_buffer__deps: ['$WebGPU'],
    podish_read_external_buffer__async: true,
    podish_read_external_buffer__sig: 'ipiii',
    podish_read_external_buffer: function (bufferPtr, offset, length, allocationSize) {
        const output = Module['podishReadPixelsOutput'];
        bufferPtr >>>= 0;
        offset >>>= 0;
        length >>>= 0;
        allocationSize >>>= 0;
        if (!output || output.kind !== 'buffer' || output.attempted || !bufferPtr ||
            !(output.bytes instanceof Uint8Array) || output.bytes.length !== length ||
            length < 256 * 1024 || length > 16 * 1024 * 1024 ||
            offset % 8 || length % 4 || offset > allocationSize || length > allocationSize - offset)
            return 0;
        try {
            const buffer = WebGPU.getJsObject(bufferPtr);
            const callbacks = WebGPU.Internals.bufferOnUnmaps[bufferPtr];
            if (!(buffer instanceof GPUBuffer) || buffer.size !== allocationSize ||
                buffer.mapState !== 'mapped' || !(buffer.usage & GPUBufferUsage.MAP_READ) ||
                !Array.isArray(callbacks) || callbacks.length !== 0)
                return 0;
            output.attempted = true;
            const mapped = buffer.getMappedRange(offset, length);
            if (!(mapped instanceof ArrayBuffer) || mapped.byteLength !== length) return -1;
            const source = new Uint8Array(mapped);
            if (output.chooseTarget)
                return Asyncify.handleAsync(async () => {
                    try { return output.deliver(output, source, length, 1, length, false, await output.chooseTarget()); }
                    catch { return -1; }
                });
            return output.deliver(output, source, length, 1, length, false, null);
        } catch {
            return output.attempted ? -1 : 0;
        }
    },
});
