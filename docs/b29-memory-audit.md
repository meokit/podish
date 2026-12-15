# B29 内存审计（Native ARM/i386 与 Browser）

本文以 `9962edd4` 的 B28 实现为基线。调度与轮次边界见[调度审计](b29-scheduler-audit.md)，后续分工见[独立 worker 计划](native-rust-workers.md)。第 1 至 3 节描述现状，第 4 节分析解除汇合的风险，第 5 至 7 节列出测试覆盖和迁移条件。

## 1. 现状安全边界

当前多 lane 执行由托管调度器组织。[KernelScheduler.cs](../Fiberish.Core/Core/KernelScheduler.cs) 选任务，[KernelScheduler.AArch64Smp.cs](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs) 和 [KernelScheduler.BrowserSmp.cs](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs) 运行轮次。调度线程（owner）在常规映射变更、COW、VMA 编辑和托管完成处理前汇合相关 lane。Native AArch64 worker 可在执行期间发布受限的缺页结果。

### 1.1 受限的 Native AArch64 共享 MM 缺页路径

- [Engine.AArch64Smp.cs](../Fiberish.Core/Core/Engine.AArch64Smp.cs) 的 `TryHandleParallelArmFault` 只接受带 `Restartable` 的读、取指和按需分配零页的写缺页，再调用 [VMAManager.ParallelFaults.cs](../Fiberish.Core/Memory/VMAManager.ParallelFaults.cs) 的共享或独占 fault 路径。
- 共享 resident file fault 在 `ParallelFaultGate` 下检查 VMA、稳定 backing、无绑定、无 pending remap 和无 write-protect，保留不可变页的 mapping 引用并登记 `PageMapping`。native `install_resident_arm_file_fault_page` 调用 [arm_mmu.cpp](../libfibercpu/src/mem/arm_mmu.cpp) 的 `stage_arm_fault_page`，在 `staged.lock` 下准备缺失的页表路径、登记 `entries` 和 `resident_file_backings`，用 release 写发布 `pending`，不改基础 `arm_pages` 或 `host_page_aliases`。共享 demand-zero fault 在 gate 内复验 `CanInstallLivePage` 后由 `PublishLivePage` 写 `VmAnonVma`、`PageMapping` 和 staged 页，只接受 private anonymous zero backing 的无页 VMA。
- 基础页表由 [arm_mmu.cpp](../libfibercpu/src/mem/arm_mmu.cpp) 的 `commit_staged_arm_fault_pages` 在 `arm_executors == 0` 后提交，按需接入预备的页表路径，更新 `host_page_aliases`，对可执行页清理相应 lane 的代码缓存。每个已提交的映射还需发布 TLB 失效，`prepare_staged_arm_fault_pages` 在轮次前预留 alias 容量。
- 该路径不允许任意 `mmap`、`mprotect`、`munmap`、VMA split、fork+COW 只读封印或页替换。`find_arm_page` 通过 `pending` 和 `find_staged_arm_fault_page` 读取 staged 条目，`std::unordered_map` 扩容保留已借出条目的地址。owner 必须等借用者全部返回后才能清空该表。
- i386 没有同类的共享 fault 发布路径。[mmu.h](../libfibercpu/src/mem/mmu.h) 中每个 lane 使用自己的 `I386LaneCodeCache`。跨 lane 缓存清理和 `i386_private_claims` 的变更受执行边界保护，`invalidate_i386_parallel_code` 断言没有并行 executor。Browser worker 走 Rust 服务与 owner 重放，不套用 `ArmFaultPages` 结论。

### 1.2 不变式与失效条件

| 现状安全边界 | 按 lane 独立执行后可能失效的条件 |
| --- | --- |
| 基础页表、`host_page_aliases`、`i386_private_claims` 只在 owner 或单 lane 条件下改写 | lane 并发 map、protect、unmap、remap、COW、fork，其他 lane 读页表或 alias |
| TLB/代码环写者串行，每 lane 缓存由本 lane 执行，owner 只在 executor 为零时清理 | 两个 lane 同时发布，长运行 lane 不在安全点消费，或 owner 直接改其他 lane 缓存 |
| managed `VmaList`/`VmArea` 与 Rust `Index` 编辑由 owner 串行 | owner split/unmap/mprotect 时其他 lane 缺页读取 |
| fork 设置只读保护时相关 lane 已汇合。其他引擎重新运行时消费待处理的失效 | 父 MM 或另一 core 在发布后仍用旧写 TLB，或目标 lane 在旧 decoded/JIT 块中执行 |
| 不可变 resident reader lease 在退役前退出 | owner 持页槽锁等待 reader，reader 或回调再取 owner/MM 锁 |
| Browser promotion 只在整轮完成后写 `BrowserPairPages`，Native JIT 回收等 `activities == kFlushing` | promotion 时标量快路径 lane 仍访问同一 backing，或按 lane 释放后仍用整轮 lease 回收 |

