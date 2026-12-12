// Offsets refer to the shared CoreCLR linear-memory backing, even when a
// later memory.grow exposes more pages through a different buffer object.
export function sharedRegion(storage, byteLength) {
    const {buffer, byteOffset, byteLength: available} = storage instanceof SharedArrayBuffer
        ? {buffer: storage, byteOffset: 0, byteLength: storage.byteLength}
        : storage ?? {};
    if (!(buffer instanceof SharedArrayBuffer) || !Number.isSafeInteger(byteOffset) ||
        !Number.isSafeInteger(available) || !Number.isSafeInteger(byteLength) ||
        byteOffset < 0 || byteOffset % 4 || byteLength < 0 || byteLength > available ||
        available > buffer.byteLength - byteOffset)
        throw new TypeError('Invalid shared memory region');
    return {buffer, byteOffset, byteLength};
}

export function splitSharedRegion(storage, sizes) {
    const arena = sharedRegion(storage, sizes.reduce((total, size) => total + size, 0));
    let nextOffset = arena.byteOffset;
    return sizes.map(byteLength => {
        const region = {buffer: arena.buffer, byteOffset: nextOffset, byteLength};
        nextOffset += byteLength;
        return sharedRegion(region, byteLength);
    });
}
