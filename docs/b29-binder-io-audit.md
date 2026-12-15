# B29 Binder 与 I/O 边界审计

本文审计 `9962edd4` 中的 Binder 和相邻 I/O 路径。第 6、7 节给出 B36a 的迁移和验证提案。

## 1. 结论

Binder 的全部可写状态仍在 C# 对象图中，Binder 自身没有锁，也没有调用 `AssertSchedulerThread`。当前正确性依赖调度器所有者线程串行执行托管 syscall 回退，以及并行轮次汇合后才处理回退。Browser 轮次另借出 FD 表，`SharedFdTable._gate` 保护的是 FD 根映射和借用生命周期。futex 表有独立的生命周期和锁。Browser 轮次通过 `NativeFutex` SafeHandle 的 `DangerousAddRef/Release` 保活，Native followup plan 通过 `HoldSource` 保活，Rust 内部有 futex 桶锁，等待者表由所有者线程管理，见 [KernelScheduler.BrowserSmp.cs](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs)。

纯 guest Binder 事务不产生宿主服务请求。[SyscallHandlers.Ioctl.cs](../Fiberish.Core/Syscalls/SyscallHandlers.Ioctl.cs) 把 `BinderDeviceInode` 排除在 `ShouldQueueHostDriver` 之外，直接走 `TryCheckpointableRead` 或 `IoctlAsync`。B36 应保持纯 IPC 在 Rust 内完成，只有真正的外部设备操作才进入宿主服务票据。

[host_service.rs](../Fiberish.Kernel/src/host_service.rs) 和 [KernelScheduler.HostService.cs](../Fiberish.Core/Core/KernelScheduler.HostService.cs) 目前是过渡 FIFO。Rust 一次只允许一个 active 请求，C# `Pump` 在调度器所有者上内联启动驱动。纯 guest Binder 事务独立于这条队列。

## 2. Binder 状态与事务

### 2.1 状态、写入者与生命周期

核心实现位于 [BinderDeviceInode.cs](../Fiberish.Core/VFS/BinderDeviceInode.cs)、[BinderDeviceInode.Objects.cs](../Fiberish.Core/VFS/BinderDeviceInode.Objects.cs) 和 [BinderDeviceInode.Checkpoint.cs](../Fiberish.Core/VFS/BinderDeviceInode.Checkpoint.cs)。

- 设备状态是 `_connections`、`_contextNode`、`_managerUid` 和 `Rdev`。写入路径包括 `BindTaskContext`、`RegisterManager(Ext)`、`Release`、恢复和回滚。
- 连接状态是 `Connection` 的 `Threads`、`Incoming`、`Handles`、`HandlesByNode`、`Nodes`、`NextHandle`、`Closed`、`Arena/ArenaStart/ArenaLength`、`MaxRegisteredLoopers`、`RegisteredLoopers`、`LooperRequested` 和 `_allocations`。写入路径包括 `GetThread`、`TryResolveObjectTransfers`、`RewriteObjectTransfers`、`AddHandle/GetOrAddHandle`、`TryAllocate`、`Deliver`、`Free`、`ReleaseBuffers`、`Release` 和恢复。
- 线程状态是 `BinderThread` 的 `Task`、`Readable`、`Messages`、`Looper/Registered/Closed/WaitingForProcessWork` 和 `Frames`。`GetThread` 以 `task.TID` 建表并订阅 `task.Retiring`。`DropThread` 取消订阅、置 `Closed`、撤回 frame 并回复 dead reply。`FiberTask.BeginTaskRetirement` 同步触发 `Retiring` 事件，当前在所有者路径上执行。
- 节点和引用状态包括 `BinderNode` 的强弱计数、`TargetBuffers`、通知 ack 状态、`Deferred` 和 `References`，以及 `HandleReference` 的强弱计数、`TransferStrong/TransferWeak`、`DeathCookie`、`DeathPending` 和 `ClearPending`。写入路径包括 `UpdateHandleReference`、`ChangeBufferReference`、`RefreshNodeNotifications`、`SetDeathNotification`、`NotifyDeath`、`ClearDeathNotification`、`AcknowledgeDeath` 和 `Release`。
- 事务与分配状态包括 `PendingTransaction(Sender, SenderThread, AcceptsFds, Parent)`、`Message.Pending/Completes/ReleasedNode`、`Allocation(Size, Clear, Target, OneWay, References, Delivered, FileTransfer, ReleaseParcelFds)` 和 `FdTransfer`。它们由 `SendTransaction`、`ReadMessages`、`DropThread`、`TryAllocate`、`Deliver`、`Free` 和 `FailTransaction` 写入。
- `BindTaskContext` 在 `SysOpen` 创建 `LinuxFile` 后由 `ITaskContextBoundInode` 调用，每次独立打开产生的 `LinuxFile` 对应一个 `Connection`。`Connection.Owner` 是强引用的 live `Process`，`Description` 是弱引用的 `LinuxFile`。`TryGetConnection` 要求打开者与当前任务的 `Process` 为同一对象，因此复制描述符共享连接，fork 后的子进程不能使用。恢复出的关闭 owner 连接 `Closed=true`、`_owner=null`，访问 `Owner` 会抛异常，新代码只能读取 `Closed` 和 `OwnerPid`。
- `Connection` 持有 arena 的 `LinuxFile` 引用，并在 `Release` 中显式 `Arena?.Close()`。连接、文件、进程和 task 之间存在托管循环，显式 `Release` 和 `Retiring` 去订阅负责拆边。
- Binder 等待使用 `Connection.Readable` 和 `BinderThread.Readable` 两个托管 `AsyncWaitQueue`。[WaitHandle.cs](../Fiberish.Core/Core/WaitHandle.cs) 的 `Signal` 先断言调度器线程，再在 `_gate` 内摘除等待者，释放 `_gate` 后调用每个 `waiter.Schedule` 和 `_pollNotifications?.Signal()`。Rust worker 不能直接操作这些队列。