### 1.3 编译开关、vCPU 数与 guard 域

- [KernelScheduler.AArch64Smp.cs](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs) 由 `FIBER_AARCH64_SMP`/`FIBER_I386_SMP` 编译，AArch64 多核路径在 `AArch64VirtualCpuCount > 1` 且有候选任务时按需创建 `GuestVirtualCpus`。i386 路径另查 `I386VirtualCpuCount`。SMP 多 lane 轮次经 `BeginGuestExecution`/`EnterGuestScope` 和 `MemoryLifetimeScope.Enter` 为涉及的每个 `MemoryRuntimeContext` 取 guard。vCPU 为 1 时 [KernelScheduler.cs](../Fiberish.Core/Core/KernelScheduler.cs) `RunLoop` 跳过 `GuestVirtualCpus` 调 `RunSlice`。`RunSoloAArch64Slice` 在单步或指令预算不超过 1 时直接调用 `RunAArch64GuestSlice`。Browser 单 vCPU 也直接走此路径。其余情况调用 `BeginGuestExecution`。
- 编译期非 SMP 的 [FiberTask.cs](../Fiberish.Core/Core/FiberTask.cs) `RunSlice` 没有 `MemoryLifetimeScope`，部分映射变更入口另有 `EnterRetirementGuard`，不能据此推断整个 guest 执行期都受保护。
- [MemoryLifetime.cs](../Fiberish.Core/Memory/MemoryLifetime.cs) 按 `MemoryRuntimeContext` 建立回收域，一个域可以包含多个 MM。`VMAManager.MappingOwnerId` 是 ack 的 space 键，guard ID 是 context 内租约。`EnterGuestScope` 收集本次 task 的 context，同一 context 内两个独立 MM 会互延迟 deferred backing 回收，但这是复用延迟，本身不阻塞无关 guest 执行，不同 context 独立。

## 2. 观测机制

### 2.1 TLB 环、代码环与 lane 代码缓存

- [mmu.h](../libfibercpu/src/mem/mmu.h) 的 `MmuCore::RuntimeTlbShootdownRing` 只有普通 `guest_pages[1024]` 和 `write_seq`。写者为 `publish_runtime_tlb_flush_*` 和 [arm_mmu.cpp](../libfibercpu/src/mem/arm_mmu.cpp) 的 `invalidate_arm_tlb_*`，读者为 `sync_runtime_tlb_shootdowns`/`sync_arm_tlb_shootdowns`。`Mmu::runtime_tlb_read_seq` 与 `ArmMmuRuntime::tlb_read_seq` 是本 lane 游标，不向写者确认。批量去重窗口在调用方 `Mmu` 内，全量刷新增 `capacity + 1`，共享字段无原子和 release/acquire。
- TLB 消费点为 `arm_data_tlb`、`resolve_arm_*`、`try_arm_cached_data_page` 及 [bindings.cpp](../libfibercpu/src/bindings.cpp) 的 `X86_MemRead`/`X86_MemWrite`/`X86_ResolvePtrForRead`。`RunArm` 构造 `Memory` 时调用一次 `arm_data_tlb`，长热循环命中 micro-TLB/JIT fast path 不每块检查 ring。
- `ArmCodeShootdowns` 的 `backings[4096]`、`sequence`、`serial_seen` 为普通字段，首次绕回由 `Record()` 懒分配 `summary`。`publish_arm_code_shootdown` 先 `Record()` 再写 `backings[sequence++ % 4096]`，无 release 栅栏。`sync_arm_code_shootdowns` 调用点只有 `invalidate_arm_code_backings`、`flush_pending_code_cache_before_run`、`reset_code_cache`。[`RunI386` 和 `RunArm`](../libfibercpu/src/bindings.cpp) 在进入执行器前调用 `flush_pending_code_cache_before_run`，`reset_code_cache` 由 `reset_memory`、回收和 reset 调用。长循环不每块同步，owner 的 reset/invalidate 可同步当前 lane 游标。
- `prepare_arm_parallel_code_cache`、`reclaim_block_cache_at_safe_point`、`HardResetReleaseAll` 依赖 `IsExecutionActive()`/`active_arm_core_` 或轮次。`commit_staged_arm_fault_pages` 断言无 executor 后遍历 `arm_lane_code_caches` 调 `InvalidateHostPage`。i386 的 `prepare_i386_parallel_code_cache` 要求无执行者，`invalidate_i386_parallel_code` 断言无并行 lane，`publish_i386_claim` 要求 owner join，`reconcile_i386_claim` 拒绝 `IsExecutionActive()`。

### 2.2 跨 MM 别名与 coherence

