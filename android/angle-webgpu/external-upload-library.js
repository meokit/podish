// Private Emscripten import for a single host-owned GLES upload invocation.
// Reads a trusted SAB payload view, not a guest pointer or an ANGLE allocation.
mergeInto(LibraryManager.library, {
    podish_write_external_upload__deps: ['$WebGPU'],
    podish_write_external_upload__sig: 'ipiiiiii',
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
        if (!source || source.token !== token || source.claimed ||
            !(source.payload instanceof Uint8Array) ||
            !(source.payload.buffer instanceof SharedArrayBuffer) ||
            source.payload.byteLength !== length)
            return -1;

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
            if (pitch === rowBytes)
                target.set(source.payload);
            else {
                for (let row = 0; row < rows; ++row) {
                    const src = row * rowBytes, dst = row * pitch;
                    target.set(source.payload.subarray(src, src + rowBytes), dst);
                    target.fill(0, dst + rowBytes, dst + pitch);
                }
            }
            return 1;
        } catch {
            return -1;
        }
    },
});
