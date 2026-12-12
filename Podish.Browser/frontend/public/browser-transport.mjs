import {attachQueue, getRequiredBytes} from './sab-ring.mjs';
import {splitSharedRegion} from './shared-region.mjs';
import {attachTunnelControl, attachTunnelRing, TUNNEL_CONTROL_BYTES, TUNNEL_RING_BYTES} from './tunnel-sab.mjs';
import {attachHttpRpcController, HTTP_RPC_STORAGE_BYTES} from './http-rpc-shared.mjs';

const inputCapacity = 64 * 1024;
const outputCapacity = 1024 * 1024;
const logCapacity = 512 * 1024;
const sizes = [getRequiredBytes(inputCapacity), getRequiredBytes(outputCapacity), getRequiredBytes(logCapacity),
    TUNNEL_RING_BYTES, TUNNEL_RING_BYTES, TUNNEL_CONTROL_BYTES, 2 * Int32Array.BYTES_PER_ELEMENT,
    HTTP_RPC_STORAGE_BYTES];
export const browserTransportBytes = sizes.reduce((total, size) => total + size, 0);
const streamSizes = capacity => [getRequiredBytes(capacity), getRequiredBytes(capacity), 8];

export function streamTransportBytes(capacity) {
    return streamSizes(capacity).reduce((total, size) => total + size, 0);
}

export function splitStreamTransport(arena, capacity) {
    const [ingressBuffer, egressBuffer, controlBuffer] = splitSharedRegion(arena, streamSizes(capacity));
    return {ingressBuffer, egressBuffer, controlBuffer};
}

export function attachBrowserTransport(arena) {
    const [input, output, log, tunnelIngress, tunnelEgress, tunnelControl, frame, http] = splitSharedRegion(arena, sizes);
    return {
        input: attachQueue(input, inputCapacity),
        output: attachQueue(output, outputCapacity),
        log: attachQueue(log, logCapacity),
        tunnelIngress: attachTunnelRing(tunnelIngress),
        tunnelEgress: attachTunnelRing(tunnelEgress),
        tunnelControl: attachTunnelControl(tunnelControl),
        frame: new Int32Array(frame.buffer, frame.byteOffset, 2),
        httpRpc: attachHttpRpcController(http.buffer, http.byteOffset),
    };
}