### 2.2 事务、嵌套回复、one-way 与死亡通知

`SendTransaction` 先校验目标、句柄和发送线程状态，再复制用户 parcel，执行对象/FD 解析和发送侧 pin。同步事务创建 `PendingTransaction`，以发送线程当前 `Active` 作为 `Parent`，在发送线程压入 outgoing frame，并把消息投递给目标线程或 `Connection.Incoming`。目标线程选择由 `FindCallingThread` 沿 `PendingTransaction.Parent` 链查找，因此嵌套回调可以到达没有注册 looper 的原调用线程。

接收方 `ReadMessages` 为同步事务压入 incoming frame，并在 `PushFrame` 中调用 `DonatePriority(transaction, senderTask, receiverTask)`。回复时 `SendTransaction` 读取接收线程的 `Active`，弹出该 frame，向发送线程投递带 `Completes=pending` 的 `BrReply`。发送方读取回复后由 `CompleteOutgoing` 移除对应 outgoing frame。接收线程已退出或连接已关闭时返回 `BrDeadReply`，测试见 [BinderSyscallTests.cs](../Fiberish.Tests/Syscalls/BinderSyscallTests.cs) 的 `BinderNestedCallbackReachesCallingThreadWithoutRegisteredLooper`、`BinderRequestFailsWhenServingThreadExitsWhileItsProcessLives` 和 `BinderObjectsCanBePublishedForwardedCalledAndWatched`。

one-way 没有 `PendingTransaction`。每个 `BinderNode` 用 `OneWayInFlight` 和 `Deferred` 保持节点内顺序。首条消息进入目标队列，后续消息暂存在 `Deferred`。接收方调用 `BcFreeBuffer` 释放已投递 buffer 后，`Free` 才把下一条 `EnqueueIncoming`，最后一条释放时清除 in-flight。目标连接 `Release` 清空 `Deferred`，释放 arena 中全部 allocation，并清除关闭 owner 的 `OneWayInFlight`。

死亡通知由 `HandleReference.DeathCookie` 驱动。node owner 关闭时 `Release` 调用 `NotifyDeath` 入队 `BrDeadBinder`。接收方以 `BcDeadBinderDone` 确认，`BcClearDeath` 在通知未确认时记录 `ClearPending`。context manager 关闭后 `_contextNode` 清空，旧 handle 0 引用仍可留在 `HandlesByNode` 中保留旧 cookie，`BinderContextRestartPreservesOldDeathCookie` 覆盖该行为。

### 2.3 Arena、SG 与 FD 传递

每个 `Connection` 独立持有 arena。`ValidateMmap` 要求 AArch64、连接归当前进程所有、`offset == 0`、`0 < length <= 4 MiB` 且 `Connection.Arena == null`，并拒绝 `Protection.Write` 和 `Protection.Exec`。因此 `PROT_NONE` 可以通过校验，但 `IsArenaMapped` 要求映射具有 `Protection.Read`，`TryAllocate` 和 `Deliver` 需要该检查通过，恢复也要求只读 `MAP_SHARED`、`DontFork` 和 `Protection.Read`。`SysMmap` 把映射强制为 `MAP_SHARED` 并创建 `CreateBinderArenaFile`，映射完成后由 `SetArena` 把 backing 交给连接。`munmap` 不清 `Connection.Arena`，连接之后不能重新映射新 arena，快照也会拒绝未映射 arena。

