# Browser tarfs small-file inline experiment

**Rejected candidate — historical experiment only.** Automatic small-file
inlining is not included in the final implementation. An experimental
converter created a separate image store, embedded selected regular-file
payloads in the existing `InlineData` field, set `DataOffset` to -1, and
regenerated the raw-block cache sidecar. It left the source untouched.
The converter and its tests were removed after measurement; existing
tarfs inline-data support is unchanged.

On the Alpine i386 GCC/CoreMark fixture from `artifacts/coremark-browser-local/wwwroot/rootfs`, the 256-byte threshold embeds 214 files (27,850 payload bytes) and adds 35,918 bytes to the indexes. A 128-byte limit embeds 102 files and adds 7,599 bytes; a 512-byte limit embeds 650 files and adds 259,048 bytes. Payloads and remaining entry metadata were compared against the original tar for every changed entry.

A single Chrome run with 100 ms added per fixture HTTP request hashed 87 configuration files, with identical hashes before and after. With the prepared-image cache off, each cold and warm run requested 53 blob ranges totaling 8,912,896 bytes in both variants. With the cache on, both variants requested 13 blob blocks totaling 13,631,488 bytes cold and zero blob bytes warm. Inline data saved no requests on this workload because other reads brought in the same ranges; the cold index transfer increased by 35,918 bytes. Timing differences in this single run cannot establish a speedup.

Do not add automatic inlining to the image builder on this evidence.
The measured cases remain in [the benchmark evidence](browser-io-evidence/measurements.json).
