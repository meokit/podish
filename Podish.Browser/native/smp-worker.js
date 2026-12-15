// Every SMP vCPU runs on a dedicated Rust-owned pthread, including lane zero.
// Prewarm all N workers before synchronous pthread startup, which cannot wait
// for new workers on the host event loop. Single-vCPU and i386 keep the inline
// path and create no workers.
var fiberVcpus = new URLSearchParams(globalThis.location?.search).get('vcpus');
var fiberSmpWorkerCount = /^[2-4]$/.test(fiberVcpus) ? Number(fiberVcpus) : 0;

// Use the fingerprinted native module itself, including during a cached
// upgrade. Emscripten's default relative dotnet.native.js does not exist.
Module['mainScriptUrlOrBlob'] = import.meta.url;