- [LinuxMemoryObjects.cs](../Fiberish.Core/Memory/LinuxMemoryObjects.cs) 的 `AddressSpace`/`AnonVma` 用 `_ownerRmap`、`_rmapAttachments`、`_rmapLock` 保存跨 MM owner 别名。[HostPageRef.cs](../Fiberish.Core/Memory/HostPageRef.cs) 的 `OwnerRmapTracker` 以 `(pageIndex, hostPagePtr)` 建桶，key 含 `VMAManager`、`VmArea`、owner kind 和页索引。[pages.rs](../Fiberish.Kernel/src/pages.rs) 的 `PageReferences` 用原子计数和 `owner`/`coherence` Mutex 汇总 writer/exec owner root，`fk_page_coherence_plan/commit` 重验策略。
- `MmuCore::host_page_aliases` 只记录本 core 的 host 别名。跨 MM W^X 由 managed rmap 和 `PageReferences` 承担。`X86_CanRunCooperativePair`/`AArch64_CanShareI386Slice` 只在 cohort 准入时扫描两个 core 的 alias 表，并以普通读的 `runtime_tlb_shootdown_ring.write_seq` 做 stamp。
- [TbCoh.cs](../Fiberish.Core/Memory/TbCoh.cs) 的 `OnWriteFault` 调 `VisitTbCohExecPages`、`ApplyWx`、`MarkTbWp`，再对目标 MM `BumpCodeCacheSequence` 和 `RecordCodeCacheResetRange`。Native 分支 [coherence.rs](../Fiberish.Kernel/src/coherence.rs) `fk_coherence_batch_add` 只在 `writer != identity` 时加入目标，因此只覆盖跨 MM。同 coherence identity 的 executable 别名不入该批次，同 MM 失效依赖 native MMU 和代码缓存路径。
- `HostPageRef` 的 `TryGetOwnerBinding`、`Ptr`、`Kind` 无 `HostPageTableState.Gate` 读 slot 字段，`BindOwnerRoot`/`UnbindOwnerRoot`/`UpgradeKind` 在 `Gate` 下写普通 C# 字段。当前依赖轮次边界，独立 lane 并发 fault 与 owner 更新会成为字段竞态。

### 2.3 VMA、页表与页绑定

- [vma.rs](../Fiberish.Kernel/src/vma.rs) 的 `Index` 用 `entries: RwLock<VecDeque<Arc<Range>>>`、`generation: AtomicU64`、`Range` 原子字段和 `labels`/`registrations` Mutex。`fk_vm_find`/window 解锁后返回槽位。[VMAManager.cs](../Fiberish.Core/Memory/VMAManager.cs) 的 managed `VmaList` 是独立数组，`FindVmAreaWithoutCaching` 在 `fk_vm_find` 后读 `_vmas[index]`，两者间无 managed 锁。[edit.rs](../Fiberish.Kernel/src/vma/edit.rs) 的 `Edit::prepare` 持读锁规划，`Edit::commit` 持写锁重验 generation/owner。[pager.rs](../Fiberish.Kernel/src/vma/pager.rs) demand-zero 预约和 [pin.rs](../Fiberish.Kernel/src/vma/pin.rs) `PinPlan` 重验 generation，pin/fault 回调期间不持 `entries` 锁。
- [arm_page_table.h](../libfibercpu/src/mem/arm_page_table.h) 的 `ArmPageTable::Find` 返回 `Entry*`，`VisitMapped(..., prune)`/`AttachPreparedPath` 会替换或释放 `unique_ptr` 节点。SMP 下 `Entry::GetPermissions`/`MarkDirty` 用 relaxed `atomic_ref`，其他路径仍有普通赋值。`find_staged_arm_fault_page` 释放 `staged.lock` 后返回条目指针，之后由 owner 的 `commit_staged_arm_fault_pages` 清 map。`stage_arm_fault_page` 持 `staged.lock` 时读取 `host_page_aliases.size()`，该锁不覆盖基础别名表的所有修改。
- [page_index.rs](../Fiberish.Kernel/src/page_index.rs) 的 `PageIndex` 无内部锁，由 C# `NativePageBindingIndex._gate` 包住。[owner_pages.rs](../Fiberish.Kernel/src/owner_pages.rs) 的 `OwnerPages` 用 Mutex 和原子发布计数。[OwnerPageSlots.cs](../Fiberish.Core/Memory/OwnerPageSlots.cs) 用 `_lock`、`_immutableReadPages`、`ImmutableResidentPage._gate`、`NativeOwnerReadLease`，两 owner 锁按 `NativeOwnerPageSlots.Order` 排序。

### 2.4 缺页、fork/COW 与 pin