分配器 `SortedDictionary<int, Allocation> _allocations` 按 8 字节对齐做首适配，上限为 `MaxReferences=8192`。`TryAllocate` 在已知目标地址后写入 SG `PointerFixup`，然后通过 `Arena.OpenedInode.WriteFromHost` 写入 tmpfs 页缓存，进入 `IndexedMemoryFs.WriteToPageCache` 的 `lock (Lock)`。`TfClearBuffer` 的释放清零和 FD 描述符写入也走这一路径。对象解析由 `TryResolveObjectTransfers` 校验偏移单调性、对象边界、对象数 256 和 FD 数 256。`TypePtr` 和 `TypeFdArray` 只允许 SG，`CopyParcelBuffer` 与 `ReadParcelFdArray` 记录指针修正和父偏移约束。`RewriteObjectTransfers` 在目标连接创建或复用 `HandleReference` 并生成 `BufferReference` 托管，新本地节点只在 `TryAllocate` 成功后加入源连接 `Nodes`。

发送侧 FD 由 `TryPinFileTransfers` 调用 `PinBinderTransferFile` 和 `SharedFdTable.PinFile` 增加 `LinuxFile` 引用，只接受精确 `LinuxFile` 类型、非 path-only 的文件，并排除 `BinderDeviceInode`。pin 结果保存在 `Allocation.FileTransfer`。它表示尚未完成的发送侧传递，正常路径在 `Deliver` 成功安装接收方 FD 后由 `transfer.Release()` 释放并置空 `allocation.FileTransfer`。投递失败、buffer 释放或连接 `Release` 时，`Free` 或 `ReleaseBuffers` 也会释放它。若 `Deliver` 因用户复制返回 `EFAULT`，`ReadMessages` 直接返回并保留队列项，`FileTransfer` 会留到后续成功投递或连接关闭。其他投递错误会走 `Free` 释放。

接收侧 `InstallBinderTransferFiles` 在目标 `SharedFdTable._gate` 下逐个 `Reserve`，随后在锁外执行 `writeFixups`，把 FD 号写入 arena 并把命令复制到 guest 输出，最后逐个 `file.Get()` 和 `PublishReserved`。全部成功后 `Deliver` 释放发送侧 `FdTransfer`。只有 parcel 自有的 `TypeFdArray` 条目会创建 `BinderParcelFdObligation`，保存到 `Allocation.ReleaseParcelFds`，在 `BcFreeBuffer` 或 `ReleaseBuffers` 时按 `BinderIdentity` 匹配槽位后移除并关闭，避免误关已复用的描述符。普通 `TypeFd` 安装后由接收方直接持有，不随 buffer 释放而关闭。`BinderReservationHolesAreLocalToTableAndReusedAfterRollback` 在 [ParallelFileSyscallTests.cs](../Fiberish.Tests/Syscalls/ParallelFileSyscallTests.cs) 中覆盖预留槽回滚和复用。相关 Binder FD 回归在 [BinderSyscallTests.cs](../Fiberish.Tests/Syscalls/BinderSyscallTests.cs) 的 `BinderReplyPassesOwnedFileReferencesOnlyWhenAccepted`、`BinderFdArraysRebaseNativeHandleDescriptorsAndReleaseThemWithParcel` 中。

### 2.4 失败、已提交命令与异常边界

正常错误路径包括无效句柄、目标关闭、分配失败、无空闲 FD、长度或边界校验失败以及用户复制返回 false。部分错误直接返回负 errno，部分通过 Binder 协议报告。例如 `FailTransaction` 入队 `BrFailedReply`，对端退出可能产生 `BrDeadReply`。回滚范围取决于错误发生时已完成的步骤。

第一，命令提交与用户可见完成之间没有统一回滚点。`ConsumeCommands` 每成功执行一条命令就立即修改队列、分配或句柄状态，`ExchangeAsync` 最后才把 `writeConsumed/readConsumed` 和结果通过 `CopyToUser` 写回 guest。最终 exchange 复制失败时返回 `EFAULT`，已提交命令仍然保留。之后只有 guest 重试同一个 `WriteRead` 才会再次提交命令，内核没有内部重放。类似地，`ReadMessages` 可能已经出队、`MarkDelivered` 并安装了 FD，此时若最终的 exchange 复制失败，guest 可能收不到已更新的消费计数，重试也不会补发已出队消息。

第二，异常路径缺少完整的 `try/finally`。`SendTransaction` 在 `TryPinFileTransfers`、`RewriteObjectTransfers` 和 `TryAllocate` 周围没有统一回滚，`InstallBinderTransferFiles` 的 `PublishReserved` 逐槽发布且 `finally` 只撤销未发布预留。若穿越页缓存/托管分配抛异常，可能留下 pinned FD、新建 handle、部分 arena 写入或已发布槽位。这是托管异常边界缺口，正常 errno 路径不等同于此类异常。`InstallBinderTransferFiles` 的逐槽发布在当前所有者串行下通常不会被子系统并发观察，但一旦 FD 表并行访问，就会出现部分可见的中间态。

## 3. 锁、所有者互斥与优先级

Binder 没有自己的锁。当前嵌套关系如下。

