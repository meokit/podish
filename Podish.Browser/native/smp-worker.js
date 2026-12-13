// The owner runs lane zero. Warm only the requested peers before synchronous
// pthread startup, which cannot wait for new workers on the owner event loop.
var fiberVcpus = new URLSearchParams(globalThis.location?.search).get('vcpus');
var fiberSmpWorkerCount = /^[2-4]$/.test(fiberVcpus) ? Number(fiberVcpus) - 1 : 0;

// Use the fingerprinted native module itself, including during a cached
// upgrade. Emscripten's default relative dotnet.native.js does not exist.
Module['mainScriptUrlOrBlob'] = import.meta.url;