- [FiberTask.cs](../Fiberish.Core/Core/FiberTask.cs) 的 `Clone` 在非 `CLONE_VM` 时调 `VMAManager.Clone`、`VmArea.CopyRange`、`AnonVma.CloneForFork`、`PageMapping.AddBinding`、`RebuildPageBindingsFromNative`、`ReprotectNativeMappings`。`OwnerPageSlots.CloneInto` 按 owner 顺序锁两把 `_lock` 共享 host backing，`TryMovePage` 在 COW 时分配新 backing、复制并转移 owner root。`ReprotectNativeMappings` 只接收一个 `Engine`，`protect_mapped_range`/`protect_arm_mapped_range` 只 flush 调用引擎并发布 TLB ring，共享同一 core 的其他执行器到下次 `sync_*` 才消费。跨 core 别名另需第 2.2 节的同步。
- [VMAManager.Native.cs](../Fiberish.Core/Memory/VMAManager.Native.cs) 的 `RunNativeFault`/`ExecuteNativeFault` 经 `CopyPrivate`/`CopyBacking` 调 [VMAManager.NativeSource.cs](../Fiberish.Core/Memory/VMAManager.NativeSource.cs) 的 `CopyPinnedPage`。它 `source.TryPin()` 后分配、复制、`Unpin()`，源 pin 只保护复制内容，不禁止其他 lane 使用旧源 TLB。`InstallPrivatePageAndMap` 先更新 `VmAnonVma`/`PageMapping` 再 `EnsureNativeMapping` 并发布 TLB ring。`PreparedDemandZeroPage` 用 `_gate` 和 Rust `fk_vm_zero_transition` ticket 拒绝旧 reservation。
- [OwnerPageSlots.cs](../Fiberish.Core/Memory/OwnerPageSlots.cs) 的 `TryCopyImmutableResidentPage` 在 `ImmutableResidentPage._gate` 下借 reader lease，释放 `_gate` 后调 `ImmutableResidentPagePinned`，复制后在 `finally` 返回 lease。`Retire`/`RetireAndDrain` 持 owner `_lock` 时可能 `Monitor.Wait(_gate)` 等 reader。[VMAManager.NativePins.cs](../Fiberish.Core/Memory/VMAManager.NativePins.cs) 的 `PinPlan` 在 FFI 间执行 fault、`TryLockPageRange`/`HostLocks.TryAcquireRange` 和 pin，`_pinRoots` 由 owner 串行访问。

### 2.5 Browser promotion、pair lock 与 JIT pool

- [browser_smp.h](../libfibercpu/src/browser_smp.h) 的 `BrowserPairPages` 有 `std::array<uint8_t, 1<<20> marked` 和普通 `generation`。`Has(host)` 读 `marked[host >> 12]`，键是 Wasm32 host backing 页，不同 guest 地址和不同 MM 指向同一 backing 时共享 promotion。[memory.h](../libfibercpu/src/aarch64/memory.h) 的 `ResolveAtomic` 在宽原子未 promoted 时设置 `browser_lane->promote = host` 并 `BrowserDefer(2)`。
- [browser_smp.cpp](../libfibercpu/src/browser_smp.cpp) 的 `FinalizeBrowserSubmission` 在该池的提交成功排空后写 `marked` 并更新 `pages.generation`。`arm_data_tlb` 构造 `Memory` 时检查 Wasm 原子标记模式、页面表指针和代次。任一变化都会刷新 TLB。已运行的快路径不会持续轮询 promotion。
- `PairLockFor` 是全局 4096 条带 `atomic<uint32_t> held`。[arm_shared_memory.cpp](../libfibercpu/src/mem/arm_shared_memory.cpp) 的 `PairGuard` 自旋 32 次后 `emscripten_atomic_wait_u32`。[arm_wasm_builder.cpp](../libfibercpu/src/jit/arm_wasm_builder.cpp) 的 `EmitPairLoop` 内联同 hash CAS，自旋 8 次后退出快路径，`ArmSharedCopySlow` 每 16 字节取一次 `PairGuard`。
- [runtime_options.cpp](../libfibercpu/src/runtime_options.cpp) 的 `X86_DestroyRun` 只在启用了本机 JIT 且池存在时调用 `NativeJitPool::Stop()`。[native_jit_pool.cpp](../libfibercpu/src/jit/native_jit_pool.cpp) 的 `NativeJitExecution` 在进入本机 JIT 执行时持有池的共享引用与执行租约，`RequestFlush` 置 `kFlushing` 高 bit，worker 只在 `activities == kFlushing` 时 `Reclaim` 并递增 generation。`Stop()` 关闭 submitter、join worker、清 `kFlushing`，不检查 guest `activities`。[MemoryRuntimeContext.cs](../Fiberish.Core/Memory/MemoryRuntimeContext.cs) 的 `Dispose` 确认外部读取结束后，通过 `Lifetime.TryClose` 拒绝仍持有执行租约的关闭请求，再 `X86_DestroyRun`，随后 dispose lifetime、host pages 和 backing pool。Browser Wasm JIT 不经过这条 Native JIT 关闭路径。