1. Binder 状态修改直接调用 `WriteFromHost`，进入 `IndexedMemoryFs.WriteToPageCache` 的 `lock (Lock)`。`IsArenaMapped` 读取 `Owner.Mem.FindVmArea`，没有获取 MM 锁，当前依赖所有者串行。
2. Binder 状态修改调用 `SharedFdTable._gate` 下的 `PinFile`、`Reserve/Unreserve`、`PublishReserved`、`BinderSlotIdentity` 和 `RemoveBinderSlot`。Binder 不在两次调用之间持有该锁。
3. Binder 唤醒调用 `AsyncWaitQueue.Signal`。`Signal` 只在自己的 `_gate` 内摘除等待者，释放后调度等待者并通知 poll。调用方自己的外层锁仍然覆盖整个调用。例如 `PtyBuffer.Write/Read` 在 `_lock` 内调用 `DataAvailable.Signal/Reset`，Native `PipeInode` 在 `_state.EnterScope()` 内调用 `_readHandle.Set/Reset` 和 `_writeHandle`。`Signal` 仍然要求当前线程是调度器所有者。
4. `PushFrame/PopActive/DropThread` 调用 `KernelScheduler.DonatePriority` 和 `WithdrawPriority`，读写 `_dependencies` 与 `FiberTask.InheritedRank`。
5. `Release` 经 `NotifyDeath`、`ReplyWithError`、`Enqueue` 触发 `AsyncWaitQueue.Signal`，同时遍历和修改 `BinderNode.References` 和连接字典。

优先级实现见 [KernelScheduler.Priority.cs](../Fiberish.Core/Core/KernelScheduler.Priority.cs) 和 [KernelScheduler.Native.cs](../Fiberish.Core/Core/KernelScheduler.Native.cs)。`WithdrawPriority(key)` 移除一个依赖键后直接把 owner 的 `InheritedRank` 置零。下一次 ready 选择前的 `OrderReadyTasks` 调用 `RefreshPriorities`，它会遍历全部 `_dependencies`，跳过已退出的 task，用 `fk_inherit` 重算所有有效 rank，再设置每个 task 的 `InheritedRank`。因此移除一条边不会永久丢失同一 owner 的其他捐赠者。需要保留的风险是，在 `WithdrawPriority` 到下一次 `RefreshPriorities` 之间直接读取 `EffectiveRank` 的路径，例如 PI owner 选择或本地 futex 路由，可能看到暂时归零的值。该时间窗口需要定向测试。

注册等待和发出信号的持锁范围不同。`RegisterCancelable` 在已 signaled 时会在 `_gate` 内直接进入调度分支，其他调用方也可能在外层锁内调用 `Signal`。设计 Rust 唤醒时不能假定所有 C# 等待队列都在无锁状态下调度。

**解除串行执行前需要验证的风险**

以下交错假设多个 worker 能直接操作现有 Binder 状态。现有串行路径中尚未复现这些故障。

- 若将来在绑定前发布 `LinuxFile` 并允许两个 lane 同时绑定，`BindTaskContext` 检查和写 `file.PrivateData`、`_connections` 无锁，可能创建两个连接并覆盖其一。`ValidateMmap` 与 `SetArena` 分步执行，并发 mmap 可能都看到 `Arena==null`，映射两个 arena 并泄漏一个 backing。
- 跨连接 `SendTransaction`、`ReadMessages`、`BcFreeBuffer`、`DropThread` 和 `Release` 并发修改连接字典、`BinderNode.References`、`Deferred` 和队列。`Release` 或 `NotifyDeath` 枚举 `HandlesByNode` 时可能与被释放句柄的增删交错，导致枚举异常、漏通知或重复释放。
- 目标线程退出与发送、读取竞争时，消息入队、`Closed` 置位、`DropThread` 回复 `BrDeadReply` 以及 `Free` 释放 buffer 之间没有共同线性化点，可能出现双重回复或访问已释放 allocation。
- `TryAllocate/Deliver/Free` 写 arena 页时，其他 lane 可能正在读写同一映射，`IsArenaMapped` 也没有映射 generation。并行 MM 修改、unmap 或重新映射需要 backing 与映射的 pin 或 generation 校验。
- FD 预留、描述符写入、发布和回滚分步执行，`BinderParcelFdObligation` 的对象身份依赖 `_gate` 和 root 一致性。并行访问可能观察到部分安装的 FD。
- 快照恢复在 `PushFrame` 时会进行优先级捐赠。`RollbackCheckpointRestore` 只关闭 arena、清连接表并取消 `Retiring` 订阅，不撤回恢复期间写入的捐赠边，也不清除 `BinderSlotIdentity` 创建的槽身份。需要沿调用方判断影响。`RestoreBinderCheckpoint` 的 catch 会调用该回滚后重抛。单进程 [GuestCheckpoint.cs](../Fiberish.Core/Core/GuestCheckpoint.cs) 的 `RestoreProcess` catch 会分离 task、清理 FD、内存和 TTY，并在 `using` 结束时关闭图文件。多进程 [GuestCheckpoint.ProcessGraph.cs](../Fiberish.Core/Core/GuestCheckpoint.ProcessGraph.cs) 的 catch 会分离并注销进程、释放子 runtime，`FileGraphRestoreContext.Dispose` 关闭剩余文件。调用方文档要求恢复失败时丢弃传入的 scheduler 和 runtime。如果 scheduler 会被丢弃，`_dependencies` 留在调度器对象中会随对象回收。如果调用方复用 scheduler，或者直接调用 `RestoreIdleCheckpoint` 并在中途失败，残留依赖会使 `_dependencies.Count` 非零，影响 AArch64 lease 条件并保留 task 和 transaction 引用。这是需要定向测试验证的清理缺口。快照恢复还要求已提交写命令不重放，具体捕获条件见下一节。

