#pragma once

#include "cpu_slice.h"
#include "kernel_dispatch.h"
#include "syscall_frame.h"

#ifdef __cplusplus
#include <cstddef>
#include <cstdint>
namespace fiberish {
struct EmuState;
struct BasicBlock;
}  // namespace fiberish
typedef fiberish::EmuState EmuState;
typedef fiberish::BasicBlock BasicBlock;
struct X86_MmuHandle;
struct X86_RunContext;
#else
#include <stddef.h>
#include <stdint.h>
typedef struct EmuState EmuState;
typedef struct BasicBlock BasicBlock;
typedef struct X86_MmuHandle X86_MmuHandle;
typedef struct X86_RunContext X86_RunContext;
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Browser-only shared linear-memory host interrupt ABI (fixed native
// storage for the lifetime of the Wasm instance).
uintptr_t X86_BrowserSharedControlAddress();
uint32_t X86_BrowserIrqTake(uint32_t mask);
uint32_t X86_BrowserIrqWait(uint32_t mask, int timeout_ms);
void X86_BrowserIrqSignal(uint32_t bits);
// Read-only host/JIT pending probe for managed Browser mode-3 renewal. Safe
// while workers are active: atomically loads BrowserIrqFlags without
// consuming/clearing any IRQ, and checks JIT receipt/event-loop state without
// PollWasmJit/Reap or host callbacks. Nonzero means actionable host work
// selected by runnable_mask is pending or JIT work is pending. The managed
// bridge computes runnable_mask from the same live waiters/tunnel/reply state
// as PollPendingInterrupts, so stale gated bits cannot disable renewal.
int X86_BrowserRenewalPending(uint32_t runnable_mask);

typedef struct {
    uint32_t guest_page;
    uint8_t perms;
    uint8_t flags;
    uint16_t reserved;
    void* host_page;
} X86_PageMapping;

typedef struct {
    uint64_t guest_page;
    uint8_t perms;
    uint8_t flags;
    uint16_t reserved;
    void* host_page;
} AArch64_PageMapping;

typedef int (*AArch64_FaultHandler)(EmuState*, uint64_t address, int access, void* userdata);
typedef void (*AArch64_MemHook)(EmuState*, uint64_t address, uint32_t size, int write, uint64_t value, void* userdata);

enum { X86_PAGE_FLAG_DIRTY = 1 << 0 };

// Creation / Destruction
enum { X86_CREATE_NO_FATAL_SIGNAL_HANDLERS = 1u };
EmuState* X86_Create();
// args is a batch of NUL-terminated UTF-8 Name=Value entries, including the
// last terminator in size. On failure error receives a UTF-8 diagnostic.
X86_RunContext* X86_CreateRun(const char* args, size_t size, char* error, size_t error_size);
EmuState* X86_CreateForRun(const X86_RunContext* run);
// Call after this run's CPUs have stopped. Returns 1 on success.
int X86_FinishRun(const X86_RunContext* run, char* error, size_t error_size);
void X86_DestroyRun(X86_RunContext* run);
// Return 1 for a configured run-wide decoded-block budget. Taking pressure
// consumes the largest denied reservation since the last owner safe point.
int X86_GetRunBlockCacheBudget(const X86_RunContext* run, uint64_t* used, uint64_t* limit, uint64_t* pressure,
                               int take_pressure);
// Options affect this creation only; no environment variables are modified.
EmuState* X86_CreateWithOptions(uint32_t options);
// share_mem=1 shares the MMU. share_mem=0 copies its mappings and borrows the same backing pages.
EmuState* X86_Clone(EmuState* parent, int share_mem);
int X86_Destroy(EmuState* state);

#if FIBERCPU_AARCH64_SMP || FIBERCPU_I386_SMP
// The scheduler joins all lanes before beginning another round or destroying the stop.
// Stop requests may run concurrently with active lanes.
typedef struct AArch64_RoundStop GuestSmp_RoundStop;
GuestSmp_RoundStop* GuestSmp_CreateRoundStop(void);
void GuestSmp_DestroyRoundStop(GuestSmp_RoundStop* stop);
void GuestSmp_BeginRound(GuestSmp_RoundStop* stop, unsigned continuing_lanes, uint64_t continuation_limit);
void GuestSmp_RequestUrgentStop(GuestSmp_RoundStop* stop);
void GuestSmp_RequestServiceStop(GuestSmp_RoundStop* stop);
#endif

#if FIBERCPU_I386_SMP
typedef struct {
    uint64_t first_identity;
    uint64_t first_mapping_sequence;
    uint64_t second_identity;
    uint64_t second_mapping_sequence;
    int compatible;
    int exclusive_data;
} X86_ParallelMemoryStamp;
int X86_RunI386OwnerWindow(EmuState* state, uint64_t budget, GuestSmp_RoundStop* stop);
int X86_CanRunCooperativeSlice(EmuState* state);
int X86_CanRunCooperativePair(EmuState* first, EmuState* second, X86_ParallelMemoryStamp* stamp);
int X86_PrepareParallelCodeCache(EmuState* state, int lane_count);
int X86_RunCooperativeSlice(EmuState* state, uint64_t budget, int lane, int lane_count, GuestSmp_RoundStop* stop);
// Call only when no other execution or I/O can access a writable alias of
// this address space or write one of its readable aliases. The direct path
// additionally requires pages mapped as stable anonymous backing.
int X86_RunCooperativeSliceExclusive(EmuState*, uint64_t, int, int, GuestSmp_RoundStop*);
int X86_ParallelCross16OwnerReplay(EmuState* state);
uint64_t X86_ParallelPrivateClaimRequest(EmuState* state);
int X86_ReconcilePrivateClaim(EmuState* state, int eligible);
int X86_ParallelOwnerRetryRequested(EmuState* state);
int X86_RetryCooperativeInstruction(EmuState* state);
void X86_SetVirtualCpuTopology(EmuState* state, unsigned index, unsigned count);
#endif

// A64 shares the engine lifetime, status, memory and callback interfaces above.
void AArch64_Reset(EmuState* state);
int AArch64_DumpHotProfile(EmuState* state, char* buffer, size_t capacity);
// Poll asynchronous Wasm results at an owner checkpoint. Nonzero means the
// JS event loop must get a turn before the next poll (including cancellations).
int AArch64_PollWasmJit();
uint32_t AArch64_ReadSyscall(EmuState* state, uint64_t* arguments);
uint64_t AArch64_RegRead(EmuState* state, int index);
void AArch64_RegWrite(EmuState* state, int index, uint64_t value);
int AArch64_Run(EmuState* state, uint64_t end_pc, uint64_t budget, int single_step);
// The scheduling slice may finish its final block past the budget.
int AArch64_RunSlice(EmuState* state, uint64_t budget);
// Zero shared_memory permits direct access to uniquely owned pooled backing.
// The caller holds all other CPUs sharing that backing quiescent for the slice.
int AArch64_RunSliceWithMemoryMode(EmuState* state, uint64_t budget, int step, int shared_memory);
#if FIBERCPU_AARCH64_SMP
// One host thread owns each lane. The scheduler joins all lanes before changing mappings.
int AArch64_RunSliceOnVirtualCpu(EmuState* state, uint64_t budget, int step, int lane, int lane_count, int mixed_owner);
// A scheduler owns one stop flag and joins every lane before resetting or destroying it.
typedef GuestSmp_RoundStop AArch64_RoundStop;
AArch64_RoundStop* AArch64_CreateRoundStop(void);
void AArch64_DestroyRoundStop(AArch64_RoundStop* stop);
void AArch64_SetRoundStop(AArch64_RoundStop* stop, int requested);
// Request a return at the next short checkpoint, including the first one.
// Producers can request a stop concurrently with running lanes, but not with reset or destruction.
void AArch64_RequestUrgentRoundStop(AArch64_RoundStop* stop);
// A solo owner retains direct-memory mode and its ordinary synchronous handlers.
int AArch64_RunInterruptibleSoloSlice(EmuState* state, uint64_t budget, AArch64_RoundStop* stop);
// Count every selected non-stepping lane before starting the round. Zero disables budget continuation.
void AArch64_BeginBudgetRound(AArch64_RoundStop* stop, unsigned participating_lanes);
// Use extra_limit as the nominal continuation ceiling. Zero uses each lane's initial budget.
void AArch64_BeginBudgetRoundWithLimit(AArch64_RoundStop* stop, unsigned participating_lanes, uint64_t extra_limit);
// Prepare the address-space budgets before launching any lane. Only the one active
// engine of an exclusive address space may use lane zero after a nonzero return.
int AArch64_PrepareParallelCodeCache(EmuState* state, int lane_count, int exclusive);
int AArch64_RunCooperativeSlice(EmuState* state, uint64_t budget, int step, int cache_lane, int lane_count,
                                int mixed_owner, AArch64_RoundStop* stop);
#if !FIBERCPU_BROWSER_SMP
int AArch64_RunKernelSlice(EmuState* state, uint64_t budget, int cache_lane, int lane_count, AArch64_RoundStop* stop,
                           AArch64_KernelEntry enter, const void* task, const void* futex, void* round);
#endif
#if FIBERCPU_BROWSER_SMP
// Only the scheduler owner submits a round. Null states are idle lanes.
// Results are published after all workers have left native execution.
typedef struct BrowserSmpSlice {
    EmuState* state;
    int service;  // 0 = ordinary exit, 1 = SVC (PC advanced), 2 = retry on owner, 3 = futex handoff
    uint32_t elapsed_us;
    uint32_t jit_installs;
    uint32_t jit_peer_reuses;
    uint32_t jit_evictions;
    uint32_t jit_local_reuses;
    BrowserKernel kernel;
    // B28 fresh tracked job policy and outputs. Keep in sync with
    // Fiberish.Cpu.Native.AArch64Native.BrowserSlice.
    uint32_t continuation_limit;  // input: max fresh pure-BUDGET slices (clamped to 4)
    uint32_t executed_lane;       // output: physical lane + 1, 0 when not executed
    uint32_t executed_work;       // output: cumulative consumed work for this target
    uint32_t round_max_us;        // C++ round sets 2x wall-horizon source; 0 disables
} BrowserSmpSlice;
#ifdef __cplusplus
static_assert(sizeof(BrowserKernel) == 216);
static_assert(offsetof(BrowserSmpSlice, kernel) == 32);
#if defined(__wasm32__)
static_assert(sizeof(BrowserSmpSlice) == 264);
static_assert(offsetof(BrowserSmpSlice, continuation_limit) == 248);
static_assert(offsetof(BrowserSmpSlice, executed_lane) == 252);
static_assert(offsetof(BrowserSmpSlice, executed_work) == 256);
static_assert(offsetof(BrowserSmpSlice, round_max_us) == 260);
#endif
#endif
typedef struct BrowserSmpPool BrowserSmpPool;
typedef struct BrowserLeasePlan BrowserLeasePlan;
// Callers pass their runtime ABI version and sizeof(BrowserSmpSlice) /
// sizeof(BrowserKernel). A mismatch rejects before any lane starts.
BrowserSmpPool* AArch64_CreateBrowserPoolChecked(int lanes, uint32_t version, uint32_t slice_bytes,
                                                 uint32_t kernel_bytes);
void AArch64_DestroyBrowserPool(BrowserSmpPool* pool);
uint64_t AArch64_BeginBrowserRound(BrowserSmpPool* pool, BrowserSmpSlice* slices, int count, uint32_t budget,
                                   uint32_t max_us, AArch64_RoundStop* stop, BrowserLeasePlan* plan);
// mode: 0 nonblocking try one completion, 1 wait for one completion, 2 drain all
// started jobs (always terminal), 3 WaitRenewOne: like mode 1, wait for at most one
// tracked completion and, only for an eligible full hosted pure-budget AArch64
// round (no plan/leases/mixed/stepping, positive continuation limit, all primary
// lanes active and outstanding, no failure/stop/kernel activity), permit one fresh
// tracked resubmission of the same primary target on the same lane beyond the
// ordinary per-lane caps and wall horizon. Once any lane retires without renewing,
// no later mode-3 call renews the submission. Ineligible mode 3 behaves like mode 1
// using the prior bounded policy and never grants later calls extra budget. Modes
// 4 and above are invalid. Returns -1 invalid/stale/busy, 0 failure drained,
// 1 success drained, 2 pending no progress, 3 pending after one completion
// (possibly resubmitted).
int AArch64_AdvanceBrowserRound(BrowserSmpPool* pool, uint64_t ticket, uint32_t mode);
// Opt-in per-pool stop accounting. Both calls require a non-null live pool on
// its owner thread and reject foreign, reentrant and orphaned pools; callers
// must not race destroy. Set accepts enabled 0/1, requires C++ submission state
// Idle (rejects Preparing/Beginning/Active/Advancing/Draining/Finalizing), and
// returns 1 when accepted or 0 without mutation. Snapshot requires C++ state
// Idle or Active (rejects Preparing/Beginning/Advancing/Draining/Finalizing)
// and copies the 80-byte StopTraceV1 for the active partial or retained
// terminal generation matching ticket. On success, out must point to 80
// writable bytes aligned to 8 and disjoint from pool/handle state; null,
// misaligned, wrong-size, stale, disabled or busy calls return 0 without
// modifying out.
int AArch64_SetBrowserStopTraceV1(BrowserSmpPool* pool, uint32_t enabled);
int AArch64_BrowserStopTraceV1(BrowserSmpPool* pool, uint64_t ticket, void* out, uint32_t size);
#endif
// Only the faulting callback may install. The caller owns a fresh pooled
// backing and sets shared whenever another scheduled engine uses the MMU.
int AArch64_CanInstallFaultPage(EmuState* state, uint64_t address, int shared);
int AArch64_ReuseFaultPage(EmuState* state, uint64_t address, int write);
int AArch64_ReuseFaultPageForCallback(EmuState* state, uint64_t address);
int AArch64_TryInstallFaultPage(EmuState* state, uint64_t address, void* host_page, uint8_t permissions, int shared);
// The caller holds the immutable pooled backing and rules out writable
// aliases in other MMUs. Shared MMU publications are staged until join.
int AArch64_TryInstallResidentFileFaultPage(EmuState* state, uint64_t address, void* host_page, uint8_t permissions,
                                            int shared);
// Reserve shared-round alias headroom and later promote already-live pages.
// Both calls require every lane using the MMU to have exited.
void AArch64_PrepareStagedFaultPages(EmuState* state);
void AArch64_CommitStagedFaultPages(EmuState* state);
// All pages must be resident. The caller keeps mappings stable and checks
// executable aliases outside the native address space before writing.
int AArch64_CanCopyGuestMemoryNoFault(EmuState* state, uint64_t address, size_t size, int write);
int AArch64_TryReadGuestMemoryNoFault(EmuState* state, uint64_t address, uint8_t* data, size_t size);
int AArch64_TryWriteGuestMemoryNoFault(EmuState* state, uint64_t address, const uint8_t* data, size_t size);
#if FIBERCPU_GUEST_I386
typedef struct {
    uint64_t arm_identity;
    uint64_t arm_mapping_sequence;
    uint64_t i386_identity;
    uint64_t i386_mapping_sequence;
    int compatible;
} AArch64_MixedMemoryStamp;
// Call with both engines stopped and reuse the stamp only for this check.
// Managed file views need a separate physical-alias check.
int AArch64_CanShareI386Slice(EmuState* arm, EmuState* i386, AArch64_MixedMemoryStamp* stamp);
#endif
#endif
int AArch64_MemMapHostPage(EmuState* state, uint64_t address, void* host_page, uint8_t perms);
void AArch64_MemUnmap(EmuState* state, uint64_t address, uint64_t size);
void AArch64_MemProtect(EmuState* state, uint64_t address, uint64_t size, uint8_t perms);
void AArch64_MemWrite(EmuState* state, uint64_t address, const uint8_t* data, uint32_t size);
void AArch64_MemRead(EmuState* state, uint64_t address, uint8_t* data, uint32_t size);
int AArch64_MemIsDirty(EmuState* state, uint64_t address);
int AArch64_MemHasSlowWrite(EmuState* state, uint64_t address);
void* AArch64_ResolvePtrForRead(EmuState* state, uint64_t address);
void* AArch64_ResolvePtrForWrite(EmuState* state, uint64_t address);
size_t AArch64_CollectMappedPages(EmuState* state, uint64_t address, uint64_t size, AArch64_PageMapping* buffer,
                                  size_t max_count);
void AArch64_SetExtendedFaultCallback(EmuState* state, AArch64_FaultHandler handler, void* userdata);
void AArch64_SetMemHook(EmuState* state, AArch64_MemHook hook, void* userdata);
uint64_t AArch64_GetFaultAddress(EmuState* state);
void AArch64_ResetCodeCacheByRange(EmuState* state, uint64_t address, uint64_t size);

// Register Access
uint32_t X86_SnapshotAbiVersion();
uint32_t X86_RegRead(EmuState* state, int reg_index);
void X86_RegWrite(EmuState* state, int reg_index, uint32_t val);

uint32_t X86_GetEIP(EmuState* state);
void X86_SetEIP(EmuState* state, uint32_t eip);

uint32_t X86_GetEFLAGS(EmuState* state);
void X86_SetEFLAGS(EmuState* state, uint32_t val);

// XMM Access (128-bit)
void X86_ReadXMM(EmuState* state, int idx, uint8_t* val);
void X86_WriteXMM(EmuState* state, int idx, const uint8_t* val);
uint32_t X86_GetMXCSR(EmuState* state);
void X86_SetMXCSR(EmuState* state, uint32_t val);

// FPU Access
uint16_t X86_GetFCW(EmuState* state);
void X86_SetFCW(EmuState* state, uint16_t val);
uint16_t X86_GetFSW(EmuState* state);
void X86_SetFSW(EmuState* state, uint16_t val);
uint16_t X86_GetFTW(EmuState* state);
void X86_SetFTW(EmuState* state, uint16_t val);
void X86_ReadFPUReg(EmuState* state, int idx, uint8_t* val);
void X86_WriteFPUReg(EmuState* state, int idx, const uint8_t* val);

// Segment Base Access
uint32_t X86_SegBaseRead(EmuState* state, int seg_index);
void X86_SegBaseWrite(EmuState* state, int seg_index, uint32_t base);

// Memory Access
// Map one 4 KiB guest page. The guest address must be page-aligned and the host
// pointer must cover 4 KiB. The caller keeps the backing alive for every mapping,
// including aliases and clones. Returns 1 on success.
// R/W/X are bits 0–2. Bit 6 is reserved for runtime-owned private backing with
// one host virtual address per page. Ordinary caller-owned mappings omit it.
int X86_MemMapHostPage(EmuState* state, uint32_t addr, void* host_page, uint8_t perms);
void X86_MemUnmap(EmuState* state, uint32_t addr, uint32_t size);
// Update the access permissions (R/W/X) of existing mappings.
void X86_MemProtect(EmuState* state, uint32_t addr, uint32_t size, uint8_t perms);
// DEPRECATED: Use ResolvePtrForRead/ResolvePtrForWrite + direct memcpy instead. These are slow (byte-by-byte) and for
// testing only.
void X86_MemWrite(EmuState* state, uint32_t addr, const uint8_t* data, uint32_t size);
void X86_MemRead(EmuState* state, uint32_t addr, uint8_t* val, uint32_t size);
int X86_MemIsDirty(EmuState* state, uint32_t addr);
int X86_MemHasSlowWrite(EmuState* state, uint32_t addr);
// Returns physical address (pointer) if valid, or NULL if not mapped/no-perm
void* X86_ResolvePtrForRead(EmuState* state, uint32_t addr);
void* X86_ResolvePtrForWrite(EmuState* state, uint32_t addr);
// Collect present page mappings in [addr, addr + size), one record per mapped page.
size_t X86_CollectMappedPages(EmuState* state, uint32_t addr, uint32_t size, X86_PageMapping* buffer, size_t max_count);
// MMU handle management (intrusive refcount in native core).
X86_MmuHandle* X86_MmuCreateEmpty();
X86_MmuHandle* X86_MmuRetain(X86_MmuHandle* mmu);
void X86_MmuRelease(X86_MmuHandle* mmu);
uintptr_t X86_MmuGetIdentity(X86_MmuHandle* mmu);
// Engine/MMU binding APIs.
X86_MmuHandle* X86_EngineGetMmu(EmuState* state);
X86_MmuHandle* X86_EngineDetachMmu(EmuState* state);
int X86_EngineAttachMmu(EmuState* state, X86_MmuHandle* mmu);
// Attach during an execve commit (allowed while guest execution is active).
int X86_EngineAttachMmuForExec(EmuState* state, X86_MmuHandle* mmu);

// Execution
// Returns zero if a host callback attempts to re-enter native execution.
int X86_Run(EmuState* state, uint32_t end_eip, uint64_t max_insts);
uint64_t X86_GetLinkedBlockHitCount();
uint64_t X86_GetLinkedPageRegionHitCount();
// Wasm JIT (Route B) controls and diagnostics
void X86_SetWasmJitEnabled(int enabled);
int X86_GetWasmJitEnabled(void);
void X86_SetWasmJitHotThreshold(uint16_t threshold);
void X86_SetWasmJitPoolSize(uint32_t pool_size);
void X86_SetWasmJitStatsEnabled(int enabled);
int X86_DumpWasmJitStats(char* buffer, size_t buffer_size);
void X86_ResetWasmJitStats(void);
void X86_ResetWasmJitPool(void);
void X86_EmuStop(EmuState* state);
void X86_EmuFault(EmuState* state);
void X86_EmuYield(EmuState* state);
int X86_Step(EmuState* state);
int X86_GetStatus(EmuState* state);

// Callbacks
typedef int (*FaultHandler)(EmuState* state, uint32_t addr, int is_write, void* userdata);
typedef void (*MemHook)(EmuState* state, uint32_t addr, uint32_t size, int is_write, uint64_t val, void* userdata);
typedef int (*InterruptHandler)(EmuState* state, uint32_t vector, void* userdata);
typedef int (*X86_SyscallFrameHandler)(EmuState* state, X86_SyscallFrame* frame, void* userdata);

void X86_SetFaultCallback(EmuState* state, FaultHandler handler, void* userdata);
// The callback's third argument is a bitmask: 1=write, 2=execute, 4=restartable.
void X86_SetExtendedFaultCallback(EmuState* state, FaultHandler handler, void* userdata);
void X86_SetMemHook(EmuState* state, MemHook hook, void* userdata);
void X86_SetInterruptHook(EmuState* state, uint8_t vector, InterruptHandler hook, void* userdata);
// Optional fast syscall hook, independent of other interrupt vectors. Setting
// the legacy 0x80 interrupt hook replaces this hook. Passing NULL disables it.
void X86_SetSyscallFrameHook(EmuState* state, X86_SyscallFrameHandler hook, void* userdata);

// Cache Control
void X86_ResetAllCodeCache(EmuState* state);
// Returns zero if the core is currently executing guest code.
int X86_ResetMemory(EmuState* state);
int X86_IsExecuting(EmuState* state);
void X86_ResetCodeCacheByRange(EmuState* state, uint32_t addr, uint32_t size);
void X86_InvalidateCodeCacheHostPages(EmuState* state, const void* const* host_pages, size_t count);
// Configure a fresh MMU. Zero selects the default for each budget and leaves the shared arena implicit.
int X86_ConfigureCodeCache(EmuState* state, uint64_t block_bytes, uint64_t arena_bytes);
void X86_SetCodeCacheBudgetBytes(EmuState* state, uint64_t bytes);
uint64_t X86_GetBlockCacheUseStamp(EmuState* state);
uint64_t X86_OldestBlockCacheAtSafePoint(EmuState* state, int shared, uint64_t expected);
uint64_t X86_ReclaimBlockCacheAtSafePoint(EmuState* state);

// Diagnostics
int32_t X86_GetFaultVector(EmuState* state);
uint32_t X86_GetFaultAddress(EmuState* state);
// Test-only calling-thread environment access, independent of any engine.
// Low 32 bits: SoftFloat/fallback TLS (bytes: rounding, flags, tininess, precision).
// High 32 bits: host MXCSR on SSE hosts, otherwise zero. Setter requires a valid host MXCSR.
uint64_t X86_DebugGetFloatEnvironment(void);
void X86_DebugSetFloatEnvironment(uint64_t environment);

// TSC Control
void X86_SetTscFrequency(EmuState* state, uint64_t freq);
void X86_SetTscMode(EmuState* state, int mode);
void X86_SetTscOffset(EmuState* state, uint64_t offset);

// Logging
// Matches Microsoft.Extensions.Logging.LogLevel
typedef void (*X86LogCallback)(int level, const char* message, void* userdata);
void X86_SetLogCallback(EmuState* state, X86LogCallback callback, void* userdata);

// TLB Statistics
typedef struct {
    uint64_t l1_read_hits;
    uint64_t l1_write_hits;
    uint64_t l2_read_hits;
    uint64_t l2_write_hits;
    uint64_t read_misses;
    uint64_t write_misses;
    uint64_t total_reads;
    uint64_t total_writes;
} X86_TlbStats;

void X86_GetTlbStats(EmuState* state, X86_TlbStats* stats);
void X86_ResetTlbStats(EmuState* state);
int X86_DumpStats(EmuState* state, char* buffer, size_t buffer_size);

typedef struct {
    uint64_t block_count;
    uint64_t total_block_insts;
    uint64_t stop_reason_counts[8];
    uint64_t inst_histogram[65];
    // Reserved ABI fields for the previous concatenation counters.
    uint64_t block_concat_attempts;
    uint64_t block_concat_success;
    uint64_t block_concat_success_direct_jmp;
    uint64_t block_concat_success_jcc_fallthrough;
    uint64_t block_concat_reject_not_concat_terminal;
    uint64_t block_concat_reject_cross_page;
    uint64_t block_concat_reject_size_limit;
    uint64_t block_concat_reject_loop;
    uint64_t block_concat_reject_target_missing;
} X86_BlockStats;

void X86_GetBlockStats(EmuState* state, X86_BlockStats* stats);

typedef struct {
    uint32_t start_eip;
    uint32_t inst_count;
    uint64_t exec_count;
} X86_HotBlock;

typedef struct {
    uint64_t executed_block_entries;
    uint64_t executed_inst_total;
    uint64_t exec_weighted_histogram[65];
    double exec_weighted_avg_block_insts;
    X86_HotBlock top_blocks[8];
} X86_BlockExecStats;

void X86_GetBlockExecStats(EmuState* state, X86_BlockExecStats* stats);

typedef struct {
    void* handler;
    uint64_t exec_count;
} X86_HandlerProfileEntry;

size_t X86_GetHandlerProfileCount(EmuState* state);
size_t X86_GetHandlerProfileStats(EmuState* state, X86_HandlerProfileEntry* buffer, size_t max_count);

// Build identity flags: 1=superopcodes, 2=exact Continue-edge training,
// 4=block profiling, 8=approximate handler profiling.
// Bits 4..5=operand mode (off/profile/register/hybrid), 8..9=low pin mode bits, 10=added-fusions-only, 11=pin mode high
// bit.
uint32_t X86_GetBuildFeatures(void);
const char* X86_GetSuperOpcodeSetHash(void);
const char* X86_GetOptimizationConfig(void);
typedef struct {
    void* first;
    void* second;
    uint64_t count;
} X86_SequenceProfileEntry;
size_t X86_GetSequenceProfile(EmuState* state, X86_SequenceProfileEntry* buffer, size_t capacity);
void X86_ResetSequenceProfile(EmuState* state);
typedef struct {
    void* first;
    void* second;
    void* third;
    void* fourth;  // NULL for width 3
    uint64_t count;
} X86_NGramProfileEntry;
size_t X86_GetNGramProfile(EmuState* state, X86_NGramProfileEntry* buffer, size_t capacity);

// Test-only helper for directly exercising HostPageSet spill/dedup behavior.
size_t X86_DebugHostPageSetUniqueCount(const void* const* host_pages, size_t count);

// Block Coverage
// Returns pointer to internal BasicBlock structures
// C# must match the struct layout to read them.
size_t X86_GetBlockCount(EmuState* state);
size_t X86_GetBlockList(EmuState* state, BasicBlock** buffer, size_t max_count);

// Decoded fields exported for the training dump, independent of runtime storage.
typedef struct {
    uint64_t exec_count;
    uint32_t start_eip;
    uint32_t end_eip;
    uint32_t inst_count;
    uint32_t reserved;
} X86_BlockDumpHeader;

typedef struct {
    uint64_t handler;
    uint64_t packed_memory;
    uint32_t next_eip;
    uint32_t immediate;
    uint8_t length;
    uint8_t modrm;
    uint8_t prefixes;
    uint8_t meta;
    uint32_t reserved;
} X86_BlockDumpOp;

// Block pointers have the same lifetime as those returned by X86_GetBlockList.
// Returns 1 on success. The array must fit every instruction in the block.
int X86_ReadBlockDump(const BasicBlock* block, X86_BlockDumpHeader* header, X86_BlockDumpOp* ops, uint32_t capacity);

// Handler reflection APIs generated from fibercpu_core.
// Immutable instruction catalog. Pointers remain valid for the lifetime of the library.
typedef struct {
    uint32_t schema_version;
    uint32_t opcode;
    uint64_t variant_key;
    void* handler;
    const char* logic_name;
    const char* family_name;
    const char* fusion_parent;
    int32_t priority;
    uint32_t bake_with_parent;
    uint32_t is_fallback;
    uint32_t constraints[19];
} X86_InstructionVariant;
const char* X86_GetInstructionCatalogHash(void);
int32_t X86_GetInstructionVariantCount(void);
int32_t X86_GetInstructionVariant(int32_t index, X86_InstructionVariant* result);

int32_t X86_GetHandlerCount(void);
int32_t X86_GetHandlerId(void* handler);
void* X86_GetHandlerById(int32_t handler_id);
const char* X86_GetHandlerSymbolById(int32_t handler_id);

// Returns the base logical opcode id for a dispatch/specialized handler, or -1 if unknown.
int32_t X86_GetOpIdForHandler(void* handler);

// Build-generated training ID, or zero for non-catalog handlers.
uint32_t X86_GetTrainingHandlerId(void* handler);
uint32_t X86_GetTrainingOperationIdAt(uint32_t index);
const char* X86_GetTrainingOperationName(uint32_t id);

// Returns the base address of the fibercpu library (for symbol resolution)
void* X86_GetLibAddress();

#ifdef __cplusplus
}
#endif