## 3. 实际锁顺序、等待与回调

1. **rmap -> owner slots -> HostPage Gate。** [LinuxMemoryObjects.cs](../Fiberish.Core/Memory/LinuxMemoryObjects.cs) 的 `AddRmapAttachment`/`SyncResidentPagesForAttachmentLocked` 持 `_rmapLock` 调 `VisitResidentPagesInRange` 取 `_lock`，visitor `AddDirectRefLocked` 进入 `HostPages.AddOrUpdateRmapRef` 取 `HostPageTableState.Gate`。`AnonVma.OnPageBindingChanged` 持 `this._rmapLock` 再取 `Root._rmapLock`，同 owner 时 C# `Lock` 可重入。该链在生产绑定路径实际执行。
2. **owner slots -> immutable gate -> HostPage，等待时持锁。** [OwnerPageSlots.cs](../Fiberish.Core/Memory/OwnerPageSlots.cs) 的 `TryMovePage`/`TruncateToSize` 持 owner `_lock` 进入 `DrainImmutablePageLocked`，`RetireAndDrain` 在 `ImmutableResidentPage._gate` 下 `Monitor.Wait` 等 reader，只释放 `_gate`。`ImmutableResidentPagePinned` 只在 [ParallelResidentPageTests.cs](../Fiberish.Tests/Memory/ParallelResidentPageTests.cs) 赋值，生产不设该回调，生产 reader 是 `TryCopyImmutableResidentPage` 的短暂复制，测试用回调固定等待窗口。
3. **策略更新先释放 HostPage Gate，再取 rmap 锁。** `ApplyTbCohPolicyIfChanged` 先在 `Gate` 下 plan，释放后在 `VisitRmapRefs` 持 owner `_rmapLock`，visitor `ApplyWriterPolicyForRmapRef` 调 `mm.MarkTbWp/UnmarkTbWp` 进入 `Coherence.state` Mutex，最后再取 `Gate` commit。未观测到持 `Gate` 再取 owner `_rmapLock` 的反向路径，visitor 在 rmap 锁内执行是生产路径。
4. **ParallelFaultGate -> managed/native fault 发布。** [VMAManager.ParallelFaults.cs](../Fiberish.Core/Memory/VMAManager.ParallelFaults.cs) shared `TryInstallParallelResidentFilePage` 在 gate 内做 VMA 检查、`OwnerPageSlots` 保留、`PageMapping`/`NativePageBindingIndex` 和 native `ArmFaultPages.lock`。`TryInstallParallelDemandZeroPage` 在 gate 内调 `PublishLivePage`，`anon.SetPage` 经 `OwnerPageSlots.ReplacePage` 释放 `_lock` 后调 `AnonVma.OnPageBindingChanged`，因此实际存在 `ParallelFaultGate -> rmapLock -> HostPage.Gate`。`ParallelFileBackingRetained` 只在 `ParallelResidentPageTests` 赋值，调用点在 gate 内。`ParallelDemandZeroFault` 只在 [MixedArchitectureSmpTests.cs](../Fiberish.Tests/Core/MixedArchitectureSmpTests.cs) 和 [Elf64LoaderTests.cs](../Fiberish.Tests/Loader/Elf64LoaderTests.cs) 赋值，调用点在 gate 外。`DemandZeroPageReserved` 只在 `Elf64LoaderTests` 赋值，调用点在 gate 外。上述三个回调仅用于测试。
5. **MemoryLifetime 与 registry。** [ProcessAddressSpaceSync.cs](../Fiberish.Core/Memory/ProcessAddressSpaceSync.cs) 在 `AddressSpaceRegistryLock` 下调 Rust `EngineSet`，释放后再 `MemoryLifetime.AcknowledgeInvalidation`。[MemoryLifetime.cs](../Fiberish.Core/Memory/MemoryLifetime.cs) 的 `ReleaseOrDeferBacking`/`DrainReadyChunks` 在 Rust 锁外释放 `BackingPageHandle`。ack 只由代码缓存序列驱动，不含 `ArmMmuRuntime::tlb_read_seq` 或 `Mmu::runtime_tlb_read_seq`。
6. **VMA 与 JIT 锁。** VMA 锁包括 `entries` RwLock、`Range.labels`/`registrations`、`heap`/`pins`/`pending`、`Coherence.state` 和 `PageReferences` owner/coherence。`Edit::commit` 持 `entries.write()` 取 `registrations`/`labels`，`Edit::prepare` 持读锁取 `labels`，未发现反向取 `entries`。`NativeJitPool` 的 `shard.mutex` 只保护 cache entry，`allocation` 只保护 slab，`activities` 用原子等待，`Stop` 不持 `shard.mutex` 等 guest。

