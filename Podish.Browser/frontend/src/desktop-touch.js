// Keep pointer ownership and the final release independent of canvas visibility.
export function desktopTouchHandlers(pointer, send, enabled = () => true) {
    function position(event) {
        const canvas = event.currentTarget
        const bounds = canvas.getBoundingClientRect()
        if (!bounds.width || !bounds.height || !canvas.width || !canvas.height)
            return null
        const scale = Math.min(bounds.width / canvas.width, bounds.height / canvas.height)
        const left = bounds.left + (bounds.width - canvas.width * scale) / 2
        const top = bounds.top + (bounds.height - canvas.height * scale) / 2
        return {
            x: Math.max(0, Math.min(canvas.width - 1, Math.floor((event.clientX - left) / scale))),
            y: Math.max(0, Math.min(canvas.height - 1, Math.floor((event.clientY - top) / scale)))
        }
    }
    function release(event) {
        const active = pointer.current
        if (!active || active.id !== event.pointerId) return
        pointer.current = null
        send(active.x, active.y, false)
    }
    return {
        onPointerDown(event) {
            if (!enabled() || !event.isPrimary || event.button !== 0 || pointer.current !== null) return
            const coordinates = position(event)
            if (!coordinates) return
            event.preventDefault()
            event.currentTarget.setPointerCapture(event.pointerId)
            pointer.current = {id: event.pointerId, ...coordinates}
            send(coordinates.x, coordinates.y, true)
        },
        onPointerMove(event) {
            const active = pointer.current
            if (!active || active.id !== event.pointerId) return
            const coordinates = position(event)
            if (!coordinates) return
            pointer.current = {id: active.id, ...coordinates}
            send(coordinates.x, coordinates.y, true)
        },
        onPointerUp: release,
        onPointerCancel: release,
        onLostPointerCapture: release
    }
}

// Backpressure must not leave BTN_TOUCH pressed. Coalesce motion while the
// ring is full, retain transitions in order, and retry the latest state.
export function createTouchQueue(write, schedule = setTimeout, cancel = clearTimeout) {
    const pending = []
    let timer = null, disposed = false
    function drain() {
        timer = null
        while (!disposed && pending.length && write(pending[0])) pending.shift()
        if (!disposed && pending.length) timer = schedule(drain, 16)
    }
    return {
        push(x, y, pressed) {
            if (disposed) return
            const next = {x, y, pressed}
            if (pending.length && pending[pending.length - 1].pressed === pressed)
                pending[pending.length - 1] = next
            else {
                // A stalled guest can miss old taps, but not the final state.
                if (pending.length === 64) pending.splice(0, pending.length)
                pending.push(next)
            }
            if (timer === null) drain()
        },
        dispose() {
            disposed = true
            if (timer !== null) cancel(timer)
            timer = null
            pending.length = 0
        }
    }
}
