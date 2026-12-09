import { GlesOp } from "./gles-contract.mjs";

// Trusted host-to-host descriptors, never decoded from a guest wire directly.
export const MaxResidentUploadBytes = 64 * 1024 * 1024;
export const MaxResidentUploadSegments = MaxResidentUploadBytes / 4096 + 1;
export const MaxResidentBufferBytes = 16 * 1024 * 1024;

// Buffer payloads retain the existing other-transfer cap and exact wire size.
// GLES target/offset/usage/binding validation stays in the native entry.
export function residentBufferUpload(op, args, length) {
    if (!(args instanceof Uint32Array) || !Number.isInteger(length) ||
        length < 4096 || length > MaxResidentBufferBytes)
        return false;
    if (op === GlesOp.GlBufferData) return args[1] === length;
    if (op === GlesOp.GlBufferSubData) return args[2] === length;
    // Managed mapping lookup supplies the genuine ANGLE mapping pointer
    // (word 10) and its retained length (word 9), never Guest pointer words.
    if (op === GlesOp.GlUnmapBuffer)
        return args[10] !== 0 && args[9] === length;
    if (op === GlesOp.GlFlushMappedBufferRange)
        return args[10] !== 0 && args[9] <= MaxResidentBufferBytes &&
            args[1] <= args[9] && args[2] === length && length <= args[9] - args[1];
    return false;
}

export function residentUploadCommand(op, args, length) {
    return op === GlesOp.GlTexImage2D || op === GlesOp.GlTexSubImage2D ||
        residentBufferUpload(op, args, length);
}

// Conservative initial experimental policy: the measured small uploads
// usually finish within 0.5 ms. Larger copies immediately defer.
export function residentUploadWaitUs(length, override) {
    if (override === null || override === undefined)
        return length <= 256 * 1024 ? 500 : 0;
    const parsed = Number(override);
    return Number.isFinite(parsed) ? Math.min(2000, Math.max(0, parsed)) : 0;
}

export function residentUploadSource(backing, descriptors, length) {
    if (!(backing instanceof SharedArrayBuffer) || !(descriptors instanceof Uint32Array) ||
        !Number.isInteger(length) || length <= 0 || length > MaxResidentUploadBytes ||
        !descriptors.length || descriptors.length % 2 ||
        descriptors.length / 2 > MaxResidentUploadSegments)
        return null;
    let total = 0;
    const segments = [];
    for (let i = 0; i < descriptors.length; i += 2) {
        const offset = descriptors[i], count = descriptors[i + 1];
        if (!count || offset > backing.byteLength || count > backing.byteLength - offset ||
            count > length - total)
            return null;
        segments.push(new Uint8Array(backing, offset, count));
        total += count;
    }
    return total === length ? { segments, length } : null;
}

export function copyResidentUpload(source) {
    const payload = new Uint8Array(source.length);
    let offset = 0;
    for (const segment of source.segments) {
        payload.set(segment, offset);
        offset += segment.length;
    }
    return payload;
}