**解除汇合后可能出现的锁循环。** 若 B32 让 MM 写者持准入、owner 页锁或 HostPage 锁等待目标 lane 确认，而 lane 在缺页或 `_pageBindingChanged` 回调中再取这些锁，会形成反序等待。当前生产路径没有在 `_pageBindingChanged` 或 `TbCoh` visitor 中等待另一 lane。测试回调 `ParallelFileBackingRetained` 在 gate 内等 barrier，`ImmutableResidentPagePinned` 在 reader 回调内等 barrier，新协议必须禁止这些回调取 MM 写准入或等待确认。

## 4. 优先安全项与具体危险

| 级别 | 现状 | 按 lane 失效条件 | 建议 |
| --- | --- | --- | --- |
| P0 | 页表/staged 提交由 owner | lane 并发 map/protect/unmap/remap/COW/fork | MM 写准入+目标 lane ack，ack 路径不取写锁，等待放锁外 |
| P0 | TLB/代码环与 lane cache 串行 | 双写者、长运行不消费、并发 summary | 原子/有界发布与 release/acquire，lane inbox，溢出用 full flush epoch |
| P0 | 跨 MM 重置在下次 run 重放 | 目标仍执行旧 decoded/JIT 块 | `OnWriteFault` 显式目标，等 ack 再写，同 MM 单独失效 |
| P0 | VMA/managed 数组由 owner | 并发 split/unmap/mprotect 与缺页 | Rust 返回可保持快照/读租约，不读解锁后 slot 或混合 metadata |
| P1 | shared fault 仅受限 staged，commit 等 lane 返回 | 提前清 entries 或扩大白名单 | 保留白名单，返回句柄/复制值，commit 只清无借用目标 |
| P1 | fork/COW 只 flush 调用引擎 | 另一执行器未消费 ring 即写 | 写准入覆盖所有 alias，停止并 ack 后 `Clone` 返回，回收不持写锁等待 |
| P1 | guard 按 context，ack 按代码 | context 代 MM，代码 ack 代 TLB ack | retire 带 `(MM, generation, tlb_seq, code_seq)`，lane/MM 租约，即使没有活跃 guard 也要核对代次 |
| P1 | promotion 整轮写，JIT 整 run lease | 标量 lane 并行访问，按 lane 释放后等整 pool | promotion 原子/版本化+安全点 ack，JIT per-slab lease，明确 Stop |
| P2 | 每次只持有一条 PairLock 条带，PairGuard 不持 MM 锁 | owner 持锁等 lane 或强杀持锁 lane | 保持最底层，记录碰撞/等待，池销毁等持锁者 |

### 4.1 三个需要单独验证的次序问题

- **代码重置范围丢失窗口。** [coherence.rs](../Fiberish.Kernel/src/coherence.rs) 的 `fk_coherence_bump` 先递增并返回 sequence，调用方 `BumpCodeCacheSequence` 立即 `Lifetime.PublishInvalidation`，之后才 `RecordCodeCacheResetRange`。`fk_coherence_collect` 先读 `sequence` 再锁 `state` 过滤 reset。若 owner 串行化被移除，peer 可在 bump 之后、record 之前执行 `SyncEngineBeforeRun`，看到新 sequence，锁内没有对应 range，随后把 `AddressSpaceCodeCacheSequenceSeen` 设成新 sequence 并 ack。之后写入的 range 不会被该 peer 收集，`Prune` 还可能按 minSeen 丢弃它。`FIBER_NATIVE_KERNEL` 的 managed 路径走同一 Rust coherence，非 native fallback 的 `_pendingCodeCacheResets` 也是无锁列表。应先写可收集的 reset range 再让新 sequence 可见，或让 `collect` 返回不超过已记录边界的 current。
- **代码 ack 与 TLB 消费分离。** [ProcessAddressSpaceSync.cs](../Fiberish.Core/Memory/ProcessAddressSpaceSync.cs) 的 `UpdateInvalidationAcknowledgment` 读取 `AddressSpaceCodeCacheSequenceSeen` 后调用 `MemoryLifetime.AcknowledgeInvalidation`。[MemoryLifetimeTests.cs](../Fiberish.Tests/Memory/MemoryLifetimeTests.cs) 的 `StaleEngineWithZeroGuardsBlocksRetireUntilAcknowledged` 和 `UnmapDuringGuestExecutionDefersBackingUntilEngineAcknowledgesInvalidation` 验证代码序列的确认条件，未检查 TLB 消费游标。数据 TLB 游标未进入 ack，独立 lane 后代码 ack 可能早于 TLB 消费，backing 释放条件需要同时包含两者。
- **`NativeJitPool::Stop` 关闭条件。** 源码证明 `Stop` 拒绝新 submitter、join worker、清 `kFlushing`。[native_jit_pool_test.cpp](../tests/native/native_jit_pool_test.cpp) 的 `CheckFlushBarrier`/`CheckPartialReclamation`/`CheckGuestCaches` 证明 flush 等 guest lease、回收新 generation、运行中 guest 会观察 `FlushRequested`。`Stop` 没有等待所有 guest 租约归零。执行租约还持有共享引用，单凭 `Stop` 返回也不能推断池已析构。[MemoryRuntimeContext.cs](../Fiberish.Core/Memory/MemoryRuntimeContext.cs) 在 `X86_DestroyRun` 前检查外部读取预留并通过 `Lifetime.TryClose` 关闭 guest 准入，还需分别验证直接调用、单步重放和非 SMP 路径的执行准入。