## 4. 快照义务

实现位于 [BinderDeviceInode.Checkpoint.cs](../Fiberish.Core/VFS/BinderDeviceInode.Checkpoint.cs)、[BinderDeviceInode.CheckpointGraph.cs](../Fiberish.Core/VFS/BinderDeviceInode.CheckpointGraph.cs) 和 [FileGraphSnapshot.cs](../Fiberish.Core/Syscalls/FileGraphSnapshot.cs)。

**捕获。** `CaptureIdleCheckpoint` 要求捕获设备上的每个打开 Binder 描述符和对应连接，连接必须未关闭。队列只允许可重建的节点通知、死亡通知、控制消息、完整投递或排队中的同步请求。捕获拒绝半完成的读或写队列、未配对 frame、重复死亡 cookie、带 `FileTransfer` 的 allocation 以及 live allocation/deferred/one-way。关闭 owner 只能以 `ClosedOwners` 保存，要求其节点没有 live allocation、deferred 或 in-flight one-way，并且死亡状态唯一。arena 必须已映射且满足 `DontFork/Shared/ReadOnly`，内容通过 file graph 的 detached tmpfs inode 保存。`Allocation.References` 的强弱计数必须与 `HandleReference.Transfer*` 一致，`ParcelFdObligations` 必须匹配 owner 的 FD 槽身份。

**写阶段已完成、读阶段挂起的请求。** `TryCheckpointableRead` 只捕获 `WriteRead` 的等待态。要求非阻塞标志未设置、`writeConsumed==writeSize`、`readConsumed==0`、`readSize>0`、用户 exchange 和读缓冲区有效，并且当前没有可读消息。`BinderCheckpointRead.Capture` 再确认 fd、连接、线程未变化且仍未就绪。恢复时 `RestoreCheckpointRead` 要求 `writeConsumed==writeSize`，重新注册等待，完成等待后由 `BinderCheckpointRead.Complete` 执行 `ReadMessages` 和读输出复制。已经消费的写命令不会在恢复后重新执行。部分 consumed 的写阶段、普通读写阶段或已经就绪的 Binder 读不会被保存为 parked wait。相关测试是 [BinderCheckpointIntegrationTests.cs](../Fiberish.Tests/Snapshots/BinderCheckpointIntegrationTests.cs) 的 `ParkedBinderReadRestoresAndWakesWhenThreadExits`、`ParkedCallerResumesDeliveredSynchronousTransaction`、`QueuedBinderControlMessagesDeliverOnceInFreshScheduler` 以及 [BinderSyscallTests.cs](../Fiberish.Tests/Syscalls/BinderSyscallTests.cs) 的恢复图用例。

**恢复与回滚。** 恢复先验证连接、节点、引用、事务、frame 交替顺序和 parent 祖先无环、排队请求对应的 arena allocation、one-way 进度、死亡和清死亡队列以及 FD obligation。单个设备只有全部验证通过后才重建连接、PendingTransaction、frame、节点、引用、allocation references/targets 和 parcel FD obligations。单设备验证失败不会修改该设备。多设备恢复按设备顺序执行，前一个设备可能已经完成修改，后一个设备验证失败时由 `RestoreBinderCheckpoint` 回滚整个设备集合。当前没有证明在现有调用方丢弃 scheduler 的契约下存在可见内存泄漏，但本地回滚不覆盖优先级边和 FD 槽身份副作用，需按上一节的测试建议确认。

## 5. 相邻 I/O 与服务边界

