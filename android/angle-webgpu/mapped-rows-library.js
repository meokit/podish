// Private ANGLE/Emscripten import. The renderer only supplies its freshly
// created, mapped-at-creation CopySrc/CopyDst staging buffer and its own
// validated tight RGBA8 source. No guest pointers or public API are accepted.
mergeInto(LibraryManager.library, {
    podish_write_mapped_rows__deps: ['$WebGPU'],
    podish_write_mapped_rows__sig: 'ippiiii',
    // 0: untouched, use the original path; 1: complete; -1: fail and unmap.
    podish_write_mapped_rows: function (bufferPtr, source, rowBytes, rows, pitch, allocationSize) {
        const fallback = 0, complete = 1, failed = -1;
        const maxBytes = 64 * 1024 * 1024, minBytes = 4096, rowAlignment = 256;
        // Emscripten wasm32 parameters may arrive as signed i32.
        bufferPtr >>>= 0;
        source >>>= 0;
        rowBytes >>>= 0;
        rows >>>= 0;
        pitch >>>= 0;
        allocationSize >>>= 0;
        if (!bufferPtr || !source || !rows || !rowBytes || rowBytes % 4 ||
            rowBytes > maxBytes || pitch > maxBytes || pitch <= rowBytes ||
            pitch !== Math.ceil(rowBytes / rowAlignment) * rowAlignment ||
            allocationSize > maxBytes || rows > Math.floor(maxBytes / pitch) ||
            allocationSize !== pitch * rows)
            return failed;

        const sourceSize = rowBytes * rows;
        if (sourceSize < minBytes || source > HEAPU8.length || sourceSize > HEAPU8.length - source)
            return failed;
        // An implementation lacking the WebGPU interface cannot prove the
        // contract, so leave the buffer entirely untouched for the old path.
        if (typeof GPUBuffer !== 'function' || typeof GPUBufferUsage !== 'object')
            return fallback;

        try {
            const buffer = WebGPU.getJsObject(bufferPtr);
            const callbacks = WebGPU.Internals.bufferOnUnmaps[bufferPtr];
            if (!(buffer instanceof GPUBuffer) || buffer.mapState !== 'mapped' ||
                buffer.usage !== (GPUBufferUsage.COPY_SRC | GPUBufferUsage.COPY_DST) ||
                buffer.size !== allocationSize || !Array.isArray(callbacks) || callbacks.length !== 0)
                return failed;

            // One actual GPUBuffer mapping, not an ANGLE heap shadow. The
            // unmap remains the C++ BufferHelper's responsibility on every
            // success/failure path. Never request a second/overlapping range.
            const mapped = buffer.getMappedRange(0, allocationSize);
            if (!(mapped instanceof ArrayBuffer) || mapped.byteLength !== allocationSize)
                return failed;
            const target = new Uint8Array(mapped);
            for (let row = 0; row < rows; ++row) {
                const src = source + row * rowBytes;
                const dst = row * pitch;
                target.set(HEAPU8.subarray(src, src + rowBytes), dst);
                // Preserve the old zeroed staging padding; do not read source
                // padding or copy any extra bytes from the Wasm heap.
                target.fill(0, dst + rowBytes, dst + pitch);
            }
            return complete;
        } catch {
            // The renderer will unmap/discard, including after a partial write.
            return failed;
        }
    },
});