## 5. 测试证据与缺口

下面列出各测试在源码中断言的行为与证据边界。C++ 和 Browser 测试的覆盖范围根据源码整理。

- **Rust 单测。** [mm_lifetime.rs](../Fiberish.Kernel/src/mm_lifetime.rs) 覆盖 guard/retire/publish/ack/forget/close，不覆盖 native TLB ring。[vma.rs](../Fiberish.Kernel/src/vma.rs)、[edit.rs](../Fiberish.Kernel/src/vma/edit.rs)、[mapping.rs](../Fiberish.Kernel/src/vma/mapping.rs)、[pager.rs](../Fiberish.Kernel/src/vma/pager.rs)、[pin.rs](../Fiberish.Kernel/src/vma/pin.rs) 覆盖 generation、过期编辑、demand-zero ticket、pin 回滚和 fork 布局。[pages.rs](../Fiberish.Kernel/src/pages.rs) 与 [coherence.rs](../Fiberish.Kernel/src/coherence.rs) 覆盖 owner root、coherence 过期扫描、engine set 和 range 裁剪。
- **C# 内存测试。** [MemoryLifetimeTests.cs](../Fiberish.Tests/Memory/MemoryLifetimeTests.cs) 覆盖 guard/无 guard、并发 retire/drain、Dispose 拒绝 active guard、fork+unmap、process exit forget、madvise/fault release，只验证代码 ack，未验证 TLB cursor 与 `Bump`/`Record` 窗口。[ParallelResidentPageTests.cs](../Fiberish.Tests/Memory/ParallelResidentPageTests.cs) 覆盖共享/独立 MM resident fault、并发 guest guard join drain、publication 回滚、writable alias 拒绝 immutable 读、reader 阻塞下 backing 保留，依赖测试回调 `ParallelFileBackingRetained` 和 `ImmutableResidentPagePinned`。[CowForkCloneTests.cs](../Fiberish.Tests/Memory/CowForkCloneTests.cs) 与 [CowProtectionAuditTests.cs](../Fiberish.Tests/Memory/CowProtectionAuditTests.cs) 覆盖单线程 fork/COW、zero page、quota 和 mprotect。
- **C# MMU 与 Native。** [EngineMmuTransferTests.cs](../Fiberish.Tests/Core/EngineMmuTransferTests.cs) 覆盖 COW remap、sibling publish、33/1024/1025 页 shootdown、SMC/代码失效重放和 alias 自愈，按显式 run/step 运行，不覆盖双 lane owner 修改。[I386SmpTests.cs](../Fiberish.Tests/Core/I386SmpTests.cs) 覆盖 i386 owner 重放、共享/独立 MM、REP 部分完成和 mixed cohort，未验证并发 `PageDirectory` 修改。[aarch64_mmu_test.cpp](../tests/native/aarch64_mmu_test.cpp) 的 `concurrent_sibling_code_cache` 覆盖双线程 sibling 及 host alias 写/unmap/reset 到达 sibling，写入和失效在显式 run 或汇合后发生。[aarch64_smp_memory_test.cpp](../tests/native/aarch64_smp_memory_test.cpp) 的 `TestArmShootdownOverflow` 覆盖顺序 reader/publisher 的 ring 绕回/summary/reset marker，`TestSharedResidentFileFaultInstall` 覆盖共享 staged fault、alias 拒绝和 commit 清理块，并有若干 ABA/contended/pair/JIT LSE 原子线性化测试。
- **Browser 测试。** [probe.cpp](../tests/browser/smp/probe.cpp) 的 `TestPairAliases` 覆盖两个不同 MMU 以不同 guest 地址映射同一 backing、service=2 promotion、并发 `ldaxp/stxp`/`ldxp/stlxp`/`ldadd`、mprotect 降权和 remap 后不复用 promotion。`TestBrowserPendingDispatch` 覆盖 owner 持 `PairLockFor` 时 lane 等待 `PairGuard`、fast lane 继续、pending/terminal 和错误 ticket 拒绝。
- **共同缺口。** 未覆盖并发 owner 改基础页表/alias/VMA 与运行 lane、`find_staged_arm_fault_page` 的 `Entry*` 生命周期、code ring summary 并发分配、`Bump`/`Record` 与 peer `SyncEngineBeforeRun` 交错、标量快路径并发写 `BrowserPairPages`、`PairGuard` 持锁时池销毁或跨 pool 碰撞、无 guard 下 `NativeJitPool::Stop` 的 lease 竞争。

