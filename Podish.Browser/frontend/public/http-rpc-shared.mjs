export const HTTP_RPC_SLOT_COUNT = 32
export const HTTP_RPC_REQUEST_TEXT_CAPACITY = 4096
export const HTTP_RPC_CHUNK_CAPACITY = 128 * 1024

export const HTTP_RPC_RANGE_MODE_NONE = 0
export const HTTP_RPC_RANGE_MODE_OPEN_ENDED = 1
export const HTTP_RPC_RANGE_MODE_BOUNDED = 2

export const HTTP_RPC_STATE_FREE = 0
export const HTTP_RPC_STATE_BEGIN_PENDING = 1
export const HTTP_RPC_STATE_OPEN = 2
export const HTTP_RPC_STATE_READ_PENDING = 3
export const HTTP_RPC_STATE_CHUNK_READY = 4
export const HTTP_RPC_STATE_EOF = 5
export const HTTP_RPC_STATE_ERROR = 6
export const HTTP_RPC_STATE_CANCELLED = 7
const HTTP_RPC_STATE_ALLOCATING = 8
const HTTP_RPC_STATE_PUBLISHING = 9
const HTTP_RPC_STATE_CLOSING = 10

export const HTTP_RPC_OPCODE_STREAM_GET = 1

export const HTTP_RPC_RESULT_OK = 0
export const HTTP_RPC_RESULT_TIMEOUT = -1
export const HTTP_RPC_RESULT_NETWORK_ERROR = -2
export const HTTP_RPC_RESULT_TOO_LARGE = -3
export const HTTP_RPC_RESULT_PENDING = -4
export const HTTP_RPC_RESULT_NO_FREE_SLOT = -5
export const HTTP_RPC_RESULT_INVALID_REQUEST = -6
export const HTTP_RPC_RESULT_CANCELLED = -7
export const HTTP_RPC_RESULT_URL_TOO_LONG = -8

export const HTTP_RPC_FLAG_STARTED = 1 << 0
export const HTTP_RPC_FLAG_CHUNK_READY = 1 << 1
export const HTTP_RPC_FLAG_EOF = 1 << 2
export const HTTP_RPC_FLAG_ERROR = 1 << 3
export const HTTP_RPC_FLAG_CANCELLED = 1 << 4

const HEADER_NEXT_REQUEST_ID_INDEX = 0
const HEADER_I32_COUNT = 1
const SLOT_META_I32_COUNT = 17

const SLOT_META_STATE = 0
const SLOT_META_REQUEST_ID = 1
const SLOT_META_OPCODE = 2
const SLOT_META_FLAGS = 3
const SLOT_META_REQUESTED_LENGTH = 4
const SLOT_META_STATUS_CODE = 5
const SLOT_META_RESULT_CODE = 6
const SLOT_META_RESPONSE_LENGTH = 7
const SLOT_META_TIMEOUT_MS = 8
const SLOT_META_URL_LENGTH = 9
const SLOT_META_RANGE_MODE = 10
const SLOT_META_RANGE_START_LOW = 11
const SLOT_META_RANGE_START_HIGH = 12
const SLOT_META_RANGE_LENGTH = 13
const SLOT_META_CLOSE_PENDING = 14
const SLOT_META_DESTINATION = 15
const SLOT_META_READ_GENERATION = 16

const METADATA_BYTES = HTTP_RPC_SLOT_COUNT * SLOT_META_I32_COUNT * 4
const REQUEST_BYTES = HTTP_RPC_SLOT_COUNT * HTTP_RPC_REQUEST_TEXT_CAPACITY
export const HTTP_RPC_STORAGE_BYTES = HEADER_I32_COUNT * 4 + METADATA_BYTES + REQUEST_BYTES

export function createHttpRpcStorage() {
    return new SharedArrayBuffer(HTTP_RPC_STORAGE_BYTES)
}