| 边界 | 事实 | 若是解除所有者串行后的风险与提案 |
| --- | --- | --- |
| syscall 与服务队列 | [SyscallHandlers.Ioctl.cs](../Fiberish.Core/Syscalls/SyscallHandlers.Ioctl.cs) 仅对非 Binder 的 `IAsyncIoctl` 在 SMP running task 上进入队列。`HostDriverQueue` 用 `_gate` 管理 `_operations`、计数和 pump 标志，`HostDriverOperation` 持有 task、file 和 driver 根并订阅 `Retiring`。`Pump` 在所有者线程上调用 `driver.IoctlAsync`，同步阻塞驱动会占用所有者。`Shutdown` 等待 active 完成后释放 native handle。 | 单 active 跨设备队头阻塞，同步驱动阻塞所有者。B33/B34 提案为 Rust 管理容量、等待者、取消和迟到回复，C# 只做隔离宿主调用，Binder 保持直连 Rust。 |
| FD 借用与 futex | [SyscallManager.NativeFileDescriptors.cs](../Fiberish.Core/Syscalls/SyscallManager.NativeFileDescriptors.cs) 的 `SharedFdTable._gate` 保护 Rust `Table` 根和 `_roots`。Browser 轮次由 [SyscallManager.FileDescriptors.cs](../Fiberish.Core/Syscalls/SyscallManager.FileDescriptors.cs) 的 `AcquireBrowserBorrow` 跨整轮持 gate，worker 副本在 join 时结算。futex 独立处理，[KernelScheduler.BrowserSmp.cs](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs) 用 `DangerousAddRef/Release` 保活，Native 侧 [KernelScheduler.LocalFutex.cs](../Fiberish.Core/Core/KernelScheduler.LocalFutex.cs) 和 [KernelScheduler.AArch64Smp.cs](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs) 通过 followup plan 的 `HoldSource` 保存等待器根。等待者表由所有者管理，futex 桶内部另有 Rust 锁，不经过 `SharedFdTable._gate`。 | 解除整轮借用冲突后不能长期持有表 gate。B35 提案把 Binder FD 发布、槽 generation 和回滚放进 Rust 事务，跨等待只持根引用或票据，不持 Binder 锁取 FD 锁。 |
| VFS 与页缓存 | Rust 拥有 [page_cache.rs](../Fiberish.Kernel/src/page_cache.rs)、[shmem.rs](../Fiberish.Kernel/src/shmem.rs)、[page_read.rs](../Fiberish.Kernel/src/page_read.rs) 和路径/元数据策略。C# 保留 inode 对象、`IndexedMemoryFs/TmpfsInode` 的 `lock (Lock)` 页缓存和 `LinuxFile` 根。`page_read_finish` 在安装前校验 generation、映射版本和 backing。Binder 的 arena 写入嵌套该 inode 锁。 | 并行 MM unmap、remap、截断和 Binder 写页需要 backing 与映射 generation 或 pin 租约。Binder 锁内不得进入页缓存、缺页或宿主复制。 |
| Pipe | [Pipe.cs](../Fiberish.Core/VFS/Pipe.cs) 在 `FIBER_NATIVE_KERNEL` 下使用 [NativePipe.cs](../Fiberish.Core/VFS/NativePipe.cs) 和 [pipe.rs](../Fiberish.Kernel/src/pipe.rs)，Native 的 `_state` 锁保护 Rust ring 与等待队列转换。Browser-wasm 没有 `FIBER_NATIVE_KERNEL`，使用托管字节环、`_packetLengths` 和 `AsyncWaitQueue`，没有 Native `_state` 锁。Native 方法在 `_state` 作用域内调用 `Signal/Reset`，外层 `_state` 会覆盖 `Signal` 释放内锁之后的调度调用。 | 并行改造需在 Rust 中管理等待票据，guest 拷贝和唤醒不持 Native `_state` 或等待锁。Browser 托管环的迁移范围应单独列出。 |
| epoll 与 readiness | [EpollInode.cs](../Fiberish.Core/VFS/EpollInode.cs) 在 `FIBER_NATIVE_KERNEL` 下使用 [NativeEpoll.cs](../Fiberish.Core/VFS/NativeEpoll.cs)、[NativeEpollGraph.cs](../Fiberish.Core/VFS/NativeEpollGraph.cs) 和 [epoll.rs](../Fiberish.Kernel/src/epoll.rs)，托管字典按 token 持有 `EpollItem` 和恢复根。Browser-wasm 使用托管 `_readyList`、`_deferredEdgeRearms` 和 `_blockedWaiters`。`PollNotificationQueue` 和 `AsyncWaitQueue.SubscribePoll` 把通知投递到目标 dispatcher，`RegisterWaitHandle` 返回可取消句柄。Binder 的 `RegisterWaitHandle` 直接注册到 `thread.Readable`。 | 来源就绪、目标删除和迟到通知必须按 generation 取消。提案把 Binder 等待改成 Rust 事件订阅，锁外唤醒，并保证 `Dispose` 幂等且不依赖所有者线程。 |
| socket | [HostSocketInode.cs](../Fiberish.Core/VFS/HostSocketInode.cs) 包装托管 `Socket` 和 `HostSocketReadiness/ReadinessWaiter`，socket API 会直接调用宿主 Socket。[NetstackSocketInode.cs](../Fiberish.Core/VFS/NetstackSocketInode.cs) 使用 `_edgeWaitGate`，通过 `LoopbackNetNamespace` 的托管 `PollPump` 定时器轮询，`WaitForAsync` 在调度器上等待。 | socket 调用和就绪泵仍占用所有者线程。提案把就绪、取消和等待路由移入 Rust，宿主 Socket 调用作为可取消服务票据，迟到事件按连接和文件 generation 过滤。 |
| TTY 与 PTY | [PtyManager.cs](../Fiberish.Core/VFS/TTY/PtyManager.cs) 的 `PtyBuffer.Write/Read` 在 `_lock` 内调用 `DataAvailable.Signal/Reset`，所以外层 `_lock` 覆盖等待队列调度。[TtyDiscipline.cs](../Fiberish.Core/VFS/TTY/TtyDiscipline.cs) 用 `_lock` 保护 termios，`Hangup` 在 `IsSchedulerThread` 为真时直接执行，否则通过 `RunIngress` 切回所有者。 | 并行 I/O 需固定外层锁到等待调度的顺序，并避免在锁内回调。host 输入和输出应经 Rust 事件入口，PTY 挂断与读等待需要 generation 区分新旧流。 |
| 宿主与 Browser I/O 完成 | [io_queue.rs](../Fiberish.Kernel/src/io_queue.rs) 为每个后端和卷管理请求票据、active 上限、字节预算和文件屏障。Native 使用 [HostIoQueue.cs](../Fiberish.Core/Core/HostIoQueue.cs) 和 [NativeHostIoTransport.cs](../Fiberish.Core/Core/NativeHostIoTransport.cs) 的四个后台线程，后者只在 `FIBER_NATIVE_KERNEL` 编译。Browser 使用 [HostIoQueue.Browser.cs](../Fiberish.Core/Core/HostIoQueue.Browser.cs) 和 OPFS worker。工作线程只复制私有 `Work.Bytes`，再经 `ScheduleFromAnyThread` 或 `WakeHostIoWaiters` 通知所有者。`HostIoWait` 把等待者登记在 `BrowserSchedulerHostBridge` 的全局表。 | 完成后的 guest 复制、页安装和根释放目前假定在所有者上下文运行。B33/B34 提案把完成路由和等待者决策移入 Rust，宿主或 Browser 只发消息，页安装仍由 MM generation 校验。相关回归在 [HostIoQueueTests.cs](../Fiberish.Tests/Core/HostIoQueueTests.cs)、[NativeHostIoSchedulerTests.cs](../Fiberish.Tests/Core/NativeHostIoSchedulerTests.cs) 和 [NativeHostIoTransportTests.cs](../Fiberish.Tests/Core/NativeHostIoTransportTests.cs)。 |