## 6. B31/B32/B37 迁移建议与负向测试

### 6.1 批次迁移

- **B31。** Rust 持有 per-MM/per-lane 执行 grant 和目标集合。写者关闭准入并记录 generation、scope、原因，再发定向中断。lane 在安全点确认 `MM generation`、`tlb_read_seq`、代码缓存游标和 JIT generation，重复或过期确认按 generation 丢弃。写者等待确认时不得持有调度锁、MM 锁、owner 锁或 HostPage 锁。Browser、Native 单核和编译期非 SMP 都走同一协议。
- **B32。** Rust 持有每 MM 写准入、页表/alias/VMA 失效目标和代次，资源所有者只在目标 lane 确认后提交。页表、alias、`ArmFaultPages` 和 managed VMA 读取改为快照、RCU 或明确读写锁，不返回解锁后的裸 `Entry*` 或仅返回 managed 槽位。TLB ring 使用原子/有界发布协议，读游标作为 ack，溢出使用显式 full flush epoch。代码 reset 与 sequence 发布原子化。`MemoryLifetime` retire 同时等待 TLB 与代码 ack，按实际 lane/MM 建租约，不按 context 代替 MM 确认。
- **B37。** Browser promotion 按 host backing 覆盖全部别名，`marked` 和 generation 使用原子或不可变快照发布，目标 lane 在安全点观察或确认后才解除标量快路径。`NativeJitPool` 改 per-lane/per-slab lease，只停止持有旧 slab 的目标 lane，回收在确认后进行，`Stop` 明确等待 guest lease 归零或提供关闭门槛。代码缓存压力回收和 `HardResetReleaseAll` 只在对应 cache safe point 执行，i386 private claim 和 code cache 复用同一 MM 准入。

### 6.2 负向测试建议

1. 多 lane 同时发布 TLB flush 且读者落后 >1024 项，断言不丢事件、不撕裂、溢出全量 flush、读游标 ack 可见，C++ 开 ASAN/TSAN。
2. summary 懒分配与 `MayContain` 并发，`sequence++` 与槽位 store 并发，reset marker 与普通 backing 并发，断言无 UAF/漏失效。
3. 扣住目标 lane grant 执行 unmap/COW/mprotect/reprotect/fork，断言修改不提交、旧 backing 不回收、旧 TLB/代码不可用、独立 MM 继续、过期 ack 被拒。
4. 持续 `fk_vm_find`+managed `VmArea` 读并 fault，owner 并发 split/unmap/mprotect/edit/取消 reservation，断言不读错槽/混合 metadata。`ArmPageTable::Find` 与 prune/unmap 并发无 UAF。
5. `find_staged_arm_fault_page` 返回条目后暂停，owner commit 或新 fault，断言目标未完成时不清 map、条目有效。owner 等 reader 时并发 truncate/evict/COW move，断言不在 owner 锁内等无保护资源、旧 backing 保留。
6. `BumpCodeCacheSequence` 后、`RecordCodeCacheResetRange` 前 barrier 让 peer `SyncEngineBeforeRun`，断言不提前推进 seen、不释放旧 backing、range 最终消费。分测跨 MM 与同 MM executable 别名。
7. `NativeJitPool` flush/Stop 时一 lane 持旧 slab lease、另一独立 MM lane 运行，断言回收不提前、独立 lane 不受影响、迟到结果不回写。覆盖直接 C++ 与 Browser 单 vCPU。
8. 标量快路径运行中提交 Browser promotion，断言安全点确认后切换或延后，`marked/generation` 无竞争。`PairGuard` 持锁者暂停、池销毁和跨 pool 碰撞能释放或拒绝关闭。活跃 lane 持 grant/staged/read lease/JIT/PairGuard 时 Dispose、`ReleaseSharedRef`、`ForgetSpace`，断言拒绝或等待、引用额度归零、pending 保留到 TLB+代码 ack。

## 7. 限制与未决问题

- Native JIT 的关闭需要区分提交者、编译线程和正在运行的 guest。Browser 单 vCPU 另需验证 Wasm JIT 资源与执行器的关闭顺序。
- `BrowserPairPages` promotion 是否支持运行中更新还是只能整轮更新，是 B37 接口选择，当前源码和测试只证明后者。
- managed `VmaList` 与 Rust `Index` 无跨语言读快照，`fk_vm_find` 返回槽位后的 managed 读窗口需在 B32 消除。若保留少量整轮汇合，应记录原因、目标和未确认者，不把普通服务计入全局停机。