export function attachHttpRpcController(buffer, byteOffset = 0) {
    if (!(buffer instanceof SharedArrayBuffer) || !Number.isSafeInteger(byteOffset) || byteOffset < 0 ||
        byteOffset % 4 || byteOffset + HTTP_RPC_STORAGE_BYTES > buffer.byteLength)
        throw new RangeError('HTTP RPC descriptors outside shared memory')
    const header = new Int32Array(buffer, byteOffset, HEADER_I32_COUNT)
    const metadataOffset = byteOffset + HEADER_I32_COUNT * 4
    const metadata = new Int32Array(buffer, metadataOffset, HTTP_RPC_SLOT_COUNT * SLOT_META_I32_COUNT)
    const requestArena = new Uint8Array(buffer, metadataOffset + METADATA_BYTES, REQUEST_BYTES)

    function slotBase(slotId) {
        return slotId * SLOT_META_I32_COUNT
    }

    function slotFieldIndex(slotId, field) {
        return slotBase(slotId) + field
    }

    function requestOffsetForSlot(slotId) {
        return slotId * HTTP_RPC_REQUEST_TEXT_CAPACITY
    }

    function load(slotId, field) {
        return Atomics.load(metadata, slotFieldIndex(slotId, field))
    }

    function store(slotId, field, value) {
        Atomics.store(metadata, slotFieldIndex(slotId, field), value)
    }

    function resetSlot(slotId) {
        const base = slotBase(slotId)
        for (let index = 1; index < SLOT_META_I32_COUNT; index += 1)
            Atomics.store(metadata, base + index, 0)
        Atomics.store(metadata, base + SLOT_META_STATE, HTTP_RPC_STATE_FREE)
    }

    function getSlotState(slotId) {
        return Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_STATE)) | 0
    }

    function setFlags(slotId, flags) {
        Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_FLAGS), flags | 0)
    }

    function getFlags(slotId) {
        return Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_FLAGS)) | 0
    }

    function takeRequestId() {
        let value = Atomics.load(header, HEADER_NEXT_REQUEST_ID_INDEX)
        while (value < 0x7fffffff) {
            const observed = Atomics.compareExchange(header, HEADER_NEXT_REQUEST_ID_INDEX, value, value + 1)
            if (observed === value)
                return value + 1
            value = observed
        }
        return HTTP_RPC_RESULT_INVALID_REQUEST
    }

    function tryBeginStreamRequest(urlBytes, rangeMode = HTTP_RPC_RANGE_MODE_NONE, rangeStartLow = 0, rangeStartHigh = 0, rangeLength = -1, timeoutMs = -1, asynchronous = false) {
        if (!(urlBytes instanceof Uint8Array))
            throw new TypeError('urlBytes must be a Uint8Array')
        if (urlBytes.length > HTTP_RPC_REQUEST_TEXT_CAPACITY)
            return HTTP_RPC_RESULT_URL_TOO_LONG
        if (rangeMode !== HTTP_RPC_RANGE_MODE_NONE
            && rangeMode !== HTTP_RPC_RANGE_MODE_OPEN_ENDED
            && rangeMode !== HTTP_RPC_RANGE_MODE_BOUNDED)
            return HTTP_RPC_RESULT_INVALID_REQUEST
        if (rangeMode === HTTP_RPC_RANGE_MODE_NONE && rangeLength >= 0)
            return HTTP_RPC_RESULT_INVALID_REQUEST
        if (rangeMode === HTTP_RPC_RANGE_MODE_BOUNDED && rangeLength < 0)
            return HTTP_RPC_RESULT_INVALID_REQUEST

        // Leave a slot available for synchronous callers such as the mmap pager.
        const firstSlot = asynchronous ? 1 : 0
        for (let slotId = firstSlot; slotId < HTTP_RPC_SLOT_COUNT; slotId += 1) {
            const stateIndex = slotFieldIndex(slotId, SLOT_META_STATE)
            if (Atomics.compareExchange(metadata, stateIndex, HTTP_RPC_STATE_FREE, HTTP_RPC_STATE_ALLOCATING) !== HTTP_RPC_STATE_FREE)
                continue

            const requestId = takeRequestId()
            if (requestId < 0) {
                resetSlot(slotId)
                return requestId
            }
            const requestBase = requestOffsetForSlot(slotId)
            requestArena.fill(0, requestBase, requestBase + HTTP_RPC_REQUEST_TEXT_CAPACITY)
            requestArena.set(urlBytes, requestBase)

            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_REQUEST_ID), requestId)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_OPCODE), HTTP_RPC_OPCODE_STREAM_GET)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_REQUESTED_LENGTH), 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_STATUS_CODE), 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_RESULT_CODE), 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_RESPONSE_LENGTH), 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_TIMEOUT_MS), timeoutMs | 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_URL_LENGTH), urlBytes.length | 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_RANGE_MODE), rangeMode | 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_RANGE_START_LOW), rangeStartLow | 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_RANGE_START_HIGH), rangeStartHigh | 0)
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_RANGE_LENGTH), rangeLength | 0)
            setFlags(slotId, 0)
            Atomics.store(metadata, stateIndex, HTTP_RPC_STATE_BEGIN_PENDING)
            return requestId
        }

        console.warn(`[http-rpc/shared] allocate-failed urlLength=${urlBytes.length} rangeMode=${rangeMode} rangeLength=${rangeLength}`)
        return HTTP_RPC_RESULT_NO_FREE_SLOT
    }

    function findSlotByRequestId(requestId) {
        if (!requestId)
            return -1
        for (let slotId = 0; slotId < HTTP_RPC_SLOT_COUNT; slotId += 1) {
            if ((Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_REQUEST_ID)) | 0) !== (requestId | 0))
                continue
            const state = getSlotState(slotId)
            if (state === HTTP_RPC_STATE_FREE || state === HTTP_RPC_STATE_CLOSING)
                continue
            return slotId
        }
        return -1
    }

    function getRequestFlags(requestId) {
        const slotId = findSlotByRequestId(requestId)
        if (slotId < 0)
            return 0
        return getFlags(slotId)
    }

    function readBeginRequest(slotId) {
        if (slotId < 0 || slotId >= HTTP_RPC_SLOT_COUNT)
            return null
        const state = getSlotState(slotId)
        if (state !== HTTP_RPC_STATE_BEGIN_PENDING || Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_CLOSE_PENDING)))
            return null

        const requestId = Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_REQUEST_ID)) | 0
        const opcode = Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_OPCODE)) | 0
        const urlLength = Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_URL_LENGTH)) | 0
        const timeoutMs = Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_TIMEOUT_MS)) | 0
        const rangeMode = Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_RANGE_MODE)) | 0
        const rangeStartLow = Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_RANGE_START_LOW)) >>> 0
        const rangeStartHigh = Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_RANGE_START_HIGH)) >>> 0
        const rangeLength = Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_RANGE_LENGTH)) | 0
        const requestBase = requestOffsetForSlot(slotId)
        const urlBytes = requestArena.slice(requestBase, requestBase + urlLength)

        return {
            slotId,
            state,
            requestId,
            opcode,
            urlBytes,
            timeoutMs,
            rangeMode,
            rangeStartLow,
            rangeStartHigh,
            rangeLength,
        }
    }

    function readPendingChunkRequest(slotId, requestId, generation) {
        if (slotId < 0 || slotId >= HTTP_RPC_SLOT_COUNT ||
            getSlotState(slotId) !== HTTP_RPC_STATE_READ_PENDING ||
            load(slotId, SLOT_META_REQUEST_ID) !== requestId ||
            load(slotId, SLOT_META_READ_GENERATION) !== generation)
            return null

        return {
            slotId,
            requestId,
            generation,
            destination: load(slotId, SLOT_META_DESTINATION) >>> 0,
            requestedLength: load(slotId, SLOT_META_REQUESTED_LENGTH),
        }
    }

    function claimPublish(slotId, requestId, generation) {
        if (slotId < 0 || slotId >= HTTP_RPC_SLOT_COUNT || load(slotId, SLOT_META_REQUEST_ID) !== requestId)
            return false
        const state = generation === undefined ? HTTP_RPC_STATE_BEGIN_PENDING : HTTP_RPC_STATE_READ_PENDING
        if (generation !== undefined && load(slotId, SLOT_META_READ_GENERATION) !== generation)
            return false
        return Atomics.compareExchange(metadata, slotFieldIndex(slotId, SLOT_META_STATE),
            state, HTTP_RPC_STATE_PUBLISHING) === state
    }

    function finishPublish(slotId, state, flags, result, length = 0) {
        store(slotId, SLOT_META_RESULT_CODE, result)
        store(slotId, SLOT_META_RESPONSE_LENGTH, length)
        setFlags(slotId, flags)
        const index = slotFieldIndex(slotId, SLOT_META_STATE)
        Atomics.store(metadata, index, state)
        Atomics.notify(metadata, index)
    }

    function markStarted(slotId, requestId) {
        if (!claimPublish(slotId, requestId))
            return false
        finishPublish(slotId, HTTP_RPC_STATE_OPEN, HTTP_RPC_FLAG_STARTED, HTTP_RPC_RESULT_OK)
        return true
    }

    function writeChunk(request, payload, backing) {
        const {slotId, requestId, generation} = request
        if (!claimPublish(slotId, requestId, generation))
            return false

        // The owner's pin stays alive through PUBLISHING. The page claims
        // and writes in one synchronous turn, after all reads have settled.
        const destination = load(slotId, SLOT_META_DESTINATION) >>> 0
        const capacity = load(slotId, SLOT_META_REQUESTED_LENGTH)
        try {
            if (!(backing instanceof SharedArrayBuffer) || !(payload instanceof Uint8Array) ||
                destination + capacity > backing.byteLength || payload.byteLength > capacity)
                throw new RangeError('HTTP RPC destination outside the published buffer')
            new Uint8Array(backing, destination, payload.byteLength).set(payload)
        } catch {
            publishFailure(slotId, HTTP_RPC_RESULT_INVALID_REQUEST)
            return false
        }
        finishPublish(slotId, HTTP_RPC_STATE_CHUNK_READY, HTTP_RPC_FLAG_STARTED | HTTP_RPC_FLAG_CHUNK_READY,
            HTTP_RPC_RESULT_OK, payload.byteLength)
        return true
    }

    function markEof(slotId, requestId, generation) {
        if (!claimPublish(slotId, requestId, generation))
            return false
        finishPublish(slotId, HTTP_RPC_STATE_EOF, HTTP_RPC_FLAG_STARTED | HTTP_RPC_FLAG_EOF, HTTP_RPC_RESULT_OK)
        return true
    }

    function publishFailure(slotId, resultCode) {
        const cancelled = resultCode === HTTP_RPC_RESULT_CANCELLED
        finishPublish(slotId, cancelled ? HTTP_RPC_STATE_CANCELLED : HTTP_RPC_STATE_ERROR,
            HTTP_RPC_FLAG_STARTED | (cancelled ? HTTP_RPC_FLAG_CANCELLED : HTTP_RPC_FLAG_ERROR), resultCode)
    }

    function completeFailure(slotId, requestId, resultCode, generation) {
        if (!claimPublish(slotId, requestId, generation))
            return false
        publishFailure(slotId, resultCode)
        return true
    }

    function tryReadStreamChunk(requestId, destination, destinationLength, schedule) {
        if (!destination || destinationLength <= 0)
            return HTTP_RPC_RESULT_INVALID_REQUEST

        const slotId = findSlotByRequestId(requestId)
        if (slotId < 0)
            return HTTP_RPC_RESULT_INVALID_REQUEST

        const state = getSlotState(slotId)
        if (state === HTTP_RPC_STATE_BEGIN_PENDING || state === HTTP_RPC_STATE_READ_PENDING ||
            state === HTTP_RPC_STATE_PUBLISHING)
            return HTTP_RPC_RESULT_PENDING

        if (state === HTTP_RPC_STATE_OPEN) {
            const generation = load(slotId, SLOT_META_READ_GENERATION) + 1
            if (generation > 0x7fffffff)
                return HTTP_RPC_RESULT_INVALID_REQUEST
            store(slotId, SLOT_META_READ_GENERATION, generation)
            store(slotId, SLOT_META_DESTINATION, destination)
            store(slotId, SLOT_META_REQUESTED_LENGTH, Math.min(destinationLength, HTTP_RPC_CHUNK_CAPACITY))
            Atomics.store(metadata, slotFieldIndex(slotId, SLOT_META_STATE), HTTP_RPC_STATE_READ_PENDING)
            schedule(slotId, requestId, generation)
            return HTTP_RPC_RESULT_PENDING
        }

        if (state === HTTP_RPC_STATE_CHUNK_READY) {
            const length = load(slotId, SLOT_META_RESPONSE_LENGTH)
            if ((load(slotId, SLOT_META_DESTINATION) >>> 0) !== destination || length > destinationLength)
                return HTTP_RPC_RESULT_INVALID_REQUEST

            setFlags(slotId, HTTP_RPC_FLAG_STARTED)
            store(slotId, SLOT_META_STATE, HTTP_RPC_STATE_OPEN)
            return length
        }

        if (state === HTTP_RPC_STATE_EOF)
            return 0

        return load(slotId, SLOT_META_RESULT_CODE) || HTTP_RPC_RESULT_NETWORK_ERROR
    }

    function closeRequest(requestId) {
        const slotId = findSlotByRequestId(requestId)
        if (slotId < 0)
            return false

        const index = slotFieldIndex(slotId, SLOT_META_STATE)
        while (load(slotId, SLOT_META_REQUEST_ID) === requestId) {
            const state = Atomics.load(metadata, index)
            if (state === HTTP_RPC_STATE_FREE || state === HTTP_RPC_STATE_CLOSING)
                return false
            if (state === HTTP_RPC_STATE_PUBLISHING) {
                // This executes on the emulator Worker. A pending Fetch is
                // cancellable immediately. Only a claimed synchronous write
                // requires waiting before unpinning its destination.
                Atomics.wait(metadata, index, HTTP_RPC_STATE_PUBLISHING, 100)
                continue
            }
            if (Atomics.compareExchange(metadata, index, state, HTTP_RPC_STATE_CLOSING) === state) {
                store(slotId, SLOT_META_CLOSE_PENDING, 1)
                return true
            }
        }
        return false
    }

    function reclaimClosedRequests() {
        let reclaimed = false
        for (let slotId = 0; slotId < HTTP_RPC_SLOT_COUNT; slotId += 1) {
            if (!Atomics.load(metadata, slotFieldIndex(slotId, SLOT_META_CLOSE_PENDING)))
                continue
            resetSlot(slotId)
            reclaimed = true
        }
        return reclaimed
    }

    return {
        buffer,
        slotCount: HTTP_RPC_SLOT_COUNT,
        getSlotState,
        getRequestFlags,
        tryBeginStreamRequest,
        findSlotByRequestId,
        readBeginRequest,
        readPendingChunkRequest,
        markStarted,
        writeChunk,
        markEof,
        completeFailure,
        tryReadStreamChunk,
        closeRequest,
        reclaimClosedRequests,
    }
}