## 6. B36a 移交提案

B36a 可以先落地对象图，不等待 Binder 改成 C# 串行服务。它依赖 B30 的 Rust 任务与代次接口。B36b 依赖 B33–B34，B36c 依赖 B32 和 B35。建议在 `Fiberish.Kernel/src/binder/` 划分以下模块。

- `device.rs` 管理设备 manager UID、context node、连接表、设备与连接代次、短锁和关闭准入。
- `object.rs` 管理节点、强弱引用、句柄分配与释放、transfer 计数、`TargetBuffers` pin、死亡 cookie/pending/clear 和节点通知 ack。所有 ID 带代次，旧 cookie 或旧句柄不能匹配新对象。
- `thread.rs` 和 `queue.rs` 按 `(task_id, lifecycle_epoch)` 管理 Binder 线程、looper/registered 状态、私有和连接队列、每节点 one-way `Deferred` 队列以及等待票据。线程和进程退出由 Rust 任务生命周期驱动，不再订阅 C# `Retiring`。
- `transaction.rs` 管理命令解码、消费游标、同步 frame 栈、`PendingTransaction.Parent` 嵌套路由、回复完成、线程退出 `BrDeadReply`、失败和异常回滚计划，保持 `FindCallingThread` 的契约。
- `arena.rs` 和 `parcel.rs` 管理 arena 绑定与映射 generation、首适配分配器、SG 指针修正、对象翻译和 `TfClearBuffer`。复制和 tmpfs 页操作在设备锁外执行，提交前重验 allocation 和 backing generation。
- `fd.rs` 与 B35 对接，管理 FD 预留、描述符写入、原子发布和回滚、`BinderParcelFdObligation` 的槽 generation 与 buffer 释放。宿主适配层只保留 FD 根和驱动句柄，等待期间不跨裸指针。
- `checkpoint.rs` 管理 Rust 侧捕获、验证、恢复和回滚。恢复失败需要撤回 frame 优先级边、FD 身份变更和已发布引用。已提交写命令不重放，只恢复挂起读阶段。

