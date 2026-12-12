import {useCallback, useRef, useState} from 'react'
import {flushSync} from 'react-dom'

export function useAndroidCanvas() {
    const canvas = useRef(null)
    const [canvasKey, setCanvasKey] = useState(0)
    const freshCanvas = useCallback(() => {
        // A transferred canvas cannot be reused for Canvas 2D or a later session.
        flushSync(() => setCanvasKey(key => key + 1))
        return canvas.current
    }, [])
    return {canvas, canvasKey, freshCanvas}
}

export async function attachAndroidDisplay(client, freshCanvas, {preferWebGpu = true, requireWebGpu = false} = {}) {
    let canvas = freshCanvas()
    if (preferWebGpu && globalThis.navigator?.gpu && typeof WebAssembly.promising === 'function' &&
        typeof canvas.transferControlToOffscreen === 'function') {
        let attached = false
        try {
            client.attachDesktop(canvas, true)
            attached = true
        } catch (error) {
            if (requireWebGpu) throw error
            console.warn('Android could not transfer its WebGPU canvas', error)
        }
        if (attached && await client.invoke('PrepareAndroidWebGpu', [requireWebGpu])) return true
        canvas = freshCanvas()
    }
    if (requireWebGpu) throw new Error('Android WebGPU display initialization failed')
    client.attachDesktop(canvas)
    return false
}
