import {attachBrowserTransport, browserTransportBytes} from '../public/browser-transport.mjs'

export function sharedTransportFixture() {
    const offset = 128
    const initial = Math.ceil((offset + browserTransportBytes) / 65536)
    const memory = new WebAssembly.Memory({initial, maximum: initial + 1, shared: true})
    const sharedHostControl = {buffer: memory.buffer, byteOffset: 64}
    const hostTransport = {buffer: memory.buffer, byteOffset: offset, byteLength: browserTransportBytes}
    return {
        memory,
        data: {type: 'ready', sharedHostControl, hostTransport},
        transport: attachBrowserTransport(hostTransport),
    }
}