优先级接口迁入 Rust 调度器时，以 Binder transaction ID 和代次作为边键，提供反向索引。`withdraw(edge)` 移除本边并按剩余 donor 重算 owner rank。frame 交付、回复、线程退出、取消和快照回滚必须成对登记和撤销。提交 Binder 状态后在锁外提交优先级边和唤醒，不能在 Binder 锁内取得优先级锁。

Binder 初始采用每设备短锁，跨子系统顺序固定为准备资源、锁内校验代次并提交、锁外发布。持 Binder 锁时不得取得调度器锁、优先级锁、MM/页缓存锁、FD 表锁或进入 C#。以后如果拆锁，先定义设备、连接、节点/句柄、队列之间的稳定顺序。纯 guest 事务、回复、one-way、死亡通知和等待都在 Rust 内完成，不进入 C# 服务队列。

## 7. 确定性验证提案

测试目标是让 C# 服务消费和托管调度入口完全停住，同时确认 Rust Binder 的状态转换、等待和唤醒不依赖 C# 服务泵。测试使用预装 guest 代码、驻留数据和共享内存事件日志，不用日志或文件 I/O 作为因果信号，超时只防止挂死。

1. **服务泵闸门。** Native 与 Browser 在 1、2、4 核下设置显式闸门，关闭期间不执行托管服务 `Pump`、continuation 或驱动回调。参考 [HostDriverQueueTests.cs](../Fiberish.Tests/Core/HostDriverQueueTests.cs) 的确定性驱动闸门和 [rust_service_profile.py](../tests/browser/smp/rust_service_profile.py) 的所有者计数。单核需要规划中的分离执行上下文。断言 Binder 事件在闸门期间完成，并区分单任务等待、单 lane 休眠、局部同步和全局汇合。
2. **事务与嵌套。** 闸门期间完成 A 到 B 往返、A 到 B 再到 A 的嵌套回调（原调用线程未注册 looper）、连续同步请求、每节点 one-way 顺序和 `BcFreeBuffer` 推进。覆盖首条未释放时后续不越过、目标线程退出、目标进程退出、发送线程退出后远端回复、两个进程互发。放行闸门后断言每个请求只有一次完成，没有重复 `BrTransactionComplete`。
3. **死亡与重启。** 闸门期间关闭 owner、请求和清除死亡通知、重启 context manager。断言旧 cookie 的 `BrDeadBinder` 和 `BrClearDeathDone` 各一次，旧句柄不命中新对象，迟到确认被拒绝。覆盖恢复出的 `ClosedOwner`。现有语义参考 [BinderSyscallTests.cs](../Fiberish.Tests/Syscalls/BinderSyscallTests.cs) 的对象和重启用例。
4. **arena、SG 与 FD 生命周期。** 验证 `BindTaskContext` 完成后才发布文件。让两个 lane 对同一连接并发调用 `ValidateMmap/SetArena`，断言只产生一个 arena。覆盖分配耗尽、`TfClearBuffer`、SG 嵌套指针和父偏移、`acceptFds` 拒绝、目标无空闲 FD、复制中途故障和 `TfAcceptFds` 失败时不留下可见 FD、句柄或节点。接收方释放 parcel 时关闭仍由该 parcel 持有的 FD，接收方的槽已被复用时不误关新文件。发送方关闭源 FD 或退出进程后，已 pin 的传递按成功或回滚结束。测试使用暂停点固定交错。
5. **提交边界与快照。** 在 `WriteRead` 已消费全部写命令且尚无读消息时捕获快照，覆盖 one-way deferred、死亡 pending、FD obligation 和嵌套 frame。恢复后确认写命令不重放、只继续读阶段，再次捕获和恢复保持幂等。带 `FileTransfer` 或未完整消费写命令的请求拒绝捕获且原会话继续。注入恢复中途失败，断言连接、arena、FD 槽身份和优先级边回到预期状态。现有图验证参考 [BinderCheckpointIntegrationTests.cs](../Fiberish.Tests/Snapshots/BinderCheckpointIntegrationTests.cs)。另外增加双设备用例，让第一个设备完成带捐赠 frame 的恢复，第二个设备验证失败，检查 scheduler 保留或丢弃时的 `_dependencies` 清理。该用例可先验证当前回滚缺口是否可观察。
6. **服务隔离基线。** 用真实 C# 宿主 ioctl 占住 active 票据，闸门保持扣住，同时在 Rust 完成纯 Binder 嵌套调用、one-way、死亡通知以及 B30–B34 后的定时器和 futex。断言无关任务推进，请求和完成各一次，服务队列深度与全局停止计数不增加。上述用例需要 Native 和 Browser、多核以及单核各自给出因果证明，不能用计时代替。
