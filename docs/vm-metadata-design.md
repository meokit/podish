# VM mapping metadata and reverse-map design review

## Current layers

| Layer | Purpose | Current representation |
| --- | --- | --- |
| VMAManager / VmArea | Address intervals, permissions, offset, COW and backing policy | Sorted array, binary search |
| Native SoftMMU | Translation and access checks on the execution path | Sparse hierarchical page tables |
| ProcessPageManager | Bind an installed guest page to its original backing and lifetime | Dictionary of 128-byte MappedPageBinding values |
| AddressSpace / AnonVma / OwnerPageSlots | Owner backing and resident pages | 64-byte ResidentPageRecord values indexed by page number |
| HostPageManager / HostPageRef | Host allocation, pins, reference and mapping counts, generation | Host page slots and pointer index |
| OwnerRmapTracker | Reverse lookup and executable/writable alias coherence | Per-page buckets, alias arrays, and an extra alias dictionary for high fanout |

The managed binding currently repeats physical-page and owner metadata already
stored in the resident record and native mapping. The reverse-map tracker
expands intersections of resident pages and VMA attachments into per-page alias
records, which is particularly expensive for libraries and fork/COW.

### Measurements

`Unsafe.SizeOf` on .NET 12 arm64 measured these values:

| Record | Struct size | Dictionary entry + bucket cost |
| --- | ---: | ---: |
| MappedPageBinding | 128 B | 148 B |
| ResidentPageRecord | 64 B | 84 B |
| OwnerRmapPageBucket | 56 B | 84 B |
| HostPageRmapRef | 32 B | — |
| Inner alias index | — | 44 B |
| HostPageSlot | 144 B | — |

Dictionary sizes do not include unused capacity, object headers, or transient
arrays during resizing. In a final 15-second Android .NET 12 allocation sample,
168.68 MB was allocated cumulatively, with about 103.90 MB (61.6%) attributed to
binding entry arrays, rmap entries/alias arrays, and owner resident entries.
This measures allocation churn rather than resident memory.

A synthetic insertion of 100,000 sequential page keys measured:

| Model | Automatic growth | Reserved capacity |
| --- | ---: | ---: |
| Current 128-byte binding | 44.67 MB | 16.08 MB |
| Hypothetical 32-byte binding | 15.70 MB | 5.65 MB |
| Current 64-byte resident record | 25.36 MB | 9.13 MB |

The compact model is a size experiment, not an integrated implementation.

## Comparable OS designs

- Linux separates VMAs (Maple Tree), file resident pages (XArray), physical
  folios, and installed PTEs. Its object-based rmap uses file/anon_vma interval
  trees to find candidate mappings from an object's page offset and validates
  actual page mappings, instead of eagerly expanding every candidate alias.
  [Process addresses](https://docs.kernel.org/mm/process_addrs.html),
  [Maple Tree](https://docs.kernel.org/core-api/maple_tree.html),
  [XArray](https://docs.kernel.org/core-api/xarray.html).
- XNU separates VM objects/maps from pmap. ARM64 PV heads represent a single
  mapping compactly and only use additional entries for multiple mappings.
  [VM architecture](https://developer.apple.com/library/archive/documentation/Darwin/Conceptual/KernelProgramming/vm/vm.html),
  [ARM64 pmap structures](https://github.com/apple-oss-distributions/xnu/blob/main/osfmk/arm/pmap/pmap_data.h).
- Windows publicly documents VADs, PFN metadata, PTEs and section objects/views.
  Its current private implementation details are not assumed.
  [VAD](https://learn.microsoft.com/en-us/windows-hardware/drivers/debuggercmds/-vad),
  [PFN](https://learn.microsoft.com/en-us/windows-hardware/drivers/debuggercmds/-pfn),
  [Section objects and views](https://learn.microsoft.com/windows-hardware/drivers/kernel/section-objects-and-views).
- QNX Neutrino is a useful MMU-enabled commercial RTOS comparison with process
  address spaces and POSIX mappings. Zephyr's VM is optional and targets more
  constrained deployments. MPU-only FreeRTOS ports have different requirements
  and are not a suitable substitute for Android process VM.
  [QNX memory management](https://qdn.qnx.com/developers/docs/7.1/com.qnx.doc.neutrino.sys_arch/topic/proc_memmgr.html),
  [Zephyr virtual memory](https://docs.zephyrproject.org/latest/kernel/memory_management/virtual_memory.html).

## Proposed staged changes

1. **Compact binding and resident records.** Remove the assigned-but-not-read
   FileIdentity copies first, then consolidate owner references and replace the
   nested resident record with a stable host-page generation handle, page
   index and flags. Aim for a 32–40-byte binding. Preserve the original owner
   identity for unmap, replacement and mremap, rather than deriving it from a
   potentially changed VMA. Extract the actually removed record under its owner
   lock when releasing it.
2. **Compact reverse-map storage.** Measure alias fanout and promotion/demotion
   counts. Inline one alias, use pooled small storage for few aliases, and add an
   indexed representation only for substantial fanout. Use hysteresis to avoid
   dictionary allocation churn; evaluate backing-slot-based alias heads.
3. **Object interval reverse map.** Represent potential mappings as owner
   interval relationships and query candidate VMAs by page offset. Separate
   potential VMA aliases, actually installed native mappings, and TbCoh state.
   Podish tracks latent executable/writable aliases even before a native PTE is
   installed; do not defer a required coherence or permission transition until
   a later fault. Retain synchronized publication, pinning, reference accounting
   and code cache invalidation.
4. **Adaptive page-index blocks.** Investigate a shared sparse page index for
   binding and resident records, with small sparse blocks and bitmap-backed
   dense blocks. Measure random pages and contiguous ranges independently.

Keep the current sorted VMA array and native page tables until profiling shows
those are limiting. Test mmap/munmap/mremap/truncate, shared mappings, fork/COW,
PROT_NONE, page generation and lifetime, SMP mapping publication, and executable
alias transitions. Measure alias fanout from one through dozens of mappings,
allocation volume, resident bytes, and dirty-range throughput.
