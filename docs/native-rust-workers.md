# B29–B38 独立 Rust vCPU、异步宿主服务与 Binder

这是 B28 之后的实施计划。当前实现见[内核边界](native-rust-kernel.md)和[迁移路线图](native-rust-roadmap.md)。下文的接口和批次均为拟议设计。

## 目标和判据

在同一会话内让 Rust 独立调度所有 guest 任务。挂起 C# 服务线程时，纯计算、已具备资源的 Rust 系统调用、任务切换、定时唤醒和纯 Binder IPC 仍应前进。依赖该服务结果的任务可以等待，原 worker 可立即运行另一项符合亲和性的任务。

| 组件 | 最终职责 |
| --- | --- |
| Rust 会话和 vCPU | 持有运行队列、任务和进程图、执行权、等待队列、抢占、CPU 计时、调度策略、上下线和停机协议。每个 worker 自行取任务、执行、结算和再调度 |
| Rust 内核子系统 | 拥有 syscall 分发和重启、信号及 ptrace、futex、timer、Binder、FD、VFS、IPC、网络就绪、MM、缺页、原子慢路径和 JIT 失效的并发状态与决策 |
| C# 服务线程 | 启动及关闭宿主资源，按票据调用平台、设备和现存托管驱动，返回数据、错误或外部事件。不得选任务、续跑、写 guest 寄存器、投递 guest 唤醒或决定 checkpoint 一致性 |
| C++ 和 JS | C++ 执行有界 CPU 时间片、JIT 代码和底层 MMU 原语，JS 提供浏览器事件、模块和 I/O。由 Rust 决定调度、授权、失效、同步和回收时机 |

Native 与 Browser 共用 Rust 状态机。单核也走相同的任务与服务协议。N=1 时若内联执行会阻塞服务泵，需分离执行上下文。Browser i386 维持现有单核支持范围。SMP 的 lane 0 和其他 lane 权限相同。C# 服务线程不占 guest vCPU 名额。

### 现有代码的迁移边界

[B29 调度与执行权审计](b29-scheduler-audit.md)梳理了任务选择、worker 回调、共享停止字和整轮资源释放的边界，并列出解除汇合前需要验证的竞态。

[B29 内存与执行器审计](b29-memory-audit.md)区分缺页暂存、基础页表提交、TLB 消费和代码缓存确认，列出了共享页别名、原子操作与 JIT 回收的迁移条件。

| 当前入口 | 迁移和删除条件 |
| --- | --- |
| [KernelScheduler](../Fiberish.Core/Core/KernelScheduler.cs)、[优先级](../Fiberish.Core/Core/KernelScheduler.Priority.cs)、[Process](../Fiberish.Core/Core/Process.cs) 和 [FiberTask](../Fiberish.Core/Core/FiberTask.cs) | 迁出运行循环、就绪选择、线程组、亲子关系、任务状态、等待和续体。把宿主启动、查询和关闭收敛为会话接口，删除托管可写副本 |
| [Native pool](../Fiberish.Core/Core/KernelScheduler.NativeCpuPool.cs)、[Browser pool](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs) 和 [Browser C++ 适配](../libfibercpu/src/browser_smp.cpp) | 将提交、完成、线程绑定生命周期、停止、资源释放和空闲管理放进 Rust。C++ 只暴露执行器与平台原语。移除按轮借用的任务数组和托管 `Begin/Advance` 热路径 |
| [宿主服务](../Fiberish.Core/Core/KernelScheduler.HostService.cs) 和 [Browser 中断桥](../Fiberish.Core/Core/BrowserSchedulerHostBridge.cs) | 限定为宿主端收发。Rust 拥有队列容量、事件路由、等待者表和动作决策，托管代码只持有宿主对象和未完成的驱动调用 |

每批明确当前读写者、所有权切换点和退役路径。按功能切换时保留尚未迁移功能的安全边界。已经迁移的功能删除旧实现，不引入生产双写、第二套调度器或整轮执行回退开关。Rust 不能在持有调度锁或子系统锁时等待另一 worker、进入 C#、执行可能缺页的复制或等待 I/O。

## 三条独立的执行路径

~~~text
Rust worker i   领取任务 ── CPU 运行 ── 处理退出 ── 领取下一任务
                                      │
                         需要宿主能力时登记等待并发布请求
                                      ↓
Rust 请求队列 ──────→ C# 服务线程 ──────→ Rust 完成队列
                                            ↓
Rust 事件处理       校验任务和操作代次 ──→ 唯一就绪票据 ──→ 唤醒合适的 worker

Rust Binder       事务提交 ──→ 接收线程就绪 ──→ 回复原调用者
~~~

### 执行权与调度

- 从 [task.rs](../Fiberish.Kernel/src/task.rs)、[scheduler.rs](../Fiberish.Kernel/src/scheduler.rs) 和 [resident](../Fiberish.Kernel/src/resident/pool.rs) 演进。第一版用每会话一个短锁保护就绪队列的选择、摘除和领取。锁外执行 CPU、内核操作与回调。测得竞争后再决定是否分片。
- 用任务 ID 和生命周期代次标识逻辑任务。执行权再携带运行代次、lane 与 engine 身份。一项任务最多有一个有效就绪票据、一个执行者，且两者互斥。抢占先保存 CPU 状态并放弃执行权，再发布就绪票据。迁移后旧 lane 的迟到结果不得写回。
- 把优先级、亲和性、实时任务、交互预算、老化、依赖和优先级继承、进程 CPU 计时及运行期限移入 Rust。把 C# 的任务列表、父子关系和等待原因逐项改成 Rust 句柄或只读查询。每份状态只有一个写入来源。
- 拆开任务、CPU 时间片、宿主请求和地址空间授权的生命周期。原先整轮保活的引擎、页、FD、futex 和缓冲区引用跟随实际使用者。长期等待释放 CPU 与短期 MM 读取保护，只保留请求确实需要的引用。最后一个使用者退出后才可复用。

### 服务、等待与唤醒

1. 服务请求使用多生产者、单消费者队列，完成允许多个异步生产者提交，由 Rust 领取。Rust 在发布前分配操作 ID，登记任务等待，预留有界请求容量、字节额度和完成槽。请求携带会话代次、任务身份、操作 ID、资源代次和受控缓冲区句柄。队列满时只让申请者等待额度，保留取消、唤醒和关闭通道。禁止一个等待额度的任务占用另一项完成所需的资源。
2. 以 [task/async_op.rs](../Fiberish.Kernel/src/task/async_op.rs) 的一次性交付为基础。若完成早于挂起，正在运行的任务直接取得结果。若挂起先完成，Rust 将结果与原任务绑定并只入队一次。登记与放弃执行权之间的完成必须可见，禁止任务仍在运行就被第二个 worker 领取。
3. C# 消费请求、启动异步驱动调用并继续取下一项。同步阻塞的驱动交给隔离的宿主执行器。完成只发布结果和通知。Rust 负责核验、复制回 guest、处理部分成功和决定重启。禁止跨等待保存裸 guest 指针、托管栈引用或 Rust 借用。取消不能撤销已经发生的外部写入。
4. 任务等待使用每操作状态。worker 仅在无可运行任务时使用自己的唤醒序号和等待原语。发布者先入队再通知，休眠者登记后复查队列和序号。完成按任务路由，即使原 lane 已换任务、离线或迁移也能交付。只有确实依赖原线程的执行器操作才能挂起该 lane。
5. Native 用可唤醒的等待原语，Browser 用共享内存通知和可重入事件循环的 pthread 入口。空闲 worker 仍需处理 JIT 消息。由 Rust 安排最近期限并指定可唤醒的事件消费者。所有 lane 空闲时，定时、宿主完成、信号和关闭都必须能独立唤醒 Rust。运行中的 lane 在有界安全点检查事件，禁止依靠 C# 定期调用 `Advance` 或忙轮询。
6. 完成、信号、超时、退出和撤销竞争同一终态。分离用户可见完成与底层资源释放。迟到的驱动回复只归还它持有的资源，不能复活已退出任务，也不能误投复用的 TID、FD、地址或会话。

### 定向停止与共享资源

| 操作 | 同步范围 |
| --- | --- |
| I/O 等待、普通系统调用、Binder 回复、futex | 对应任务或等待队列。服务请求不得写全局停止字 |
| 单步、信号、迁移、抢占 | 目标任务及当前执行它的 lane。已迁移时重新核验归属，未运行时记录待处理状态 |
| 修改映射、COW、代码失效、首次宽原子保护 | 对受影响的 MM、共享 backing 别名或代码缓存划定目标集合。只等待可能仍使用旧授权的执行者 |
| exec、进程退出 | 关闭相关线程组的准入，撤销其请求并等待其执行权归还。处理共享 MM、文件表及跨进程引用 |
| 全会话快照、关闭、不可恢复错误 | 显式关闭全局准入，等待全部相关任务与外部借用安全退出 |

Rust 维护每个 MM 的代次和活跃 lane 集合。破坏性修改先阻止旧代次的新进入，再抓取目标集合，发送携带原因、作用域和序号的定向中断。接收方离开旧代码和翻译后确认，等待期间不得持有确认路径需要的锁。完成修改并发布新代次后，重新进入的引擎先同步 TLB 与代码缓存。休眠、迁移和退出须与捕获目标集合互斥或复查代次。超时只能诊断和安全终止，不能替代确认。

[B27 读取保护](../Fiberish.Kernel/src/mm_lifetime.rs)继续负责 backing 回收。[TLB 环](../libfibercpu/src/mem/mmu.h)需要明确的发布协议，不能让新读者与普通数组写入并发。[Browser 宽原子页](../libfibercpu/src/browser_smp.h)按宿主 backing 关联全部别名。迁移阶段无法证明目标集合完整时保留显式汇合并记录原因，禁止静默放宽访问权限。

## Binder 直接迁入 Rust

[B29 Binder 与 I/O 边界审计](b29-binder-io-audit.md)记录了现有连接、事务与 FD 的生命周期，并列出迁移时需要验证的锁顺序、提交边界和快照恢复条件。

从现有 [Binder 设备](../Fiberish.Core/VFS/BinderDeviceInode.cs)、[对象和文件传递](../Fiberish.Core/VFS/BinderDeviceInode.Objects.cs)及[快照图](../Fiberish.Core/VFS/BinderDeviceInode.CheckpointGraph.cs)提取行为契约。目标为 `Fiberish.Kernel/src/binder/`，保持现有 64 位协议、错误码和设备隔离。guest 间 IPC 直接使用 Rust 内核对象和调度器。只有真正的外部设备操作才产生宿主请求。

| 阶段 | Rust 所有权 | 必须验证 |
| --- | --- | --- |
| B36a 对象图，B30 后即可开工 | 每设备的 context manager、连接、线程、节点、句柄、强弱引用和死亡通知。逻辑 ID 含代次 | 服务重启、句柄复用、引用释放和旧死亡 cookie |
| B36b 事务，接入 B33–B34 | 命令解码、消费游标、同步调用栈、嵌套回调、回复路由、线程池请求、poll 和等待。每节点的单向事务保持顺序 | A 调 B 再回调 A，接收线程退出，单向顺序，等待者取消，空闲 looper 唤醒 |
| B36c 内存与 FD，依赖 B32、B35 | arena、buffer 引用、对象翻译、scatter/gather、FD 数组、描述符预留与失败回滚 | 复制中途失败、拒收、发送者关闭后复用 FD、接收者释放 parcel、跨进程映射变化 |
| B36d 切换与恢复 | 在 Rust 重建对象图、事务栈、队列、等待和已提交边界。移除托管 Binder 状态机、集合及专用等待路径 | 恢复只继续未完成的读阶段，已提交写命令不再执行。沿用[现有快照约束](emulator-snapshots.md)，无法恢复的在途 FD 传递须拒绝捕获且原会话可继续 |

第一版每 Binder 设备一个短锁，先确保跨连接事务一致。持锁只做管理和发布。先准备请求、固定资源，在锁外完成可能缺页的复制与 FD 预留，再校验代次并提交或回滚。接收方不得观察到部分安装的描述符。发布后释放锁再唤醒，禁止持锁等待回复、宿主、MM 确认或调度器。只在测出竞争后拆分锁，并为跨连接操作规定稳定顺序。

### B36a 设备、连接、线程、对象引用和死亡通知

[Rust 设备模型](../Fiberish.Kernel/src/binder/device.rs)用一个设备锁保护连接、线程绑定和 context manager。每次打开产生独立的连接句柄，复制同一打开描述符时应共享该句柄。连接的使用者必须匹配进程身份和生命周期代次。关闭 manager 所在的连接会撤销本次注册，设备保留首次成功注册的 UID。相同 UID 可以重新注册，旧 manager 句柄随之失效。

Linux 任务执行 `BINDER_THREAD_EXIT` 后仍可在同一连接上重新绑定。此时 TID 和任务代次都没有变化，因此每次新绑定还要分配独立代次。当前任务同步退出使用 `exit_thread`。异步清理使用 `retire_thread` 和原绑定句柄，迟到的清理不能删除新绑定。

[死亡通知](../Fiberish.Kernel/src/binder/device/death.rs)按设备、持有连接、目标和登记代次识别一次订阅。句柄 0 的目标是特定代次的 manager，普通句柄的目标包含节点身份和连接内的句柄编号。两者共用持有连接的先进先出队列。目标所有者关闭时，设备对每条仍有效的订阅投递一次 `DeadBinder`。如果持有者仍保留引用，在所有者关闭后订阅也会立即收到通知。

订阅方领取死亡通知后才能确认。通知已入队但尚未确认时，清除请求会推迟到确认后，再投递一次 `ClearDeathDone`。关闭订阅方连接会丢弃它的订阅和待领事件。普通句柄的引用数降到零时，未清除的订阅会保留句柄，强弱引用计数和缓冲区固定计数不因此增加。

[重启测试](../Fiberish.Kernel/src/binder/device/death/tests.rs)让同一连接用相同 cookie 订阅两代 manager，在两代都关闭后先后领取、逆序确认。Rust 的精确确认接口要求提供订阅句柄和 cookie。B36b7–8 说明了命令中只有 cookie 时的匹配顺序。当前模型由调用方提供进程和任务身份，任务退出仍待接入。

[普通节点和句柄](../Fiberish.Kernel/src/binder/device/object.rs)也使用设备锁。节点由设备、所有者连接和代次标识。每个持有连接为同一节点保留一个非零句柄。首次获取句柄会增加一次临时传递引用。[引用计数](../Fiberish.Kernel/src/binder/device/reference.rs)分别维护长期和临时的强弱引用。目标缓冲区可在持有连接关闭后继续保留节点，调用方须用对应的 `BufferPin` 解除固定，重复释放会失败。

若节点的第一个引用是强引用，设备依次排入 `IncRefs` 和 `Acquire`。所有者领取后按事件编号确认，迟到的确认无法作用到下一次引用。释放最后一个引用时，设备按确认进度发出 `Release` 和 `DecRefs`。关闭连接前会先核对所需的通知序号数量，容量不足则保留原连接和全部引用。无需通知的清理仍可执行。当前接口按连接批量领取通知，后续事务层还需将通知路由到正确的线程。

[普通句柄测试](../Fiberish.Kernel/src/binder/device/death/ordinary_tests.rs)覆盖同一节点的多轮引用。若所有者仍在线，回收节点要等到最后一个句柄移除、缓冲区解除固定且所有者领到本轮 `DecRefs`。重新获取引用时会使旧的通知序号失效。即使所有者在同一批中领到旧 `DecRefs` 和新 `IncRefs`，旧通知也不能提前结束新一轮引用。

[跨设备与并发关闭测试](../Fiberish.Kernel/src/binder/acceptance.rs)覆盖不同设备使用相同本地句柄编号、两个持有者并发关闭、旧的 `DecRefs` 尚未领取时重新取得引用，以及 manager 重启后迟到的确认和缓冲区释放。适配层须保留句柄所属的连接，不能只凭数值查找对象。

[死亡通知并发测试](../Fiberish.Kernel/src/binder/watch_acceptance.rs)让两个线程分别登记或清除订阅、关闭节点所有者连接。持有引用时，无论登记与关闭谁先完成，都应收到一次 `DeadBinder`。仅剩订阅时，若先清除，只收到 `ClearDeathDone`。若先关闭，须先领取并确认 `DeadBinder`，再收到 `ClearDeathDone`。测试还让新连接复用相同句柄编号和 cookie，在新通知已领取时用旧订阅尝试清除和确认，验证新通知仍可正常确认。

运行 Binder 模型和并发测试可使用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib binder::`。

### B36b1–2 逐条提交 Binder 写命令

[写命令解码器](../Fiberish.Kernel/src/binder/command.rs)按 64 位 Binder 布局处理 17 个命令码。调用方提供写区大小、已消费字节数、按相对偏移复制数据的函数和命令处理函数。解码器先取 4 字节命令码，再按需取本条命令的正文。普通事务正文占 64 字节，scatter/gather 事务多 8 字节。死亡通知的句柄和 cookie 紧密排列，占 12 字节。解码结果不携带 guest 填写的发送者身份。

只有处理函数成功后，游标才跨过当前命令。复制失败返回 `-EFAULT`，长度不足或写区超过 1 MiB 返回 `-EINVAL`，未知命令返回 `-EOPNOTSUPP`。处理函数的错误原样返回。调用方可以从保留的游标重试，已完成的命令不会再次提交。

[验收测试](../Fiberish.Kernel/src/binder/command_acceptance.rs)从字节流检查字段位置、复制顺序、错误和重试。可用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib binder::command` 复测。生产 ioctl、guest 内存访问、事务交付和读阶段仍由托管实现处理。

### B36b3–4 按连接管理 Binder 线程登记

[设备状态](../Fiberish.Kernel/src/binder/device.rs)为每个连接单独记录注册上限和当前数量。新连接的上限为零。`BC_ENTER_LOOPER` 允许线程进入消息循环，不占注册名额。`BC_REGISTER_LOOPER` 占用一个名额。已经进入或注册的线程再次执行任一命令都会收到 `-EINVAL`。调低上限不会移除已注册线程，只有当前数量降到上限以下才能再注册。

`BC_EXIT_LOOPER` 保留线程与连接的绑定。`BINDER_THREAD_EXIT` 和任务退出会解除绑定。三条路径都只在原线程已注册时归还名额。重新绑定会产生新的成员代次，旧句柄无法影响新登记。B36b12–14 说明调用队列如何通知等待读取的线程并请求补员。

[线程登记验收](../Fiberish.Kernel/src/binder/looper_acceptance.rs)让两个线程竞争最后一个注册名额，获胜者退出消息循环并归还名额后，另一线程才能注册。另一项测试由同一个线程依次执行进入、退出和注册。注册因名额不足失败时，前 8 字节已经提交。提高上限后只重读偏移 8 的注册命令。

### B36b5–6 将命令应用到当前线程和连接

[命令处理入口](../Fiberish.Kernel/src/binder/device.rs)在设备锁内核对连接、线程生存期和本次绑定的代次，再修改状态。读取 guest 字节发生在锁外。若复制期间线程退出又重新绑定，旧成员提交的命令返回 `-EINVAL`，消费游标留在该命令开头。

这一步接通三种线程登记命令、四种句柄引用命令和两种节点确认命令。句柄 0 的引用命令成功且不改变计数。普通句柄只调整调用者连接的常驻引用，随 buffer 转移的引用保持不变。[节点确认](../Fiberish.Kernel/src/binder/device/object.rs)按所有者连接、指针、cookie 和事件类型找到已交付的通知，再用精确通知 ID 完成确认。若新通知已交付且指针、cookie、类型均相同，guest 命令没有额外的序号可以区分旧确认的重放。

[命令执行验收](../Fiberish.Kernel/src/binder/apply_acceptance.rs)通过公开接口检查命令重试、线程重新绑定和引用隔离。未接通的命令返回 `-EOPNOTSUPP`，保留消费游标。

### B36b7–8 按连接和交付顺序确认死亡通知

[死亡通知命令](../Fiberish.Kernel/src/binder/device/death.rs)从当前线程取得持有连接。`BC_REQUEST_DEATH_NOTIFICATION` 使用句柄 0 时订阅当前 manager，其他句柄指向该连接持有的节点。普通节点的所有者已关闭时，成功订阅会立即排入一次 `DeadBinder`。

同一连接可以在 manager 重启后重复使用 cookie。清除句柄 0 上的订阅时，优先处理该 cookie 下仍有效的最早一代。若它已在等待确认，重复清除返回 `-EINVAL`，保留新订阅。`BC_DEAD_BINDER_DONE` 只携带 cookie，因此按此连接上实际交付的先后顺序，确认首个同 cookie 且尚未确认的通知。使用精确订阅 ID 乱序确认时，相应通知也会从待确认队列移除。前一项完成后，协议无法区分完全相同的命令重放与对下一项的合法操作。

[字节流验收](../Fiberish.Kernel/src/binder/death_command_acceptance.rs)把 16 字节清除命令和 12 字节确认命令放在一起。通知还未交付时，清除请求已生效，确认失败，游标停在 16。领取通知后沿用原缓冲区从 16 重试，游标到达 28，只收到一次匹配的 `ClearDeathDone`。

### B36b9–11 同步调用、嵌套回调与线程退出

[同步调用](../Fiberish.Kernel/src/binder/device/call.rs)为每笔请求分配带设备身份和代次的调用 ID。发送时在调用者栈上压入出站帧，并向该线程的队列写入 `TransactionComplete`。接收方领取事务时才压入入站帧。回复只弹出栈顶入站帧，调用者领取对应的回复或失败事件时才移除匹配的出站帧。线程私有队列优先，只有已进入消息循环且调用栈为空的线程能领取连接队列里的工作。

[嵌套回调验收](../Fiberish.Kernel/src/binder/call_acceptance.rs)覆盖 A 调 B、B 调 C、C 回调 A。回调沿仍有效的调用链返回最近的匹配线程，同一连接的其他线程无法抢走它。若 B 退出，A 收到 `DeadReply`，这条链随之断开。即使 A 随后又发起其他请求，C 对 A 的新调用也应进入 A 的连接队列。

[退出和容量验收](../Fiberish.Kernel/src/binder/call_exit_acceptance.rs)检查回复与线程退出并发、线程号复用和队列满时的行为。发送者提前退出会撤销尚未交付的请求。接收线程已经领取时，迟到的回复只给回复方返回 `DeadReply`。发送同步事务或回复时，若本线程已有 256 条私有消息，命令返回 `-EAGAIN`，消费游标不前进。目标队列已满时，新调用在本地收到 `FailedReply`，已受理的调用仍能收到回复或退出通知。若关闭连接时因对象通知序号不足而失败，已领取的调用和仍在排队的调用都能按原 ID 完成。

当前只接收标志为零、数据和偏移表为空的普通同步事务及回复。调用、引用和死亡通知仍分队列领取。单向事务、非空 parcel、scatter/gather 和 `BC_FREE_BUFFER` 返回 `-EOPNOTSUPP`。优先级传递和 guest 内存复制仍待接入，生产 ioctl 仍由托管路径处理。

### B36b12–14 等待调用事件与请求补充 looper

[等待登记](../Fiberish.Kernel/src/binder/device/call_wait.rs)和调用队列共用设备锁。已经可读时，`arm_call_wait` 立即返回 `Ok(None)`。否则它为本次线程绑定挂上一次性等待，重复登记返回 `-EBUSY`。线程私有事件只通知对应成员。连接收到普通调用时，通知该连接上已登记且调用栈为空的 looper。通知只提示重新检查，先领取事件的线程取得工作，其余线程可以重新登记。

发布者在锁内取走等待者，在锁外执行唤醒。若取消先发生，等待者不会被通知。若发布者已取走等待者，丢弃旧句柄不会撤回通知，也不会取消新登记。线程退出或连接关闭会通知仍在等待的成员。关闭预检失败时，原登记继续有效。

[读取调用事件](../Fiberish.Kernel/src/binder/device/call.rs)时，调用方用 `allow_spawn` 表示正在领取本轮首条事件且还有空间写入补员请求。只有领取成功、当前线程为 looper、没有可接收连接工作的其他等待者、已注册线程数低于上限且尚无未处理的请求时，`CallDelivery` 才会携带 `spawn_looper`。同一连接只有成功注册 looper 后才能再次请求补员。该提示不会自行创建线程。

[等待验收](../Fiberish.Kernel/src/binder/call_wait_acceptance.rs)让两个线程同时竞争登记等待和发送请求。请求先到时，登记直接返回可读。登记先完成时，接收方得到一次唤醒。两种情况都只允许领取一条请求。唤醒和析构时都会重新查询设备，测试分别核对执行次数，并保留首次查询结果。

[补员验收](../Fiberish.Kernel/src/binder/spawn_acceptance.rs)让同一连接的两个线程同时领取各自的私有事件。两者都拿到正确事件，只有一个拿到补员请求。测试还在注册名额充足时分别允许和禁止补员，核对线程退出消息循环后仍能收到私有通知，重新进入后能领取先前排队的调用。

这些等待只覆盖受控调用队列。B36b15–17 说明任务如何根据通知挂起和恢复。

### B36b15–17 只挂起等待 Binder 调用的任务

[受控调度会话](../Fiberish.Kernel/src/exit/controlled.rs)创建的 `DispatchBinder` 只接受本会话当前运行的任务票据。登记等待前会核对线程号、任务代次以及连接所属线程组的编号和代次。Binder 等待与标量服务请求、整页读取共用同一个任务异步操作槽，不占宿主请求或字节额度。

[登记与唤醒](../Fiberish.Kernel/src/exit/dispatch/service/binder.rs)分三步。调度器先预留操作槽，释放会话锁后向 Binder 登记等待，再检查运行票据和操作编号并保存等待句柄。若事件已经可读，`wait_call` 返回 `Ok(true)`，释放预留且不取走事件。若运行先结束，调度器撤销尚未完成的登记，按原来的 `Requeue` 或 `Park` 处理。迟到的登记结果不能覆盖新操作。

登记完成后，尚未收到通知的任务会挂起。通知若在执行回调结束前到达，任务可当场领取，也可在回调结束后重新排队。已经挂起的任务按唤醒时的调度时钟、CPU 亲和性和地址空间暂停状态重新就绪。通知只提供一次重试机会。`take_call_wake` 返回登记时的线程句柄，调用方仍须检查成员是否有效以及事件是否仍可领取。

Binder 先释放设备锁，再通知调度器。任务清理时可以在会话锁内取消对应设备的内部等待。这条路径只移除精确登记，销毁内部唤醒对象时不会回调调度器。

[同一工作线程上的嵌套调用](../Fiberish.Kernel/src/exit/dispatch/binder_acceptance.rs)让服务端 B 先登记等待。A 调用 B 后挂起，原工作线程先运行独立任务，再执行 B。B 通过普通强引用回调 A，双方按调用栈逆序领取对应回复。整个过程不需要宿主服务线程处理请求。

[竞态测试](../Fiberish.Kernel/src/exit/dispatch/binder_races.rs)在回调结束前从另一线程发布事件，验证任务只能在回调结束后迁移一次。测试还让新任务复用线程号，确认旧成员的第二次通知既不会唤醒新任务，也不会把旧事件送到新成员。

任务、线程组或会话结束时，调度器会撤销仍在等待的登记，丢弃未领取的提示。设备上的成员与连接仍由调用方显式管理。这里接入的是受控 Rust 会话中的同步调用等待。生产 guest 的 Binder ioctl、引用与死亡通知等待以及非空 parcel 仍待接入。

### B36b18 浏览器工作线程上的 Binder 调用

[浏览器探针](../tests/browser/smp/binder_probe.rs)启动两个 pthread。服务端在 lane 1 登记等待并挂起，调用方在 lane 0 发出同步请求，取走发送完成事件后登记等待。此时调用方即使返回 `Requeue`，调度器也必须让它挂起。原工作线程在同一 lane 上执行另一个独立任务，确认没有剩余就绪任务后才放行服务端。

服务端领取请求并回复，调用方按原调用 ID 领取回复。两端都要使用新的执行代次，每份唤醒提示只能领取一次。主调线程在创建工作线程后只等待它们结束，再核对结果，全程不处理 Binder 请求。两条 Binder 连接属于同一受控线程组，分别由不同线程使用。这个探针覆盖共享 Wasm 内存上的 Rust 调度和 Binder 事件交接，未经过生产 guest ioctl。

沿用 B30 的 [Chrome 运行命令](../tests/browser/smp/run.py)，每次启动必须恰好输出一条完整的 `[b36] browser rust binder ok` 记录。

### B36b19 单向事务的放行条件

[现有发送与释放流程](../Fiberish.Core/VFS/BinderDeviceInode.cs)按接收方节点串行处理单向事务。目标是同一节点时，不同发送方和不同句柄共享顺序。第一笔进入接收连接的队列，其余已受理的事务按节点排队，每笔都已占用接收方缓冲区并持有目标节点。其他节点上的事务可以同时进入连接队列。

发送方收到 `TransactionComplete` 只表示请求已受理。接收线程取走事件、读取数据或退出都不会放行同一节点的下一笔。只有接收连接成功释放已交付的缓冲区，下一笔才进入连接队列并通知等待读取的线程。关闭接收连接时需要释放全部缓冲区并丢弃后续请求。关闭发送连接不会撤销已经受理的事务。

[对象引用与固定](../Fiberish.Kernel/src/binder/device/object.rs)让普通节点在最后一个发送方句柄释放后仍能存活。句柄零由当前管理者的登记代次标识，重启后的管理者不能继承旧请求。[快照校验](../Fiberish.Core/VFS/BinderDeviceInode.Checkpoint.cs)还会核对已交付的缓冲区和排队中的事务是否与分配记录一致。B36c 接入真实映射时，还需验证映射代次、处理复制失败重试，并保证 FD 和对象引用能随失败回滚。

### B36b20–22 接收方缓冲区与单向事务队列

[受控单向事务](../Fiberish.Kernel/src/binder/device/oneway.rs)通过 `bind_arena` 为接收连接登记一次容量，最多 4 MiB。每笔已受理的请求都预留空间，包括还在等待同一节点前序事务释放的请求。分配器从低偏移向上选择第一个足够大的空隙，按 8 字节对齐，空载荷也占 8 字节。连接最多保留 8192 笔分配。`BufferId` 同时标识接收连接、偏移和分配代次，旧 ID 不能读取或释放后来占用同一位置的载荷。

`send_one_way` 接受普通字节串。第一笔请求与同步事务共用接收连接的队列，后续请求按目标节点或管理者代次排序。发往普通节点的每笔事务都单独固定目标节点，直到对应缓冲区释放。发送线程即使正在等同步回复也能发送单向请求，发送和领取都不会改变调用栈。发送线程的私有队列已满时返回 `-EAGAIN`。接收队列或目标节点的等待队列达到 256 条时，新的请求在发送方收到 `FailedReply`。已经受理的请求保留放行资格。

接收方通过 `take_call_event` 或 `take_call_delivery` 取得 `OneWay` 事件后，同一连接上的有效成员可以读取或释放该缓冲区。`read_buffer` 只复制原始字节，输出空间不足时保持原样。读取时只在设备锁内校验身份、交付状态和长度，并取得不可变载荷的共享引用。复制在解锁后进行。即使另一线程随后释放缓冲区并复用相同偏移，已通过校验的读取仍取得原数据。释放最后一个目标缓冲区时若无法分配对象通知序号，`free_buffer` 返回 `-EOVERFLOW`，原数据和排队顺序都保留，调用方可以重试。

[顺序和容量验收](../Fiberish.Kernel/src/binder/oneway_acceptance.rs)让不同发送方交错发送同步和单向事务，核对接收顺序以及原同步调用的回复。测试先用一笔 4 MiB 请求占满字节额度，再单独验证分配数量上限。32 个节点各保留一笔已交付和 255 笔等待中的事务，字节额度仍有剩余，此时第 8193 笔请求会被拒绝。释放一个缓冲区只能再接纳一笔。

[竞态验收](../Fiberish.Kernel/src/binder/oneway_races.rs)让两个成员同时释放同一个缓冲区。只有一次释放能成功，下一笔事务只能交付一次。另一项测试让读取与释放、复用同一偏移并发进行。读取要么取得完整的原数据，要么返回 `-EINVAL` 并保留整个输出缓冲区。测试还检查了管理者重启，以及延迟发送时只有发送方收到完成通知、接收方直到前一笔释放才被唤醒。

这里只登记容量和偏移。生产 guest 的映射、复制故障重试、对象和 FD 传递仍待 B36c 接入。`apply_command` 仍拒绝带单向标志的事务和 `BC_FREE_BUFFER`，避免将 guest 地址当作内部缓冲区 ID。

### B36b23–25 查询线程与连接的 Binder 调用就绪状态

[调用队列的 poll 接口](../Fiberish.Kernel/src/binder/device/call_poll.rs)支持两种查询。指定成员时，线程自己的事件可以直接读取。要领取连接上的来件，线程还必须是调用栈为空的 looper。指定连接时，只要有一个现存成员满足可读条件，连接就可读。如果只有连接上的来件在排队，所有成员都没有本地事件，也没有合格的 looper，连接查询就返回零。第一个合格的 looper 进入时会触发等待中的通知。

`poll_calls` 只返回请求掩码中的 `POLLIN` 位。查询和订阅都先检查设备和连接。指定线程时还会检查成员代次，即使掩码未请求读事件也会检查。`arm_call_poll` 在设备锁内完成检查和登记。目标已经可读或未请求读事件时返回 `Ok(None)`。其余情况下，每份订阅都持有独立的 `CallPollWait`。同一成员可以同时拥有多份订阅和一个任务等待。订阅不参与 looper 补员判断。

通知只提示调用方重新查询。另一个线程可能先取走来件，此时需要重新登记。释放订阅只能取消尚未从设备中取出的那份通知。设备解锁后才唤醒或销毁回调。成员退出会通知该成员的订阅者，连接成功关闭会通知其余所有订阅者。关闭预检失败会保留原订阅。

[就绪条件测试](../Fiberish.Kernel/src/binder/poll_acceptance.rs)检查线程和连接的查询范围、looper 补员条件、单向事务的交付时机。[并发测试](../Fiberish.Kernel/src/binder/poll_races.rs)让登记和来件同时发生。来件先到时，登记直接返回。登记先完成时，订阅者恰好收到一次通知。两种顺序都只能取走一条消息。测试还会在唤醒和销毁回调时重新查询设备。

这里只观察同步和单向调用队列。对象引用通知、死亡通知和 guest 的 FD、poll、epoll 路径仍待接入。

## 实施顺序和退出条件

批次号表示交付边界。B31 与 B33 的队列部分可并行。B36a 可以提前开发，Binder 无需先改成 C# 串行服务。B38 汇总验证，每批都要跑对应的并发与取消回归。

| 批次 | 交付 | 通过条件 |
| --- | --- | --- |
| B29 | 清点跨线程写入、锁顺序、回调和借用。给每次停机记录原因、目标、触发任务、等待时间与未确认者 | 能区分单任务等待、单 lane 休眠、局部同步和全局汇合。用 B28 复现服务停顿，得到可重复的基线 |
| B30 | Rust 持有进程与任务关系、运行队列和执行权。拆分整轮的资源保活，先在受控任务集由 Rust 独立选择和重新派发 | 并发领取同一任务只有一个成功。覆盖迁移、亲和性、退出、引擎复用、旧完成到达。持有一个 lane 时其他 lane 可以切换任务 |
| B31 | 定向中断、每 lane 通知、确认代次、空闲与离线协议。复用安全点，移除普通请求对共享停止字的依赖 | 覆盖中断先于休眠、迁移中断、重复或过期确认、同时互发、退出中断。无关 lane 保持前进 |
| B32 | Rust 持有 MM 准入、失效范围和代次。保护 fork/COW、映射替换、页表和翻译缓存，覆盖共享 backing 别名 | 保持一个受影响 lane 未确认，修改不能提前成功，独立 MM 继续。确认后旧权限和旧代码不可再用 |
| B33 | 统一 [host_service](../Fiberish.Kernel/src/host_service.rs)、[io_queue](../Fiberish.Kernel/src/io_queue.rs) 和任务操作的票据协议。迁移真实 ioctl、文件读取和异步缺页，C# 仅收发宿主请求 | 下述服务隔离测试在 Native 和 Browser 通过。覆盖队列满、完成先到、信号重启、取消、设备失效及迟到回复 |
| B34 | 全量切换 Rust 调度和事件循环。迁移优先级、时钟、信号、帧构造、ptrace、futex、进程退出与 exec。移除 C# 选任务、按轮授权和完成回写 | 暂停服务线程仍能处理纯 guest 定时器、信号、futex 和任务切换。全空闲后可唤醒，混合 ISA 与单核无托管调度回退 |
| B35 | Rust 持有 FD、文件偏移、VFS、页缓存、管道、epoll、socket、TTY 和设备等待的并发状态。逐操作引用替代整轮借表 | 阻塞一个驱动时无关 FD 和任务仍前进。覆盖关闭复用、共享偏移、短传输、边沿通知、跨页与重新映射。衔接原 B21b、FS-29 |
| B36 | 完成上述 Binder 四阶段，切换 Android 路径 | 暂停 C# 服务线程，纯 Binder 请求和回复仍完成。通过 Android 服务发现、嵌套调用、死亡通知和恢复 |
| B37 | Rust 接管宽原子保护、JIT 失效、回收及缓存压力协调，删除剩余的整轮并发控制 | 共享别名和旧代码均安全，独立资源仍可前进。记录任何仍需全池同步的路径和原因 |
| B38 | Rust 建立 checkpoint 和停机的一致性边界。删除旧 round、lease、托管调度及重复状态实现，复查 Native、Browser、单核和混合 ISA | 冷恢复与长期压力通过，普通服务无全局停机。C# 仅保留平台服务及适配，Rust 是唯一 guest 调度和 Binder 状态来源 |

### B29 服务调用基线

[基线脚本](../tests/browser/smp/stop_baseline.py)用 Zig 编译 [AArch64 测试程序](../tests/browser/smp/stop_baseline.c)。默认让开启 SMP 的 Browser 发布包和 Native CLI 分别在 2 核和 4 核下运行同一个 ELF。运行前将 `SITE` 指向发布包的 `wwwroot`，将 `CLI` 指向 Native 可执行文件。

```sh
python3 -B -m unittest discover -s tests/browser/smp -p test_stop_baseline.py
python3 -B tests/browser/smp/stop_baseline.py "$SITE" --cli "$CLI" --out /tmp/stop-baseline.json
python3 -B tests/browser/smp/stop_baseline.py "$SITE" --cli "$CLI" --stop-trace --out /tmp/stop-trace.json
```

每个 guest CPU 固定一个线程。计算阶段结束后，CPU 0 每轮发布序号并对私有 memfd 执行一次 `lseek`，等所有同伴写入该轮进度后才开始下一轮。测试校验每个线程的计算结果、每次调用的返回值和最终偏移。

B28 上连续四次运行，两端的计算结果均一致。Browser 每次报告 66 次 `lseek`，其中准备和收尾各一次走单任务路径，另外 64 次由调度线程处理，直接处理和未服务调用均为零。Native 在此阶段仅校验 guest 行为。进度标记能证明同伴完成了对应轮次，无法确定它们在服务执行期间是否停下。全局汇合次数和等待时长需要独立的停机事件记录。

[Native 双核宿主等待测试](../Fiberish.Tests/Core/GuestStopBoundaryTests.cs)固定请求任务在 CPU 0，扣住异步 `ioctl` 的回复。只有 CPU 0 的另一个任务和 CPU 1 的任务都写入标记并退出，测试才放行回复。请求方随后只接收一次结果。另一个用例让排队请求的任务在驱动启动前退出，核对排队数从 1 降至 0、活跃数保持 1，驱动只调用一次。两项测试中 C# 服务泵都能继续运行，暂停服务泵时的进度和全局停机次数需要另行验证。

### 如何解读 B29 的停机记录

默认关闭记录。开启 `--stop-trace` 后，脚本为 Browser 设置 `stopTrace=1`，为 Native CLI 设置 `FIBERISH_TRACE_GUEST_STOPS=1`。两端都由 [Rust 记录器](../Fiberish.Kernel/src/resident/stop_trace.rs) 保存每轮首次观测到的原因，调度线程在本轮排空后输出一条 `[guest-stop]`。Browser 写入 worker 控制台，Native 写入标准错误。报告按宿主和 vCPU 数保存原始事件及汇总。

| 环境 | 开启追踪时的负载 | 能核对的证据 |
| --- | --- | --- |
| Browser | 沿用 `browser-lseek-control` | 通过服务统计核对 64 次并行 `lseek` 回到调度线程。检查存在多 lane 的服务事件，且排除正常结束后的记录数至少覆盖服务轮数 |
| Native | 在相同固定亲和性的线程上追加 `sysinfo` 阶段，使用单独编译的 ELF | Native worker 可以直接执行部分 `lseek`。追加阶段由 CPU 0 串行调用 64 次 `sysinfo`，每次核对返回值和内存统计，等其余线程发布该轮进度。报告单列 `native_exercise_sha256` 和 `service_exercise` |

脚本要求两端都出现至少一条有多个活跃 lane 的服务记录。Native 追加阶段开启时，整个运行至少要有 64 条排除正常结束后的终态记录。普通结束记录不能补足缺失的事件。这个下限能发现严重截断，无法检测所有丢失，也不能把 64 条记录逐一归到 64 次调用。

两端开启追踪时的工作量不同，不能直接比较停机总数或耗时。关闭追踪后，两端均运行原始对照负载，并检查日志中没有停机记录。

- `generation` 标识一次池提交。`reason` 依次编码为正常结束（1）、服务（2）、故障或重放（3）、等待（4）、紧急事件（5）、调度线程请求排空（6）和失败（7）。后续失败另记 `failed` 和 `failed_lane`，保留初始原因。
- `active` 是初始活跃 lane 集合。能定位发起 lane 时，`peers` 排除该 lane。只看到共享停止位时，`peers` 包含整个活跃集合，`lane` 与 `tid` 均为 -1。能定位 lane 但缺少可靠任务身份时，`tid` 仍为 -1。
- `remaining` 记录首次观测时尚未取回的作业票据，包含已完成但未领取的结果。`duration_ns` 从调度线程首次观察到原因计至排空。两者都无法说明某个同伴实际暂停了多久，也不能把某次停机归到特定系统调用。
- `[guest-stop]` 只覆盖一轮提交。判断定向失效是否完成，还需要核对目标集合和逐 lane 的确认代次。

### 区分任务等待、lane 等待和整池汇合

Rust 端可以调用 [`Pool::observe()`](../Fiberish.Kernel/src/resident/pool.rs) 按需读取[池快照](../Fiberish.Kernel/src/resident/pool/observation.rs)。读取保留全部完成票据，不改变准入状态。各 lane 依次采样，不能把所有位当作同一瞬间的状态。池重建后 `generation` 改变，恢复准入后 `epoch` 改变。两者都匹配也只能确认快照的来源。

| 要判断的状态 | 依据 |
| --- | --- |
| 单个任务等待异步结果 | 查看该任务的[异步操作](../Fiberish.Kernel/src/task/async_op.rs)和任务状态。任务等待时原 lane 可以执行其他任务 |
| worker 等待下一步 | `parked_mask` 表示已登记 `wait_for_step`，且采样时仍未满足唤醒条件。仅凭 Idle 或 Done 无法判断线程是否等待，观察结果也不代表宿主操作系统已将它移出 CPU |
| 单个 lane 等待恢复 | `yielded_mask` 表示当前步骤已让出并保留恢复票据。此时驱动线程也可能在 `parked_mask` 中 |
| 整池已汇合 | 用 `Pool::is_quiescent()` 或 `wait_quiescent()` 确认。池必须已关闭准入并进入 Quiescing，所有 lane 都处于 Idle 或 Done，且没有未完成作业或尚未领取的结果 |

`tracked_active_mask` 记录在途作业，`tracked_ready_mask` 记录已结束、尚未领取的结果。两者互斥。即使只有后者非零，恢复准入仍会失败。快照仅供诊断，释放资源时仍须遵循原有汇合协议。

[`resident::boundaries` 双线程回归](../Fiberish.Kernel/src/resident/boundaries.rs)把这些状态放进同一个 NativePool。lane 1 让出并保留恢复票据。lane 0 上的任务 A 挂起异步操作后，提交方在同一 lane 派发任务 B。B 确认 A 仍在等待且无法再次被领取。测试随后观察到 lane 0 的驱动已登记等待，核对 A 的结果只能取一次，再关闭池准入、恢复 lane 1。只有取回最后一份结果后才能重新开放准入，旧快照随即失效。该测试覆盖 Rust 任务与池的状态转换，任务选择由测试提交方完成，未运行 guest 指令或宿主驱动。

### B30 受控 Rust 任务集

[`DispatchSession`](../Fiberish.Kernel/src/exit/controlled.rs) 为 Rust worker 提供有界的 `run_ready` 调用。每次调用由当前线程为自己的 lane 反复领取任务，达到次数上限、没有合适任务或领取失败时返回实际执行次数。执行器只收到本次的只读票据。一次调用可以先让任务 A 等待，再在同一线程上运行任务 B，期间无需提交方取回结果或再次授权。

- [任务与线程组](../Fiberish.Kernel/src/exit.rs)按生命周期代次登记。[调度器](../Fiberish.Kernel/src/exit/dispatch.rs)在同一个会话锁内选择并移除[就绪票据](../Fiberish.Kernel/src/scheduler.rs)，同时取得[执行权](../Fiberish.Kernel/src/resident/execution.rs)。同一任务、lane 或引擎在会话内只能有一个执行者。先按 CPU 亲和性筛选，再按有效优先级从高到低、`order` 从小到大、同值先进先出的顺序选择。
- 时钟和执行回调都在会话锁外运行。执行期间持有该任务的 [MM 读取保护](../Fiberish.Kernel/src/mm_lifetime.rs)。回调返回后先释放保护，再归还执行权。`Requeue` 刷新等待起点并排到同等条件任务的队尾，`Park` 等待该任务句柄唤醒，`Exit` 移除当前代次。受控接口的 `wake` 只接受已经挂起的任务，异步回复先于挂起到达的交接协议属于 B33。
- 关闭正在执行的任务立即撤销后续准入，原 lane 和引擎在回调结束前仍由旧执行票据占用。复用 TID 后，旧回调不能让新任务重新入队或退出。关闭句柄本身不能代替等待执行结束。

[Native 验收测试](../Fiberish.Kernel/src/exit/dispatch/acceptance.rs)在 2 和 4 个真实工作线程上各执行一次场景。lane 0 在回调里等待，其余每个 lane 都必须在一次 `run_ready` 内先挂起一个任务、再结束另一个任务，返回次数均为 2 后才放行 lane 0。另有 8 个线程竞争同一任务的测试，覆盖两个允许执行的 lane。

[Browser 验收测试](../tests/browser/smp/dispatch_probe.rs)在共享 Wasm 内存上启动 2 或 4 个 pthread。最高编号的 lane 进入回调后才放行其他线程，直到每个线程都从一次 `run_ready` 返回并报告两次执行。提交方在此期间只等待线程结束。随后检查各线程和任务身份、执行代次、每项提交的唯一完成记录，以及挂起后只能唤醒一次、退出后不能唤醒。[运行脚本](../tests/browser/smp/run.py)要求每次启动 Chrome 都收到恰好一条完整的 `[b30]` 成功记录。

这些测试使用 Rust 回调和会话内的引擎编号。生产 guest 仍使用 B28 的托管选取、整轮借用和最终汇合。受控组持有独立的 Rust 内存生命周期对象，尚不能直接借用托管 SafeHandle 或替代真实引擎的页表失效确认。

```sh
cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --release --lib exit::
NetstackRustToolchain=1.99.1 python3 -B tests/browser/smp/run.py --root "$HOME/.podish/toolchain/browser-shared" --jobs 8 --repeat 2
```

### B31 受控执行的定向中断与空闲通知

在 [Rust 会话](../Fiberish.Kernel/src/exit/controlled.rs)内，发送方用 `request_interrupt(ticket, reason)` 指定一次正在执行的任务。[执行权记录](../Fiberish.Kernel/src/resident/execution.rs)校验会话、任务代次、lane、引擎和本次运行代次。每次成功请求返回独立序号，重复的中断原因会合并。执行回调在安全点用 `interrupts(ticket)` 查看原因，直到执行权归还。关闭任务或线程组会给仍在执行的成员加上 `Exit`。

`interrupt_retired(receipt)` 对外部会话返回 `None`。在原会话中，执行权仍有效时返回 `Some(false)`，回调结束、释放 MM 读取保护并归还执行权后才返回 `Some(true)`。请求可能在最后一次安全点检查后才到达，因此确认只证明该次执行结束。发送方若需要确认信号已处理、TLB 已同步或任务无法重新进入，仍需相应子系统的协议。

需要跟随任务迁移的抢占、调试和信号提示通过 `DispatchTask::request_interrupt(reason)` 登记。提示按任务代次合并。若在上一次安全点检查后到达，任务重新排队或挂起时仍保留提示，直到当前执行者领取或任务关闭。提示不会唤醒挂起的任务，等待条件满足后仍须显式调用 `wake`。

`interrupts(ticket)` 同时显示本次执行的中断和任务提示。`take_task_interrupts(ticket)` 只取走任务提示，同名的执行中断保留到执行权归还。[迁移回归](../Fiberish.Kernel/src/exit/dispatch/routing_tests.rs)覆盖任务从 lane 0 转到 lane 1 再回到 lane 0 的过程。即使任务、引擎和 lane 全部相同，旧票据也无法查看、取走或追加当前执行的中断。

[空闲通知](../Fiberish.Kernel/src/resident/doorbell.rs)按 lane 区分实例、上线代次和通知序号。等待方先取令牌，再检查是否有工作。发布方先发布工作，再递增通知序号。即使通知先于休眠到达，等待方也能发现序号已改变。Native worker 可限时等待，Browser 事件循环可用 `recheck` 检查。遇到 `RecheckBusy` 时应在后续事件循环重试。过期的上线代次不能唤醒或关闭重新上线的 lane。

在受控 Rust 会话中，[`arm_idle`](../Fiberish.Kernel/src/exit/dispatch/idle.rs) 持同一把会话锁检查执行权、就绪队列和空闲登记。已有可运行任务时，登记失败，worker 应重试选取任务。登记成功后，首次入队、唤醒已挂起任务和重新排队只通知亲和性允许且已登记的 lane。通知提示 worker 重新检查队列，不预留任务。worker 等待时不持会话锁，重试派发前须释放 `IdleWait`。最后一个持有会话的强引用释放时，仍在等待的 lane 收到离线通知。

[Chrome 测试](../tests/browser/smp/dispatch_probe.rs)中，lane 0 在第一次回调向最高编号的 lane 依次发送调试、抢占和调试请求，第二次回调检查目标仍在执行。目标在其他 lane 完成后读取合并的原因。线程结束后，测试检查执行已结束且旧票据不再接受请求。该测试沿用上面的 B30 命令。生产 guest 仍使用共享轮次停止字。

[空闲唤醒测试](../tests/browser/smp/idle_probe.rs)在同一条 Browser pthread 上经历三次事件循环回调。lane 1 先登记空闲并返回事件循环。任务入队后，第二次回调检查通知、释放登记、执行任务并将其挂起，再次登记空闲。第一次唤醒成功，紧随其后的重复唤醒被拒绝。第三次回调核对任务代次不变、执行票据已更新，随后让任务退出。整个过程中 lane 0 保持空闲且未收到通知。测试由 JS 消息触发回调，生产调度器自动投递唤醒消息仍待接入。

### B32a–c 按地址空间暂停任务派发

在受控 Rust 会话中，`DispatchGroup::pause_memory()` 在会话锁内校验线程组代次，按 [MemoryLifetime](../Fiberish.Kernel/src/mm_lifetime.rs) 实例暂停新派发。它向使用该实例的所有在途执行票据追加 `Invalidate`，包括已取得执行权但尚未进入内存保护区的任务，以及正在关闭的任务。调用方立即获得 [MemoryPause](../Fiberish.Kernel/src/exit/dispatch/mm_pause.rs)，无需等待其他 worker。

`target_mask()` 记录最初的目标 lane。`remaining_mask()` 逐一核对原始票据，回调退出、内存保护释放、执行权归还后，才从剩余集合移除对应的 lane。其他地址空间可立即复用该 lane。即使 `is_drained()` 已返回真，暂停仍然有效。同一地址空间的就绪任务可以排队，但无法被选中，也不会通知空闲 worker。释放暂停句柄后，调度器按就绪任务的亲和性通知已登记的空闲 lane。提前释放句柄会重新允许派发，已发出的中断仍保留到对应执行结束。

[多线程回归](../Fiberish.Kernel/src/exit/dispatch/mm_acceptance.rs)让地址空间 A 的两个任务分别占用 lane 0 和 1。暂停 A 后，先让 lane 0 的任务退出，再让地址空间 B 的任务在 lane 0 上运行并退出。此时剩余目标仍只有 lane 1。测试还覆盖暂停期间复用 TID、提前取消暂停以及释放时按亲和性通知。

[Browser 测试](../tests/browser/smp/dispatch_probe.rs)分别在 2 和 4 条 pthread 上运行。最高编号的 lane 持有地址空间 A 的执行权。lane 0 在执行 B 的第一个任务时暂停 A，并为 A 加入一个仅允许在 lane 0 上运行的高优先级任务。lane 0 随即执行 B 的第二个任务，此时 A 的原执行票据仍未归还。所有线程结束后，测试驱动确认高优先级任务仍无法派发，再释放暂停句柄，检查它只执行一次。原来的单地址空间用例同时检查目标没有收到 `Invalidate`。

这一步仅约束受控会话内的任务派发。生产 guest 的映射修改还需覆盖共享 backing 的其他地址空间，并确认 TLB 和代码缓存失效。仅凭 `is_drained()` 无法安全地改写页表或回收页面。

### B32d、B32f 多写者共享的 TLB 失效日志

[Rust 日志](../Fiberish.Kernel/src/tlb.rs)保存最近 1024 个页标记。写者在日志锁内按原顺序写入整批标记，保留重复项，写完才发布序号。每个读者单独保存日志身份和上次已处理的序号。写者也要从自己的读取游标追赶，直接跳到自己的发布位置会漏掉其他写者的更新。

序号未变时，`read_since` 无需加锁。落后恰好 1024 项时仍可读到完整范围。落后更多、跨过全量刷新、游标身份不符、序号超前或输出空间不足时，返回 `FlushAll` 并保持输出不变。读者在锁外处理完失效后才采用 `through` 游标。日志身份和序号耗尽时均拒绝回绕。

[独立并发测试](../Fiberish.Kernel/src/tlb/acceptance.rs)让 2 个和 4 个写者分两轮发布，按每批返回的序号重建完整顺序，逐项核对并发读取、中间快照和最后追赶的结果。可用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib tlb::` 复现。这组测试只验证日志，尚未覆盖引擎对数据页权限的实际刷新。

### B32e 数据 TLB 失效日志的生产接入

[MmuCore](../libfibercpu/src/mem/mmu.h) 通过 V1 函数表使用 Rust 日志。现有映射写入限制继续生效。日志只负责发布失效记录，页表写入准入、跨地址空间别名和旧页面回收仍需分别验证。

**链接与初始化。** [现有 Rust 归档](../Fiberish.Netstack/Cargo.toml)已提供带版本和大小的 C 函数表，`libfibercpu` 已提供安装入口。各宿主须在首次创建 `MmuCore` 前完成安装。创建失败、表缺失或版本不符时，禁止启动依赖该表的引擎。回调直接进入 Rust，回调代码的生命周期须覆盖所有核心。

- Native 动态库分别加载 `fibercpu` 和 `fiberish_netstack`。托管程序通过 [X86Native](../Fiberish.X86/Native/X86Native.Tlb.cs) 安装函数表，单核、i386 和 AArch64 共用同一入口。
- [NativeAOT](../Podish.Cli/Podish.Cli.csproj)、[Browser](../Podish.Browser/Podish.Browser.csproj) 和 [Browser SMP 探针](../tests/browser/smp/Probe.csproj) 已链接两个归档。每个进程或 Wasm 实例只保留一份 Rust 内核。
- [独立 CMake 程序](../libfibercpu/CMakeLists.txt) 在最终可执行文件链接同一份 Rust 实现，在创建引擎前安装函数表。

**所有权和读取顺序。** 每个 `MmuCore` 持有一个日志，最后一个核心引用释放时销毁。共享核心的各引擎分别保存日志身份和已应用的序号。换核心时先清本地 TLB，再建立新游标。i386 记录对齐页地址，[AArch64](../libfibercpu/src/mem/arm_mmu.cpp) 记录页号。切换表示时发布全量刷新。

1. A 在序号 5 完成同步，B 发布 6，随后 A 发布 7。A 必须从 5 读取并处理 6、7，处理完才把读取游标推进到 7。直接采用发布返回值会跳过 B 的失效。跨写者的相同页号也必须保留。
2. 单批写入连续发布。批次超过容量时发布一次全量刷新。读者落后超过容量、跨过全量刷新标记或身份不匹配时，清空本地 TLB 后才采用快照游标。读取快照的锁不得覆盖本地刷新。
3. [混合 ISA 兼容性检查](../libfibercpu/src/bindings.cpp) 只读取已提交的序号，不推进任何引擎游标。[缓存命中路径](../libfibercpu/src/mem/mmu_impl.h) 也会检查失效。序号未变时避免加锁、分配和复制页列表，实测 Native 与 Browser 的调用开销。

**切换验收。** 用两个共享核心的引擎预热数据 TLB，交错发布并撤销页面访问权限，检查旧映射无法再读写。分别覆盖恰好 1024 页、落后 1025 页、重新挂接核心和 ISA 切换。独立运行 i386、AArch64 和混合架构回归，再跑 Browser pthread 探针。现有 [TestArmShootdownOverflow](../tests/native/aarch64_smp_memory_test.cpp) 检查 JIT 代码块失效，数据页权限需要单独断言。

### B32g、B32h 在 Native 和 Browser 验证 TLB 函数表

[Rust 入口](../Fiberish.Kernel/src/tlb/abi.rs) `fk_tlb_api_v1` 只接受当前平台的 `sizeof(FkTlbApiV1)`。同一张只读表提供创建、销毁、查询游标、发布页列表、发布全量刷新和读取变更六个操作。[C 头文件](../libfibercpu/src/mem/tlb_api.h)与 Rust 分别校验字段偏移。表在 64 位 Native 上占 56 字节，在 wasm32 上占 32 字节。游标和读取结果在两端分别占 16 和 24 字节。

同一日志允许并发读写。调用方须在最后一次调用结束后销毁句柄，并确保输入可读、输出独占可写、页数组已初始化，各缓冲区与日志存储互不重叠。接口可以拒绝空指针、错位、越界长度和存储重叠，无法识别所有悬垂指针。读取直接写入调用方的页数组，只有 `Pages` 修改有效前缀。调用失败时保留原输出，禁止推进读取游标。

[两端共用的 C++ 测试](../tests/native/tlb_api_test.h)通过真实函数指针检查不同日志的相同序号、重复页、短缓冲区、容量边界和全量刷新后的追赶。macOS 可从仓库根目录运行以下命令。

```sh
cargo +1.99.1 build --locked --release --manifest-path Fiberish.Netstack/Cargo.toml --lib
c++ -std=c++23 -DNDEBUG -O2 -Ilibfibercpu/src tests/native/tlb_api_test.cpp \
    "$PWD/Fiberish.Netstack/target/release/libfiberish_netstack.dylib" \
    -o Fiberish.Netstack/target/release/tlb_api_test
Fiberish.Netstack/target/release/tlb_api_test
```

[Chrome 探针](../tests/browser/smp/run.py)每次启动须恰好输出一条 `[b32] tlb api v1 ok`。该标记只证明函数表可用。引擎对数据页权限的处理按 B32e 单独验证。

### B32i 安装函数表与管理日志句柄

[安装入口](../libfibercpu/src/mem/tlb_bridge.cpp) `X86_SetTlbApiV1` 先校验地址和 8 字节表头。版本和大小匹配后，调用方须提供完整、只读且已初始化的表。入口检查六个函数指针，在锁内复制一次并发布。首次安装和按字段相同的重复安装返回 1，替换或无效输入返回 0，已发布的表保持不变。宿主可通过 `X86_TlbApiInstalled` 查询安装状态。CPU 动态库无需直接链接 Rust 入口。

[RuntimeTlbLog](../libfibercpu/src/mem/tlb_bridge.h) 实例独占一个日志句柄，禁止复制或移动。构造时表缺失或创建失败的实例一直无效，后续安装不会补建句柄。调用方需先结束所有并发读写，再销毁实例。发布操作不推进本地读取游标。

### B32j 并发安装与日志生命周期验收

[独立进程测试](../tests/native/tlb_bridge_test.cpp)让两条线程同时尝试安装回调地址不同的表，要求恰有一方成功。随后清空调用方的表存储，验证安装副本仍能调用真实 Rust 日志。测试还检查不兼容的 8 字节短表头、缺少回调、重复安装和创建失败。创建失败时不得调用销毁函数，两个有效日志各销毁一次。最后一个日志销毁后也不能替换函数表。

每次复测都要启动新进程，以便从尚未安装的状态开始。macOS 上可沿用 B32g 的 Rust 动态库，从仓库根目录编译桥接源文件和测试。

```sh
c++ -std=c++23 -pthread -O2 -DNDEBUG -Ilibfibercpu/src \
    tests/native/tlb_bridge_test.cpp libfibercpu/src/mem/tlb_bridge.cpp \
    "$PWD/Fiberish.Netstack/target/release/libfiberish_netstack.dylib" \
    -o Fiberish.Netstack/target/release/tlb_bridge_test
Fiberish.Netstack/target/release/tlb_bridge_test
```

### B32k1、B32k2 在托管入口安装函数表

[创建入口](../Fiberish.X86/Native/X86Native.Tlb.cs)覆盖 `Create`、`CreateForRun`、`CreateWithOptions`、`Clone` 和 `MmuCreateEmpty`。首次调用其中任何一个方法时，CLR 先执行嵌套类型的静态构造函数。它按平台指针宽度计算表大小，向 Rust 获取函数表，要求安装和状态查询均返回 1。初始化失败会阻止创建，后续调用也无法绕过失败。仅创建运行上下文的 `CreateRun` 不会构造 MMU。

[独立 X86 测试项目](../Fiberish.X86.Tests/Fiberish.X86.Tests.csproj)调用现有 `BuildNetstackNative` 目标，将返回的动态库复制到测试输出目录，无需引用托管 Core 程序集。[入口测试](../Fiberish.X86.Tests/TlbBootstrapTests.cs)分别覆盖直接创建空 MMU、创建独立 CPU 和共享内存克隆。单独运行某一项可验证该入口在新进程中的首次安装。可用 `python3 scripts/gen_kernel_abi.py --check` 核对 X86 的 Rust 导入。

### B32k3、B32k4 独立测试和工具的启动顺序

[独立入口](../tests/native/tlb_bootstrap.h)调用 `fk_tlb_api_v1`，检查安装结果和状态。表缺失或不兼容时程序输出诊断并终止，Release 构建也执行这些检查。启用 JIT 的 AArch64 差分测试在创建引擎前安装函数表，纯解释器脚本可继续独立运行。

[CMake 配置](../libfibercpu/cmake/StandaloneKernel.cmake)只让创建引擎的独立可执行文件链接 Rust 库。在本机构建这些程序时，默认由共享的 Cargo 目标在构建目录下生成 Release 动态库。只构建 `fibercpu`、独立解码工具或无需创建引擎的测试时，不会触发该目标。可从仓库根目录验证默认路径。

```sh
cmake -S libfibercpu -B build/cpu-slice -G Ninja -DFIBERCPU_TEST_CPU_SLICE=ON
cmake --build build/cpu-slice --target fibercpu_cpu_slice_test
ctest --test-dir build/cpu-slice -R '^cpu_slice$' --output-on-failure
```

配置时可用 `-DFIBERCPU_NETSTACK_LIBRARY=/absolute/path/to/libfiberish_netstack.dylib` 指定已有的 macOS 动态库。交叉编译独立程序时须指定目标平台的库。独立 Emscripten 可执行文件需要具有匹配线程和共享内存配置的 `libfiberish_netstack.a`。Browser 的 `smp_probe` 是静态库，由 [Probe.csproj](../tests/browser/smp/Probe.csproj) 在最终链接时提供 Rust 归档。[探针入口](../tests/browser/smp/probe.cpp)在首个引擎测试前完成安装，每次运行 Chrome 应恰好出现一条 `[b32] tlb installed before engines`。

### B32l、B32m、B32n 核心生命周期和失效交付

创建引擎或空 MMU 时必须取得有效的 Rust 日志。共享地址空间的引擎共用日志，独立克隆获得新日志。分离前先为引擎准备替代核心，失败时保留旧核心、映射和引用。外部 MMU 句柄仍可在引擎销毁后持有原日志，直到最后一次释放。

[生命周期测试](../tests/native/tlb_core_lifetime_test.cpp)在独立进程中先验证未安装函数表时拒绝创建，再包装真实 Rust 回调，逐个拒绝克隆期间的日志创建请求。测试检查 i386 和 AArch64 高地址映射、失败后的重试、分离回滚和最后一个引用的释放。

两个架构共用读取逻辑。身份和序号均未变化时只查询游标。发现变化后读取快照，应用失效再推进游标。读取失败时清空本地 TLB 并保留原游标，兼容性查询失败时拒绝并行执行。若失效记录发布失败，进程会终止，防止其他引擎继续使用旧映射。日志发布成功也无法证明其他引擎已经完成刷新。

### B32o 验证共享地址空间的数据 TLB 失效

[双架构测试](../tests/native/tlb_shootdown_test.cpp)让两个引擎共享一个 MMU 核心。一个引擎修改高地址页面的权限、替换映射或解除映射，另一个执行真实的 i386 或 AArch64 读写指令，核对读值、宿主页内容和故障地址。重新挂接前，测试还在临时核心上用同一虚拟地址访问另一份数据，确保切回时能识别旧翻译。

测试通过函数表调用真实的 Rust 日志。在写入者同步后、发布前插入另一条失效记录，要求写入者随后按序读到两条记录。测试还直接向日志发布页面，验证落后 1024 页时逐页失效，落后 1025 页或跨过全量刷新标记时清空本地 TLB，随后能恢复逐页处理。这里用单线程控制事件顺序，并发修改页表和旧映射回收仍需单独验证。

### B32p 用独立进程复测 TLB

[原生 CTest](../libfibercpu/CMakeLists.txt) 在同时启用两个架构、两种 SMP 和两组测试时注册四项 TLB 测试。每项都拥有独立的函数表安装状态，单架构和 Emscripten 构建不注册这些目标。可从仓库根目录运行以下命令。

```sh
cmake -G Ninja -S libfibercpu -B build/tlb -DCMAKE_BUILD_TYPE=Release \
    -DFIBERCPU_GUEST_I386=ON -DFIBERCPU_GUEST_AARCH64=ON \
    -DFIBERCPU_I386_SMP=ON -DFIBERCPU_AARCH64_SMP=ON \
    -DFIBERCPU_TEST_I386_SMP=ON -DFIBERCPU_TEST_AARCH64=ON
cmake --build build/tlb --target fibercpu_tlb_api_test fibercpu_tlb_bridge_test \
    fibercpu_tlb_core_lifetime_test fibercpu_tlb_shootdown_test
ctest --test-dir build/tlb -R '^tlb_' --no-tests=error --output-on-failure
```

### B32q 旧页面的回收条件

同一个 [MemoryRuntimeContext](../Fiberish.Core/Memory/MemoryRuntimeContext.cs) 可以服务多个地址空间。回收旧页面时需要区分以下三种进度。

| 记录 | 生效范围 | 能证明什么 |
| --- | --- | --- |
| [Rust 执行保护](../Fiberish.Kernel/src/mm_lifetime.rs) | 每个运行时上下文的 `MemoryLifetime` | 登记回收时，Rust 记录下一个保护编号。所有更早的保护退出后，旧读者才不再阻止回收。稍后进入的读者不会延长这项等待 |
| [代码缓存确认](../Fiberish.Core/Memory/ProcessAddressSpaceSync.cs) | [VMAManager](../Fiberish.Core/Memory/VMAManager.cs) 的 `MappingOwnerId` | 取登记引擎已处理序号的最小值。没有引擎时取当前序号。新的失效发布可以提高同一地址空间中待回收项要求的序号 |
| [数据 TLB 游标](../Fiberish.Kernel/src/tlb.rs) | 每个 MMU 核心共享日志，每个引擎独立消费 | 发布序号表示记录已写入。引擎应用记录后推进自己的游标，其他引擎是否已刷新仍要单独判断 |

常规延迟回收由 Rust 同时检查旧读者和适用的代码缓存确认条件。[托管包装器](../Fiberish.Core/Memory/MemoryLifetime.cs)保留实际页面句柄，取回可释放的票据后在锁外释放。推进数据 TLB 游标不能满足代码缓存确认条件。

[Native](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs) 和 [Browser](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs) 的并行调度仍按轮保留参与上下文。即使某个任务已经完成，其他任务和所有者的后续处理也可能延长这轮保护。[受控派发](../Fiberish.Kernel/src/exit/dispatch.rs)只在任务回调期间持有本组的保护。`MemoryPause.is_drained()` 只说明捕获的执行票据均已退出。

缩小生产保护范围前，需要让 Rust 工作线程和页面回收使用同一份生命周期状态，覆盖候选任务、所有者的后续访问和失败清理。一个回收条目只记录一个地址空间。跨地址空间共享页面还需要核对全部映射和引用的存活期。

### B32r–t 由 Rust 判断页面回收时机

[托管包装器](../Fiberish.Core/Memory/MemoryLifetime.cs)直接向 Rust 查询活跃读者数量。立即释放必须通过 `fk_mm_lifetime_try_immediate`。延迟释放时，包装器先为页面保留非零票据。若编号已占用，就换一个编号重试，保留原票据和两份页面。

[`fk_mm_lifetime_retire_status`](../Fiberish.Kernel/src/mm_lifetime.rs)在同一把锁下登记票据并判断当时的回收条件。返回 0 表示拒绝，1 表示入队后仍需等待，2 表示可以尝试领取。收到 2 后仍要通过 `fk_mm_lifetime_try_take` 领取。若入队后又发布代码缓存失效，领取时会重新检查最新序号。原接口 `fk_mm_lifetime_retire` 仍按 0 或 1 返回是否成功入队。

[跨语言测试](../Fiberish.Tests/Memory/MemoryLifetimeInteropTests.cs)直接在同一个 Rust 生命周期对象上登记读者，验证托管侧能看到读者、拒绝提前销毁，同时另一上下文能回收自己的页面。直接退出的读者由调用方显式触发清理。测试还让更晚进入的读者继续执行，并强制票据编号回绕，核对每页只释放一次。

生产并行调度仍保留整轮保护。迁移到逐任务保护时，还要确保最后一个读者退出后由所有者触发清理。

### B33a 宿主请求的启动与完成

[Rust 服务队列](../Fiberish.Kernel/src/host_service.rs)的排队请求和已启动请求共享 16 个名额。调用方串行访问队列，按入队顺序调用 `start(max_active)` 领取请求，在锁外执行驱动操作。调用方允许多个请求同时在途时，后启动的请求可以先完成。每张票据只允许完成一次，过期票据和其他队列的票据无法释放当前名额。

排队中的请求可直接取消。关闭队列会丢弃未启动的请求，已启动的请求继续占用名额，直到收到完成通知。队列满时，非阻塞提交返回 `-EAGAIN`。受控 Rust 会话也可以按任务等待空余名额，详见 B33e、B33f。页读的字节额度由 B33i 的卷队列管理。

现有 `fk_host_service_next` 调用 `start(1)`，[C# 服务泵](../Fiberish.Core/Core/KernelScheduler.HostService.cs)仍按单请求运行。多请求测试覆盖 Rust 队列本身，可用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib host_service::tests` 复现。

### B33b 只挂起等待服务的任务

[受控 Rust 会话](../Fiberish.Kernel/src/exit/dispatch/service.rs)用 `submit_service` 把一次执行票据关联到任务代次和[异步操作](../Fiberish.Kernel/src/task/async_op.rs)。请求携带一个 `u64`，结果为 `i64`。每个任务最多保留一个请求或一份未领取的结果。队列满时撤销临时登记，调用方收到 `-EAGAIN` 后可以重试。服务端用 `start_service` 领取请求，在会话锁外处理，再用 `complete_service` 按票据回复。

- 回调返回时回复尚未到达，即使回调请求重新排队，也只挂起当前任务。其他任务可使用它释放的 lane。普通 `wake` 不能让任务越过未完成的请求。
- 回复先到时，当前执行者可以直接调用 `take_service_result` 领取结果。未领取的结果会让原本要挂起或重新排队的任务在归还执行权后入队一次。回复不能让同一任务并发执行。
- 回复到达已经挂起的任务时，只将该任务重新入队。两种入队路径都遵守 B32 的地址空间暂停和亲和性限制。暂停期间保留结果，解除暂停时再通知符合条件的空闲 lane。
- 任务退出时，排队请求被取消，未读结果被丢弃。已启动的请求继续占用名额，直到服务端交回票据。此时 `complete_service` 返回真只表示票据首次结算，迟到的回复不能唤醒复用相同 TID 的新任务。

本节验证 Rust 内部的标量请求。生产 ioctl、文件读取和异步缺页尚未切换到这条路径。

### B33c 等待回复时的 lane 复用、任务迁移与身份复用

[Native 服务隔离测试](../Fiberish.Kernel/src/exit/dispatch/service_acceptance.rs)分别使用 2 条和 4 条工作线程。驱动先启动 A 的请求并暂缓回复。lane 0 在同一条线程上执行 B，其他 lane 各自执行一个任务。测试在提交和取回结果的回调内部核对线程身份。各请求由不同的线程按启动顺序的逆序完成，重复回复和重复取结果都必须失败。

等 B 和其他 lane 的任务全部退出后，所有 lane 都可以登记空闲。最后交付 A 的回复时，只有 lane 0 收到通知，原线程恢复 A 并取走结果。测试逐个确认任务已经退出，再关闭线程组。可用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib exit::dispatch::service_acceptance::` 复现。

[Native 并发测试](../Fiberish.Kernel/src/exit/dispatch/service_races.rs)让 lane 0 的回调在提交请求后等待。另一线程提前回复，lane 1 先检查未收到通知，再解除空闲登记并尝试派发，确认此时无法执行该任务。lane 1 重新登记后，只有等原回调归还执行权才收到通知。迁移后的任务使用新执行票据领取一次结果，旧票据无法领取结果或提交请求。

另一用例关闭同时有排队请求和在途请求的线程组，再复用 TGID、TID 和引擎。新任务挂起后，旧请求的迟到回复只能结算原票据。新请求的回复才会唤醒符合亲和性限制的 lane。可用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib exit::dispatch::service_races::` 复现。

### B33d 在 Browser pthread 上扣住第一份回复

[服务测试](../tests/browser/smp/service_probe.rs)分别启动 2 条和 4 条 pthread。任务 A 先在 lane 0 提交请求并挂起。测试驱动取走这个请求，扣住回复，等每条线程都执行另一个固定到本 lane 的任务并提交请求后，才继续从服务队列取请求。回调核对线程、lane、任务和引擎身份，确保 lane 0 的两个任务在同一条 pthread 上执行。

测试驱动按启动顺序的逆序回复后续请求。每个任务只能领取自己的结果一次。等这些任务全部退出，测试驱动再次尝试派发 A，确认它仍在等待。交付第一份回复后，原来的 lane 0 线程恢复 A。所有线程结束后，测试检查各 lane 都没有遗留任务，已退出的任务无法再次唤醒或关闭。

沿用 B30 的 [Chrome 运行命令](../tests/browser/smp/run.py)。每次启动须恰好收到一条完整的 `[b33]` 记录。该测试覆盖 Rust 标量队列与任务派发，生产 C# 服务泵暂停时的 guest 进度仍需单独验证。

### B33e、B33f 队列满时只挂起申请名额的任务

[受控会话](../Fiberish.Kernel/src/exit/controlled.rs)的 `submit_service_or_wait` 在 16 个名额用尽时，立即返回最终服务票据。Rust 用同一个票据分配器为请求编号，按票据顺序[登记等待任务](../Fiberish.Kernel/src/exit/dispatch/service.rs)。每个任务最多登记一次，等待期间只保留任务身份、操作号、票据和标量参数。宿主无法提前启动或完成这份请求。票据空间耗尽时返回 `-EOVERFLOW`。

| 事件 | 名额与任务状态 |
| --- | --- |
| 取消等待、任务退出或回调异常退出 | 移除对应等待记录。它尚未占用名额，其他等待者保持原顺序 |
| 取消排队中的请求 | 释放一个名额，最早仍在等待的请求以原票据进入队尾 |
| 关闭已启动请求的任务 | 已启动的请求继续占用名额，直到收到首次有效回复 |
| 完成已启动的请求 | 在同一把会话锁内递补一个等待者。迟到的回复可以结算原票据，不能唤醒复用了 TID 的任务 |

递补时无需唤醒任务重试。收到回复后沿用 B33b 的交付规则，地址空间暂停期间保留结果。非阻塞提交与等待名额的请求共用容量，新提交的请求无法抢走刚递补的名额。

[Native 独立测试](../Fiberish.Kernel/src/exit/dispatch/credit_acceptance.rs)先启动 16 个请求，等第 17 个任务让出执行权后，再让同一条线程执行另一个任务。提前回复用例在 lane 0 仍持有执行权时，解除 lane 1 的空闲登记并尝试派发。只有 lane 0 归还执行权后，lane 1 才能用新票据领取一次结果。[退出回归](../Fiberish.Kernel/src/exit/dispatch/service/credit.rs)释放三个名额，核对仅存的两名等待者按顺序入队，异常退出和正常退出的请求均不会出现。

可用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib credit` 复现。此处的 16 个名额仅用于标量请求。

### B33g 在 Browser pthread 上耗尽服务名额

[Chrome 服务探针](../tests/browser/smp/service_probe.rs)保留 B33d 的场景，并在 2 条和 4 条 pthread 上分别增加一次满队列测试。先启动 15 份请求，再关闭它们的任务组。任务 A 在 lane 0 占用最后一个名额，测试驱动将 A 的回复留到最后。

每条线程在同一次执行中先确认非阻塞提交返回 `-EAGAIN`，再登记等待并取得票据。重复提交返回 `-EBUSY`。即使回调请求 `Requeue`，等待名额的任务仍应挂起。每条线程都要先执行完一个固定在本 lane 的独立任务，驱动才开始释放名额。

驱动核对等待中的请求无法启动或提前完成。每结算一份已退出任务组的请求，只能启动一份递补请求，票据和参数必须匹配。驱动按启动的逆序回复，逐条线程核对结果只能领取一次，最后结算剩余请求和 A。[运行脚本](../tests/browser/smp/run.py)要求每次 Chrome 启动各收到一条完整的 `[b33] browser rust service ok` 和 `[b33] browser rust service credit ok` 记录。

### B33h 文件读取的队列与交付边界

[Native 读取入口](../Fiberish.Core/VFS/NativeSilkPayloadReader.cs)直接向 [HostIoQueue](../Fiberish.Core/Core/HostIoQueue.cs) 提交。[Browser 的整页 pread](../Fiberish.Kernel/src/browser/pread.rs) 可经[文件表](../Fiberish.Kernel/src/fd/browser.rs)预留一个 ID 和 4096 字节。预留时没有可派发的请求。工作线程返回后，[卷的所有者](../Fiberish.Core/Core/HostIoQueue.Browser.cs)核对队列、打开的文件、inode 和映射版本，Rust 再核对 inode、偏移和长度。采用成功的请求沿用原有额度。两端目前都通过[托管等待登记](../Fiberish.Core/Core/BrowserSchedulerHostBridge.cs)恢复任务。

[每卷 IoQueue](../Fiberish.Kernel/src/io_queue.rs) 同时限制 16 个在途请求、32 个占用名额和 64 KiB 缓冲区。一个 4096 字节的读取完成后，在途数减一，名额和字节仍由未领取的回复占用。此时即使宿主空闲，16 份这样的回复也足以阻止下一页进入队列。读取与写入必须使用同一个卷队列，同一请求不得再占用标量服务队列的名额。

| 事件 | 队列必须保持的行为 |
| --- | --- |
| 同一 inode 上有较早的写入、截断或关闭 | 即使修改仍在排队，后续读取也要等它完成。其他 inode 可继续，同一 inode 的多个读取也可并发 |
| 等待已发出修改的任务退出 | 放弃等待，保留修改及其顺序约束，直到宿主确认完成 |
| 等待读取的任务退出 | 取消排队或在途读取，释放额度。宿主只操作私有缓冲区，迟到回复不能交给复用 TID 的任务 |
| 读取完成但未领取 | 保留数据和额度，直到领取或取消。只有释放足够额度才允许递补 |

生产切换时，同一卷上的所有操作须共用同一队列实例。宿主在锁外执行文件操作，跨异步边界不得保留 `fk_io_buffer` 的地址。

[页面发布](../Fiberish.Core/VFS/SilkFileSystemAdapter.cs)仍须在等待后重新检查文件存活、`MappingReadVersion` 和驻留页。等待期间发生截断或页面变脏时应重新规划读取。B32、B35 需覆盖映射和文件身份，B34 需衔接等待与取消。[调度器检查点](../Fiberish.Core/Core/KernelScheduler.Checkpoint.cs)检查执行状态和待处理事件，单凭运行队列无法证明卷内没有预留、未领取回复或未完成修改。B38 还需验证这些资源的结算或拒绝捕获路径。

### B33i 卷队列的页读额度

[卷队列](../Fiberish.Kernel/src/io_queue.rs)为每次有效的 4 KiB 对齐读取分配卷内 ID。名额或字节不足时，只保存请求描述，按 ID 排队。归还额度后，队列依次为能容纳的等待者分配缓冲区并追加到待派发队尾。取消还在等额度的请求不会释放额外名额。ID 用尽后拒绝新请求，已取得最后一个 ID 的等待者仍能递补。

递补只表示获得额度。同一 inode 上较早的修改仍会阻止读取启动，即使等待修改结果的任务已经退出，约束也要持续到宿主确认修改完成。[队列测试](../Fiberish.Kernel/src/io_queue/page_tests.rs)在同一队列混合原有 ABI 请求和页读，分别耗尽请求名额与字节，检查其他文件能继续读取，并验证未领取回复、取消和关闭对额度的影响。

### B33j 将回复交给发起读取的任务

每个受控 `DispatchSession` 目前拥有一个独立卷队列。[页读票据](../Fiberish.Kernel/src/exit/dispatch/service/page.rs)把卷内 ID 与进程内唯一的任务异步操作号绑定。标量请求和页读共用任务的一个等待位置，重复提交返回 `-EBUSY`。页读仅占用卷队列的额度。宿主通过 `start_page_read` 取得票据、inode 和偏移，在会话锁外准备数据，通过 `complete_page_read` 同步复制有效字节。未领取的页读结果仍占用整页额度。任务退出会取消在途读取，之后到达的回复会被拒绝。

任务在当前执行票据下调用 `take_page_read` 领取结果。输出过短时可以重试。短读只覆盖有效前缀，EOF 和错误保留全部输出。尚未收到回复时，任务即使请求重新排队也会先挂起。若回复提前到达且任务尚未领取就返回 `Park` 或 `Requeue`，调度器等本次执行结束后再将任务放回就绪队列。地址空间暂停期间，已就绪的任务仍需等暂停解除。

可用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib exit::dispatch::service::page` 复测。生产文件系统仍使用 B33h 所述的托管入口。

### B33k 用真实文件验证页读和线程复用

[原生验收](../Fiberish.Kernel/src/exit/dispatch/page_acceptance.rs)从临时文件读取已知内容，在回包后覆盖宿主缓冲区，再核对任务领取的字节。扣住首份回复期间，同一线程能运行另一个任务并先交付它的结果。复用同一 TGID、TID 和引擎后，旧回复在新请求等待期间和新结果发布后都应被拒绝。

其余用例检查 16 个页读请求占满字节额度后的递补顺序，以及地址空间暂停和提前回包时的唤醒时机。可用 `cargo +1.99.1 test --locked --manifest-path Fiberish.Kernel/Cargo.toml --lib exit::dispatch::page_acceptance` 复测。

### B33l 在 Browser pthread 上验证页读交付

[Browser 页读探针](../tests/browser/smp/page_probe.rs)用两个真实 pthread 运行受控会话。宿主启动 A 的请求并暂缓回复。原线程接着运行 B，宿主在 B 返回前交付 4 字节并覆盖源缓冲区，确认另一条线程此时还不能运行 B。原回调结束后，B 迁移到另一条线程，先用过小的缓冲区尝试领取，再重试并核对内容、未写入的尾部和重复领取行为。B 退出后，A 才收到完整的 4096 字节。

[Chrome 验收](../tests/browser/smp/run.py)要求每轮恰好出现一次完整的 `[b33] browser rust page ok` 记录。探针用内存数据模拟宿主回复，覆盖 Rust 卷队列与任务交接，未经过 OPFS 或 guest 系统调用。

### B34a 从 Binder 调用追踪到调度优先级

[托管 Binder](../Fiberish.Core/VFS/BinderDeviceInode.cs) 在 `ReadMessages` 成功交付同步消息并压入接收帧时调用 `DonatePriority`。发送方压入的等待帧不触发捐赠。嵌套回调也要经过接收帧这一步。例如 A 调用 B，B 回调 A，两个接收帧同时存活时就有 A → B 和 B → A 两条依赖。回复弹栈和线程退出按事务撤销依赖。单向事务没有这对同步帧。

[托管调度器](../Fiberish.Core/Core/KernelScheduler.Priority.cs) 按依赖对象保存等待者与持有者。撤销一条依赖会暂时把持有者的继承值清零。[刷新优先级](../Fiberish.Core/Core/KernelScheduler.Native.cs) 在下一次选择前用所有存活端点的基础优先级和 `fk_inherit` 重新计算。在这两步之间，[PI futex](../Fiberish.Core/Core/FutexManager.Native.cs) 直接读取有效优先级时，可能看不到其他仍有效的捐赠。Rust 需要让撤销和剩余依赖的生效对下一次查询或选择同时可见。

[当前的受控 Binder 接口](../Fiberish.Kernel/src/exit/controlled.rs) 允许调用方通过 `device()` 直接操作设备。仅在 `wait_call` 上挂接无法覆盖消息交付、回复、线程退出和关闭。后续接入需要按设备、调用和两端成员代次识别每条依赖，在调度器内校验任务及组代次。设备锁内不得取得调度器锁。解锁后发布时必须处理撤销先于登记到达的情况，防止迟到的登记恢复已经结束的依赖。带同步帧的快照恢复失败时也须清理相应依赖。

### B34b–c 让继承优先级参与 Rust 任务选择

[受控任务](../Fiberish.Kernel/src/exit/controlled.rs)可以调用 `donate_priority_to` 向同一调度会话中的另一个存活任务捐赠优先级。每次成功登记都返回一个独立的 `PriorityDonation`。释放它只撤销本次登记。任务进入关闭状态时立即移除所有相关依赖，已进入的回调可以继续执行到返回。复用相同 TID 的新任务有独立的代次，旧登记和迟到的撤销都无法改变新任务。

[优先级依赖图](../Fiberish.Kernel/src/exit/dispatch/priority.rs)只为参与捐赠的任务分配节点。关系发生变化时，调度器在会话锁内找出受影响的下游任务。对每个任务，先取其基础优先级与范围外捐赠者有效优先级的最大值，再从高到低沿依赖关系传播。每个受影响的任务只确定一次最终值，循环依赖也会结束。撤销最高优先级的捐赠后，其余捐赠立即生效。

[派发器](../Fiberish.Kernel/src/exit/dispatch.rs)选任务时使用缓存的有效优先级。[就绪队列](../Fiberish.Kernel/src/scheduler.rs)随后按该任务自身的等待时间计算老化加分。其他任务不会继承这份加分。`effective_rank` 返回老化前的值。登记和撤销都不会唤醒挂起任务、抢占运行中的回调或改变 CPU 亲和性。

[出队顺序验收](../Fiberish.Kernel/src/exit/dispatch/priority_acceptance.rs)让两个任务先后入队，再按相反顺序把两者提升到同一优先级，确认并列时仍按原有次序选择。另一组用例让优先级同时沿直连和间接路径传播。撤销直连后，接收方仍继承最高值。间接路径也断开后，它才恢复到基础值。老化用例在等待 99 和 100 个时间单位时各取一次任务，检查选择结果变化，而任务对外提供的有效优先级保持不变。

这一阶段由受控任务显式登记依赖。生产 guest 的 Binder、PI futex 和恢复路径仍由托管端登记。

### B34d 任务退出时撤销优先级捐赠

[生命周期与竞态验收](../Fiberish.Kernel/src/exit/dispatch/priority_races.rs)让一个工作线程停在任务回调内。另一个线程建立上游任务 → 运行中任务 → 下游任务的依赖，将下游优先级从 5 提升到 90。关闭中间任务后，测试在放行回调前检查下游优先级已经恢复到 5。两份捐赠登记此时都还在，随后释放它们也不会改变结果。

另一组用例让两个线程分别登记捐赠，再让释放较高优先级的登记与关闭对应捐赠者并发发生，检查接收方仍然继承另一位捐赠者的优先级。测试还覆盖回调异常退出、会话销毁、跨会话同号任务以及复用 TID 和任务组编号后才释放旧登记的情况。

### B34e 浏览器工作线程上的优先级继承

[浏览器探针](../tests/browser/smp/priority_probe.rs)固定调度时钟，排除等待时间加分。第一个 Rust 工作线程在 lane 0 上运行基础优先级分别为 60 和 10 的两个任务。第二个工作线程先把优先级为 120 和 20 的两个任务挂起，再建立 120 → 20 → 10 的捐赠关系，随后分两次撤销。挂起的两个任务全程没有被唤醒。

| lane 0 选择前的状态 | 低优先级任务的有效值 | 选中的任务 |
| --- | ---: | --- |
| 尚未捐赠 | 10 | 中优先级任务，重新入队 |
| 两条依赖均生效 | 120 | 低优先级任务，重新入队 |
| 撤销 120 → 20 | 20 | 中优先级任务，退出 |
| 撤销 20 → 10 | 10 | 低优先级任务，使用新一代运行票据退出 |

探针检查每次回调所在的工作线程、任务、引擎和 lane，创建线程只负责准备和收尾。[Chrome 验收](../tests/browser/smp/run.py)要求每次启动都恰好收到一条完整的 `[b34] browser rust priority ok` 记录。这项验证覆盖受控派发器中的显式捐赠，未经过 guest Binder 系统调用。

### B34f–h 同步 Binder 调用的优先级传递

[受控 Binder 接口](../Fiberish.Kernel/src/exit/controlled.rs)将同步调用分成发送和接收两步。两端都要提供当前运行票据和与之匹配的 Binder 线程成员。派发器检查会话、任务和组的身份与代次，设备检查连接和成员是否仍然存活。发送方通过 `send_call` 标记这一笔调用，接收方通过 `take_call_delivery` 取到事务时，调度器才会把调用方的有效优先级传给接收任务。排队、唤醒提示和发送完成都不会提升接收方。直接使用设备接口发送或接收、单向消息和回复也不会新增捐赠。

[交付逻辑](../Fiberish.Kernel/src/exit/dispatch/service/binder/priority.rs)先单独读取连接的所有者。需要同时持有两把锁时，先取得调度器锁，再取得设备锁。若需要捐赠却无法分配新的登记编号，接收返回 `-75`，队首消息、线程栈和补充 looper 的请求状态保持原样。回复失败时，接收帧与已有捐赠也会保留。成功回复或任一端的成员退出时，设备在锁内摘下该调用的登记，解锁后先撤销捐赠，再唤醒等待者。任务关闭会直接清理相关依赖。释放 `DispatchBinder` 时撤销它仍持有的捐赠，其他设备引用和已经登记的等待仍然有效。

[调用链验收](../Fiberish.Kernel/src/exit/dispatch/binder_priority_acceptance.rs)让优先级为 10 的服务端接收优先级为 200 的调用，在重新入队时先于优先级为 50 的任务执行。回复后，同一个竞争任务先出队。嵌套回调用例在服务端已经继承 200 后，再给它一份独立的 260 捐赠。原调用方取到回调时也升至 260，回复回调后降回 200。服务端回复外层调用后仍保留 260，只有独立捐赠也撤销后才恢复到 10。

[竞态验收](../Fiberish.Kernel/src/exit/dispatch/binder_priority_races.rs)让服务端回复与成员退出并发执行。调用方只能收到一次与原调用编号匹配的回复，或一次 `DeadReply`。两种情况下，服务端都从 90 降到独立捐赠提供的 70，撤销独立捐赠后才回到 10。另一组测试在唤醒和销毁回调里重新查询调度优先级与设备可读状态，验证回复引起的优先级回落在通知前已经生效。

### B34i 浏览器工作线程上的 Binder 优先级交接

[Binder 探针](../tests/browser/smp/binder_probe.rs)让优先级为 300 的调用方在 lane 0 发起同步调用并挂起。同一工作线程先运行独立任务，随后 lane 1 的服务端才开始接收。消息排队时和领取唤醒提示后，服务端的优先级都保持为 10。接收事务后，它继承调用方的 300，并唤醒同一 lane 上优先级为 150 的竞争任务。

服务端重新入队后先获得执行机会。它回复调用方，检查优先级已恢复到 10，然后再次入队。这次竞争任务先运行，服务端随后退出。直到这两项任务都结束，lane 0 才领取回复。这样可以验证撤销发生在服务端回复时，无需等调用方重新运行。

[Chrome 验收](../tests/browser/smp/run.py)逐次检查 `[b34] browser rust binder priority ok` 的完整记录，同时保留原有的 Binder 唤醒和独立捐赠检查。这里使用受控 Rust 接口和空消息体，生产 guest 的 Binder 系统调用仍由托管端处理。

### B34j 追踪 PI futex 的锁交接

[Rust futex 队列](../Fiberish.Kernel/src/futex.rs)按键保存等待票据、队列顺序与取消所需的前后链接。当前生产路径中的 [`NextPiOwner`](../Fiberish.Core/Core/FutexManager.Native.cs) 仍从托管端逐张读取票据，在存活的 PI 等待者中选择有效优先级最高者。它仅在优先级严格更高时替换候选者，所以同级按到达顺序交接。就绪队列的等待时间加分不参与这次选择。

[加锁与解锁](../Fiberish.Core/Syscalls/SyscallHandlers.Thread.cs)在托管端读取 guest 锁字，按 TID 找到持有者。阻塞前沿 `PiBlockedOn` 检查 PI 等待环，再登记等待并捐赠优先级。解锁时先选中继任者，写入锁字后再移除这位等待者，把剩余捐赠转给新持有者。[健壮锁清理](../Fiberish.Core/Core/FiberTask.cs)还要处理持有者死亡和 `OWNER_DIED` 标记。上述步骤依赖现有调度线程串行执行，拆到不同工作线程后，单独保护每次队列访问无法保证整次交接的一致性。

受控 Rust 路径需要让任务代次、等待票据和捐赠登记在同一调度会话内一起变更。检查死锁时只沿 PI 等待关系追踪，因为 Binder 嵌套回调允许形成双向捐赠。后续接入 guest 内存时，还要处理锁字并发改变、页面故障和映射失效。当前 `WAIT_REQUEUE_PI`、`CMP_REQUEUE_PI` 使用普通等待与重排路径，[检查点](../Fiberish.Core/Core/FiberTaskSimpleSyscallWait.cs)也不保存活跃 PI 等待，这些路径需要单独验收。

### B34k–o 受控 Rust 任务的 PI futex 交接

[受控会话](../Fiberish.Kernel/src/exit/controlled.rs)通过 `create_pi_futex` 创建一个 Rust 持有的 32 位锁字。每次加锁和解锁都需要当前运行票据。调度器用会话、TID 和任务代次确认持有者。锁字低 30 位保存 TID，另两位分别表示持有者死亡和仍有等待者。外部只能读取快照。这里还没有接入 guest 内存、健壮锁链表或 PI 重排。

[等待队列](../Fiberish.Kernel/src/futex.rs)复用 futex 为每个键维护的先进先出队列和移除操作。等待票据包含锁标识和阻塞任务的异步操作编号，等待期间占用与宿主服务、页读取和 Binder 相同的任务槽。调度器在登记时把等待者的优先级传给持有者。检查死锁只沿尚未完成的 PI 等待链前进，避免把 Binder 嵌套调用形成的双向捐赠误判成锁等待环。

[锁交接](../Fiberish.Kernel/src/exit/dispatch/service/pi.rs)按交接当时的有效优先级选择继任者，同级按入队顺序选择。就绪时间加分只参与工作线程选任务。[优先级图](../Fiberish.Kernel/src/exit/dispatch/priority.rs)移除继任者自己的等待登记，把其余等待者的登记转给新持有者，保留相同任务之间的其他独立捐赠。调度器更新锁字后发布结果。经交接获锁的任务须先领取结果，才能解开这把锁。

任务退出时，调度器先取消它尚未完成的锁等待，撤销它向其他任务提供的优先级捐赠，再为它持有的锁选择继任者。整组退出时，这一步先覆盖组内所有任务。这样，退出者给低优先级候选人的加分不会左右交接，存活任务提供的捐赠仍然有效。若两个任务互相捐赠，调度器会先从两端解除依赖，再清理孤立节点，最后只对仍有依赖的节点重新计算优先级。

[调度验收](../Fiberish.Kernel/src/exit/dispatch/pi_acceptance.rs)在等待者入队后改变捐赠，检查实际交接顺序。另一个用例在时刻 50 发布结果，时刻 149 由竞争任务先运行，时刻 150 由已等待满 100 个时间单位的继任者先运行。

[竞态验收](../Fiberish.Kernel/src/exit/dispatch/pi_races.rs)先让持有者取得锁，再让取消与解锁并发执行。取消成功时等待者只收到一次 `-4`，解锁先完成时等待者只取得一次所有权。另一项测试让新持有者在领取结果前退出，下一位等待者收到 `OwnerDied`，正常解锁后死亡标记清零。关闭整个任务组时，组内等待者退出竞争，只有存活的组外继任者所在的 lane 收到通知。

### B34p 浏览器双线程上的 PI futex 交接

[浏览器探针](../tests/browser/smp/pi_probe.rs)让 lane 0 上优先级为 10 的任务持锁。lane 1 上的两个任务依次等待，优先级分别为 120 和 70。它们都在等待时，lane 1 仍能运行并结束一个独立任务。持锁者继承 120，先于 lane 0 上优先级为 60 的任务运行。解锁后它立即回到 10，竞争任务先于它退出。

优先级为 120 的继任者领取结果后直接退出。另一位等待者收到一次 `OwnerDied`，解锁后锁字归零。[Chrome 验收](../tests/browser/smp/run.py)要求每次启动恰好出现一条完整的 `[b34] browser rust PI futex ok` 记录。

### B34q 追踪到期时间与空闲唤醒

生产路径的 [Rust 时间轮](../Fiberish.Kernel/src/timer.rs)以毫秒为单位，在推进目标超过某一刻度时弹出该刻度的编号。近端桶在头部插入，跨层迁移又会改变链表顺序，因此同刻定时器没有统一的先入先出或后入先出保证。取消标记仍保留编号，显式移除才会解除链接，包括已经从桶中摘下、等待逐个处理的链表。

[托管时间轮](../Fiberish.Core/Core/TimeWheel.cs)保存编号到回调的映射。每拿到一个到期编号，它就移除登记、清空定时器的时间轮引用、检查取消状态，再决定是否执行回调。Rust 锁只保护轮内状态。若允许不同工作线程推进和取消，还需要把登记、到期和取消与同一个任务操作一起结算，防止旧定时器唤醒复用同一 TID 的新任务。

[调度器](../Fiberish.Core/Core/KernelScheduler.cs)把经过的时间映射到时间轮刻度，在空闲时按最近到期时间计算等待时长。[工作线程的空闲通知](../Fiberish.Kernel/src/exit/dispatch/idle.rs)目前只负责已就绪的工作。所有工作线程都已休眠时，负责推进时间的一方需要在读取最近到期时间的同时登记通知。插入更早的定时器、取消或移除最后一个最早到期的等待，都可能改变原来的唤醒计划。[浏览器暂停和恢复](../Fiberish.Core/Core/KernelScheduler.BrowserSlices.cs)还要保持时钟基准与检查点一致。

### B34r 复用 Rust 时间轮管理任务到期时间

[任务定时器队列](../Fiberish.Kernel/src/timer.rs)在第一次登记时分配时间轮。所有定时器到期后仍可复用这块内存。时间轮保存到期时间和桶内链接，另一张表仅按异步操作编号保存任务信息。取消会立即解除链接，并移除相应的任务信息。

调度器以毫秒为单位，时间从 0 开始，只向前推进。对于未来的到期时间 `d`，队列向时间轮登记 `d - 1`。这样推进到 `d` 时就能收到到期事件，`i64::MAX` 也能正常到期。一次推进超过 65,536 毫秒时，队列扫描现存定时器，将未到期的条目重新挂入新刻度的桶，避免遍历整段空闲时间。两条路径都只对本次到期的记录排序，先按到期时间，再按操作编号，保证同刻任务按登记顺序发布。

登记时会更新已有的最早到期时间缓存。移除较晚的条目不会使缓存失效。移除最早的条目后，下次查询会重新计算最小值。测试覆盖跨层迁移、跳到最大刻度、空轮复用，并用有序表核对 2,000 步混合操作的结果。

### B34s 任务等待到期时释放工作线程

[调度会话](../Fiberish.Kernel/src/exit/controlled.rs)用 `arm_deadline` 为正在运行的任务登记绝对到期时间。它与宿主服务、页读取、Binder 和 PI futex 共用任务的异步操作槽。只要任务还在等待，回调返回后就会释放执行位置，同一工作线程可以运行其他任务。若回调尚未结束就收到结果，任务可以当场领取，也可以在本次执行结束后重新排队领取。

[到期与取消](../Fiberish.Kernel/src/exit/dispatch/service/deadline.rs)共用会话锁。只有显式调用 `advance_deadlines` 才会推进时间。登记时间早于或等于当前刻度时，任务直接收到 `Expired`。取消成功则收到 `Cancelled`，取消时的时间戳用于计算就绪任务的等待时长，不会推进时间轮。任务和异步操作都带有唯一标识，旧票据无法取消复用相同 TID 的新任务。

时钟驱动方通过 `arm_deadline_wait` 在一次加锁中取得最早到期时间并登记通知。最早时刻变化时，它可以重新登记并调整睡眠时间。只移除多个同刻任务中的一个不会改变最早时刻。时钟登记不占用调度位置。任务退出时，调度器只移除该任务的定时器。整个会话销毁时，它先将时钟通知置为离线，再整体释放时间轮，避免逐个移除定时器时发出多余的唤醒。时钟仍由调用方推进，尚未接入生产环境的 guest 时钟和浏览器检查点。

### B34t 截止时间与任务操作槽验收

[公开接口测试](../Fiberish.Kernel/src/exit/dispatch/deadline_acceptance.rs)给六个任务设置两组到期时间，一次推进到 16,384 毫秒。测试依次检查任务实际运行的顺序和每个任务取出的原始票据。另一个用例将到期时间设为 400 毫秒，在 500 毫秒才推进时间，分别在 599 和 600 毫秒选择任务，验证就绪等待时间从发布结果时开始计算。

测试还在定时器和其他异步操作之间双向检查互斥。无论任务还在等待，还是结果已发布但尚未领取，第二个请求都返回 `-16`。通过错误的接口领取结果不会消耗原来的票据。

### B34u 到期、取消与退出并发验收

[并发测试](../Fiberish.Kernel/src/exit/dispatch/deadline_races.rs)让两个工作线程同时尝试取消和推进时间。任务只能收到一份结果。另一组测试在任务仍执行回调时发布到期事件，先确认其他工作线程未收到通知，再撤掉空闲登记并实际尝试调度，检查同一个任务不会同时执行两次。暂停地址空间的用例也在解除暂停前尝试调度，恢复后只通知符合亲和性要求的工作线程。

若登记时钟通知与插入更早的定时器同时发生，登记方必须直接看到较早时刻，或者收到重新检查的通知。会话销毁时，即便时间轮中仍有尚未到期的任务，等待中的时钟驱动方也应收到 `Offline`。

### B34v 浏览器双线程定时唤醒

[浏览器探针](../tests/browser/smp/deadline_probe.rs)让一个工作线程先后挂起两个任务，分别等待到 90 和 30 毫秒。同一线程在等待期间执行第三个独立任务。另一个线程负责推进逻辑时钟。它先登记 90 毫秒的到期通知，收到更早的登记提示后改为等待 30 毫秒。

推进到 29 毫秒时，两条执行通道都保持空闲。推进到 30 毫秒时，第二个任务恢复并领取一次 `Expired`。取消剩余等待后，第一个任务恢复并领取一次 `Cancelled`。两次恢复都使用新的运行票据，无关通道始终没有收到通知。[Chrome 验收](../tests/browser/smp/run.py)要求每次运行恰好记录一次完整的探针结果。

### B34w 普通 futex 的等待、唤醒与超时归属

[现有 futex 表](../Fiberish.Kernel/src/futex.rs)按地址空间或后备对象标识、页和页内偏移区分等待队列。唤醒按队列顺序选择掩码有交集的等待者。即使没有选中任何等待者，唤醒也会改变桶的代次。[AArch64 快速路径](../Fiberish.Kernel/src/vcpu.rs)先记下代次，在锁外读取内存，登记前再检查代次，避免漏掉读取和登记之间发生的唤醒。该路径只直接处理不带超时的私有等待和对应的唤醒。

[托管系统调用](../Fiberish.Core/Syscalls/SyscallHandlers.Thread.cs)会在入队后再次读取用户内存。[等待登记](../Fiberish.Core/Core/FutexManager.Native.cs)维护等待者、键引用和 Rust 票据的对应关系，并在重排后更新键。[任务等待](../Fiberish.Core/Core/FiberTaskSimpleSyscallWait.cs)仍参与超时、中断和检查点处理。

受控调度器需要让一次带超时的等待共用一个任务操作编号、一个队列节点和一个定时器。唤醒、中断、超时或退出中的第一个处理者负责移除剩余登记。接入生产路径前，还要统一映射引用、内存访问故障、系统调用重启、时钟转换和检查点处理，同一笔等待只能交给一条路径。

### B34x 普通等待与 PI 等待复用 futex 队列

[WaitQueue](../Fiberish.Kernel/src/futex.rs) 让两类等待复用同一套入队、按操作编号移除和按地址查找的逻辑。两类队列各自保存等待者。普通唤醒按登记顺序选取掩码有交集的任务，跳过的任务保留原有位置。PI 交接仍按当前有效优先级选择继任者，同优先级时先登记者优先。

每次有效且请求数量大于零的普通唤醒都会更新队列代次，即使队列为空或没有匹配的掩码。这样，任务在锁外读取内存后仍能发现期间发生的唤醒。队列只为实际选中的任务收集结果，调用方传入很大的唤醒上限也不会按上限分配内存。

### B34y 普通私有 futex 等待与超时

[受控任务组](../Fiberish.Kernel/src/exit/controlled.rs) 用组代次和完整的四字节对齐地址定位私有 futex。登记等待时，调度器先检查当前执行票据、组成员和任务的异步操作槽，再记录队列代次并解锁。读取回调只执行一次。回调返回后，调度器重新检查任务和操作槽，随后检查读取结果。值不匹配时返回 `-11`。值匹配但队列代次变化时返回 `FutexWait::Retry`，调用方需要重新读取。两种情况都不会登记等待或定时器。

[等待队列](../Fiberish.Kernel/src/exit/dispatch/service/private_futex.rs)和[时间轮](../Fiberish.Kernel/src/exit/dispatch/service/deadline.rs)共用任务的异步操作编号。唤醒、中断、到期和退出在同一把会话锁下竞争。批量唤醒先移除选中任务的定时器，再逐个发布结果。中断按票据取消等待并返回 `-4`。到期则先从 futex 队列移除等待者，再发布 `-110`。任务退出时会清理未完成的登记。只有 `advance_deadlines` 推进时间，唤醒和中断传入的时刻只用于就绪排序。

这里的地址由受控任务组区分，读取回调由调用方提供。生产 guest 系统调用、共享映射、跨地址重排和检查点恢复仍需接入。

### B34z 区分 futex 唤醒顺序与任务执行顺序

[顺序测试](../Fiberish.Kernel/src/exit/dispatch/private_futex_acceptance.rs)先让四个任务按优先级从低到高依次等待。第一次按掩码唤醒第二个任务。第二次限额为两个，队列选中第一和第三个任务，调度器让优先级较高的第三个任务先运行。第四个任务优先级最高，仍需等到下一次匹配的唤醒。

两个带超时的 futex 等待和一个普通定时器交替登记在同一时刻。一次推进交付三个结果，按登记顺序分别为 `-110`、`Expired`、`-110`。另一组测试一次唤醒三个等待者，其中两个原定在 500 和 600 毫秒超时。推进到 600 毫秒时没有再次交付，保留的普通定时器在 800 毫秒到期。

### B34za 等待登记、唤醒和退出竞争

[并发测试](../Fiberish.Kernel/src/exit/dispatch/private_futex_races.rs)把读取回调停在已取得旧值的位置。另一线程改变原子值并唤醒空队列。回调返回后第一次登记得到 `Retry`，没有留下定时器。再次读取发现值已改变，返回 `-11`。如果另一个操作在读取期间占用了任务的异步槽，外层登记返回 `-16`，内层操作仍能正常完成。

测试还让唤醒、中断、到期两两竞争，检查只有一个结果可领取。回调尚未结束时，即使已发布结果，另一工作线程也无法并行执行同一任务。地址空间暂停期间的唤醒会等到暂停解除，再通知符合亲和性的执行通道。其他用例覆盖任务组关闭、编号复用、异常退出和跨会话票据隔离。

### B34zb 浏览器双线程验证普通 futex

[浏览器探针](../tests/browser/smp/private_futex_probe.rs)用两个工作线程固定一次容易漏掉的唤醒。第一个线程读取匹配的值，第二个线程在等待登记前唤醒同一地址，命中零个等待者。第一个线程收到 `Retry`，重新登记带超时的等待，然后在同一执行通道运行独立任务。

第二个线程先用不匹配的掩码唤醒，确认原定的 90 毫秒期限仍在，再用匹配的掩码唤醒一次。任务领取成功结果后又在原地址等待到 30 毫秒。第二个线程把时钟推进到 29、30、90 毫秒，分别交付零、一、零个到期结果。两次恢复都先验证旧的运行票据无法取走结果。[Chrome 验收](../tests/browser/smp/run.py)要求每轮恰好出现一次完整的探针记录。

### B34zc 地址重排时的票据、定时器和比较

[现有重排路径](../Fiberish.Kernel/src/futex.rs)先唤醒源队列头部的等待者，再把后续等待者移到目标队列尾部。移动保留原掩码和票据。[托管登记表](../Fiberish.Core/Core/FutexManager.Native.cs)在通知前更新等待者的地址键，确保回调可以在新地址取消等待。

受控调度器要支持多次重排，必须把等待的身份和当前排队地址分开。[全局操作编号](../Fiberish.Kernel/src/task/async_op.rs)在登记时分配一次，直到任务领取结果或退出都不变。队列节点已经按这个编号索引并记录当前地址。中断、到期和退出可以先查节点，再从当前队列移除它。移动本身无需改写定时器或生成新的就绪票据。

[托管比较与重排](../Fiberish.Core/Syscalls/SyscallHandlers.Thread.cs)依赖 guest CPU 在比较和队列操作期间保持静止。独立工作线程运行时，单靠唤醒代次无法察觉普通内存写入，也无法察觉比较期间新登记的等待者。受控接口可以在会话锁内直接读取调用方提供的 Rust 原子值。生产路径还需保证地址映射、读取权限和原子访问的有效期。涉及第二个字的原子读改写、PI 所有权转移和共享映射的操作需要单独处理。

### B34zd 重排前检查容量，移动后保留原票据

[普通 futex 队列](../Fiberish.Kernel/src/futex.rs)先从源队列长度中扣除本次实际能唤醒的数量，再计算还可以移动多少项。目标队列容不下这些项时，整个请求失败，源队列、等待结果和队列代次都保持不变。若唤醒后已无剩余项，即使目标队列已满也能完成唤醒。源地址和目标地址相同的请求只执行唤醒。

普通队列和现有的双桶操作共用移动逻辑。每个被移动的节点按原顺序追加到目标队尾，保留操作编号、掩码和 `owner_only` 标记。只有实际唤醒的任务需要收集交付结果。按操作编号移除等待者时，队列先从节点中取得当前地址，因此多次移动后仍能用原票据找到它。

### B34ze 在同一会话内比较和重排

[任务组接口](../Fiberish.Kernel/src/exit/controlled.rs)提供 `requeue_private_futex`。调用方可传入源地址对应的稳定 `AtomicU32` 和期望值。[协调器](../Fiberish.Kernel/src/exit/dispatch/service/private_futex.rs)先验证任务组代次、地址和数量，再持锁读取一次原子值。即使源队列为空或请求数量为零，比较失败也返回 `-11`。省略比较时直接执行重排，成功时返回唤醒和移动的总数。

等待票据只保存全局异步操作编号。唤醒的任务共用批量取消定时器和发布结果的流程，移动的任务保留各自的等待和截止时间。正数唤醒请求或跨地址的正数移动请求会使并发读取旧值的等待者重试，即使没有选中任何任务。失败的请求和同地址的纯移动不会改变代次。生产 guest 内存映射和系统调用仍需单独接入。

### B34zf 验证重排顺序和原始超时

[顺序测试](../Fiberish.Kernel/src/exit/dispatch/private_requeue_acceptance.rs)让四个任务在源地址等待，另两个任务在目标地址等待。一次重排唤醒第一个任务，移动中间两个，最后一个继续留在源地址。随后按掩码逐次唤醒，检查目标队列中原有的匹配项排在移入项之前。另一组用例把移动限额设为 `i32::MAX`，确认只有一个等待者可移动时请求仍然成功。

测试还跟踪同一会话中的普通定时器和带超时的 futex。移动等待者不会推进时钟，最早到期时刻未变时也不会通知时钟线程。连续移动两次后，原票据仍可中断等待。另一项等待在原定的 800 毫秒到期，推进到 799 毫秒时任务仍未就绪，超时后在目标地址唤醒的数量为零。

### B34zg 重排与唤醒、中断和退出竞争

[并发测试](../Fiberish.Kernel/src/exit/dispatch/private_requeue_races.rs)让两个线程同时把等待者移向对方的队列。两边起初各有一个等待者，先执行的一方移动一个，后执行的一方移动两个。测试用相同优先级和排序值检查最终唤醒顺序，并要求另一地址没有遗留等待者。

另一些用例让移动与源地址唤醒、中断或到期竞争。源地址唤醒和移动只能有一个选中等待者。按票据中断和按原时刻到期则都能找到已移动的等待者，各自的测试只允许交付一次。测试还覆盖执行回调尚未返回时的移动、跨通道恢复，以及多次移动后任务和任务组退出时的清理。

### B34zh 浏览器双线程验证重排后的唤醒和到期

[浏览器探针](../tests/browser/smp/private_futex_probe.rs)使用低 32 位相同、相差 4 GiB 的两个逻辑地址。第一个工作线程登记 90 毫秒到期的等待，随后执行同一通道的独立任务。第二个工作线程先用错误的期望值比较，确认目标队列为空，再用匹配值移动等待者。源地址和目标地址上不匹配的掩码都无法唤醒它。目标地址上匹配的唤醒只成功一次，任务凭原票据领取结果。

第二次等待经无条件重排后仍在 30 毫秒到期。两个地址都无法再次唤醒该任务，原票据也无法中断已经到期的等待。推进到 90 毫秒没有多余的到期事件。[运行脚本](../tests/browser/smp/run.py)要求原有等待验证和新增重排验证的成功标记各出现一次。

### B34zi 追踪原子更新和双地址唤醒

[guest 系统调用](../Fiberish.Core/Syscalls/SyscallHandlers.Thread.cs)处理 `FUTEX_WAKE_OP` 时，先读取第二个地址的值，调用 [Rust 解码器](../Fiberish.Kernel/src/futex.rs)计算新值并判断旧值是否满足条件，再写回并选择两组等待者。这个顺序依赖其他 guest CPU 在读写和选择期间保持静止。[并行执行入口](../Fiberish.Kernel/src/vcpu.rs)目前只直接处理普通私有等待和唤醒及其位掩码变体。

允许其他工作线程并发写入后，需要从同一次原子读改写中取得旧值，用它做有符号比较。先从源地址选择等待者，条件成立时再从目标地址选择。如果两者相同，第二次只处理剩余的等待者。两次选择共用一批定时器清理和结果交付。即使唤醒数量为零，原子更新也可能改变等待条件，并发读取旧值的任务需要重新检查。

受控测试可直接借用 Rust 原子变量。生产接入还要保证映射在操作期间有效、所有别名使用一致的原子访问方式，并把缺页、权限错误和任务恢复交给同一个执行路径。

### B34 生产任务和执行权的生命周期

[生产任务](../Fiberish.Core/Core/NativeTask.cs)、[内存生命周期](../Fiberish.Core/Memory/MemoryLifetime.cs)和[退出协调器](../Fiberish.Core/Core/NativeExitCoordinator.cs)各有一个托管 `SafeHandle`。调度器已向生产协调器登记任务和任务组的代次。[受控会话](../Fiberish.Kernel/src/exit/controlled.rs)自行创建协调器和内存对象。把同一 TID 再登记到受控会话会产生两份执行状态。接入时应沿用生产协调器中的任务代次，把同一个 Rust 任务和内存生命周期对象交给 [`bind_ready`](../Fiberish.Kernel/src/exit/dispatch.rs)。

[Native 派发](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs)准备请求并持有内存访问保护。[Rust CPU 池](../Fiberish.Kernel/src/resident/cpu.rs)借用任务指针直到本轮最后一次 `Advance` 返回。请求里的 CPU 状态、停止字、可变轮次记录和输出缓冲区各有独立的借用期限。让 Rust 持有任务引用只能延长该任务对象的存活时间。

[浏览器派发](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs)还借用 futex 表和文件描述符表。[Rust 工作线程](../Fiberish.Kernel/src/resident/browser.rs)执行切片后，[浏览器入口](../libfibercpu/src/browser_smp.cpp)仍要求创建线程推进轮次。要取消这个依赖，需把引擎及其资源绑定到单次执行权，由 Rust 在工作线程结束执行时核对代次、归还资源并交付结果。

[现有 guest 测试](../Fiberish.Tests/Core/GuestStopBoundaryTests.cs)扣住一次设备回复，验证同一通道及另一通道的任务都能前进。完整切换还需在停止托管服务消费、禁止调度线程调用 `Advance` 的条件下，让真实 guest 线程完成任务切换和私有 futex 往返。

### B34 生产句柄持有的 Rust 引用

[任务](../Fiberish.Kernel/src/task.rs)、[内存生命周期](../Fiberish.Kernel/src/mm_lifetime.rs)和[退出协调器](../Fiberish.Kernel/src/exit.rs)的构造函数各交给调用方一个 `Arc` 强引用。托管句柄保存的仍是对象地址，释放函数只交还这一个引用。要在句柄释放后继续使用原对象，Rust 必须在其仍有效时取得独立的强引用。普通借用、栈对象和引擎指针不具备这种所有权。

[所有权测试](../Fiberish.Kernel/src/exit/ffi_ownership.rs)用三个生产构造函数创建对象，在原协调器上登记任务，再将同一任务和内存对象交给 Rust 派发。工作线程停在执行回调期间，控制线程释放三个外部句柄。此时内存访问保护仍有效，关闭内存失败。执行结束后，任务代次失效，内存可以关闭，最后的引用释放后弱引用也无法再取得对象。

这项改动保留现有 C ABI。托管层仍负责生产任务选择和轮次推进，Rust 持有的对象引用不延长 CPU 状态、表项或宿主缓冲区的借用期限。

### B34zj 共用编码检查和双地址唤醒顺序

[原子操作解码器](../Fiberish.Kernel/src/futex.rs)供现有 `fk_futex_wake_op` 和 Rust 原子操作共用。它对两个 12 位操作数做符号扩展，拒绝无效操作、比较和超出 0 到 31 的移位量。受控路径通过一次原子交换、加法或位运算取得旧值，按有符号整数比较。测试用独立的预期值核对两个入口，覆盖负数、加法回绕和移位边界。

普通唤醒在数量为零时不改变等待代次。双地址唤醒发生在原子更新之后，即使两个数量都为零，也要使并发读取旧值的任务重新检查。队列只递增一次代次，再依次收集两个地址实际选中的等待者。两个地址相同时，后一次选择从前一次留下的队首继续。

### B34zk 在同一次调度操作中更新字值并唤醒任务

[任务组接口](../Fiberish.Kernel/src/exit/controlled.rs)的 `wake_op_private_futex` 接收两个逻辑地址、各自的唤醒上限，以及调用方提供的目标原子变量和操作编码。地址、数量、编码或任务组代次无效时返回 `-22`，原子变量和队列保持原样。[协调器](../Fiberish.Kernel/src/exit/dispatch/service/private_futex.rs)在会话锁内先执行原子更新，即使任务组还没有派发过任务也会更新。

源队列始终按第一项上限选择。旧值满足比较条件时，目标队列才按第二项上限选择。两组任务一并清理定时器，再按选择顺序交付成功结果。返回值是实际唤醒数。调用时刻只用于就绪排序，超时仍由显式推进时间轮触发。这一入口使用受控原子变量，尚未处理 guest 地址映射。

### B34zl 验证双地址唤醒顺序和超时归属

[顺序测试](../Fiberish.Kernel/src/exit/dispatch/private_wake_op_acceptance.rs)给等待者相同的优先级和排序值，按实际派发次序核对任务编号和原始等待票据。两个队列分别有三个和两个等待者时，第一轮从源队列取两个，再从目标队列取一个。第二轮以最大计数取走两个队列各自剩下的一个。同一地址连续选择时，三个等待者也各自只收到一次结果。

测试还检查连续两次重排后的唤醒、比较失败时保留的定时器，以及任务组编号复用后的隔离。在等待者读取期间，即使两个唤醒上限都为零且字值未变，一次有效的原子更新也会让等待者重试。无效请求不会干扰登记。

### B34zm 原子更新与外部写入竞争

[并发测试](../Fiberish.Kernel/src/exit/dispatch/private_wake_op_races.rs)让目标字从 `u32::MAX` 开始，一个线程加一并按旧值是否为零决定第二次唤醒，另一个线程直接对同一个原子变量加一或交换为零。如果外部操作先执行，它读到最大值，两个等待者都会被唤醒。若唤醒操作先执行，外部操作读到零，只有源地址上的等待者被唤醒，目标地址上的等待者仍保留原定时器。

另一组测试让两次加一竞争，初值为零。只有一次能读到零，因此两个源等待者和一个重排到目标队列的等待者各获得一次结果。其余用例让更新与读取、超时、中断和任务组关闭交错，检查过期票据无法影响复用同一编号的任务。

### B34zn 在 Chrome 的两个 pthread 上验证原子唤醒

[浏览器探针](../tests/browser/smp/private_futex_probe.rs)在第一个工作线程上分别挂起两个任务，截止时刻为 120 和 130 毫秒。第二个工作线程对目标字连续执行两次加一，比较条件都是旧值等于零。第一次只允许唤醒目标队列，旧值为 `-1`，因此无人被唤醒，最早截止时刻仍为 120。第二次允许两个队列各唤醒一个任务，旧值为零，两个任务均被唤醒，目标字变为 1。

第一个工作线程用原始等待票据各领取一次成功结果。第二个工作线程检查两个队列都已清空，推进到 130 毫秒也没有额外超时。[测试驱动](../tests/browser/smp/run.py)要求每轮恰好出现一次成功标记。

### 生产任务的身份与地址空间

[任务构造函数](../Fiberish.Core/Core/FiberTask.cs)在登记前创建一次 `NativeTask`。[调度器](../Fiberish.Core/Core/KernelScheduler.cs)以任务编号和生命周期代次记录该实例。构造回滚会撤销登记，任务退出和进程组关闭也会移除相应的登记。恢复和克隆创建新的任务实例，复用编号时仍需新代次。

任务存活期间，[execve](../Fiberish.Core/Core/Process.cs)会换入新的 `VMAManager`，同时沿用原来的 `MemoryRuntimeContext`。[fork](../Fiberish.Core/Memory/VMAManager.cs)创建的地址空间也可共享这个上下文。因此登记时只能固定任务对象。每次执行仍要检查当前地址空间，并在实际访问期间持有内存保护。[原生执行请求](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs)携带当前 `AddressSpaceIdentity`，映射失效确认则使用 `MappingOwnerId`。

### 登记时由 Rust 保留真实任务

[生产登记入口](../Fiberish.Core/Core/NativeExitCoordinator.cs)把 `NativeTask` 作为 SafeHandle 传给 [Rust 退出协调器](../Fiberish.Kernel/src/exit.rs)。一次调用完成身份检查、领取代次和保留任务引用。登记前校验线程编号、创建时的 PID 和当前 TGID。在协调器锁内确认任务组代次、编号空闲和代次余量后，才尝试独占该任务实例。两个协调器竞争同一个任务时，只有成功的一方保留引用。

登记成功后，任务槽独立持有一个 `Arc<Task>`。关闭任务、关闭任务组、终止执行或销毁协调器时释放该引用。关闭后同一实例不能再次登记，复用线程编号需要新实例和新代次。对于已持有任务引用的槽，[派发绑定](../Fiberish.Kernel/src/exit/dispatch.rs)还会核对对象地址，拒绝编号相同的其他实例。

[托管测试](../Fiberish.Tests/Core/SignalLifecycleTests.cs)覆盖身份不符后重试、跨协调器重复登记、原句柄释放和编号复用。此时生产任务的就绪选择和轮次推进仍由托管调度器负责。

### 验证任务引用的释放时机

[原生所有权测试](../Fiberish.Kernel/src/exit/ffi_ownership.rs)让两个独立协调器同时尝试登记同一个任务，要求恰好一方成功。失败方不能占用编号，成功方关闭登记后，两边都不能重新登记这个实例。另一个测试用相同的线程编号和进程信息构造新任务，确认它不能替换已登记的实例。

工作线程进入执行回调后，控制线程释放原始句柄和自己的强引用。此时任务槽、派发项和执行中的回调各持有一份任务引用。回调退出后，测试检查任务登记和内存保护均已撤销，最后一份测试引用释放后弱引用也无法再升级。

### 普通就绪领取与批量候选的区别

[普通领取入口](../Fiberish.Core/Core/FiberTask.Scheduling.cs)在任务出队后运行。这时 `ready_slot` 已经为空，任务状态仍须为 `Ready`。该入口供单任务、AArch64、i386 和混合轮次的普通派发共用。

[Native 候选](../Fiberish.Core/Core/KernelScheduler.ReadyLeases.cs)在运行过程中保留队列位置，[Rust 执行池](../Fiberish.Kernel/src/resident/cpu.rs)直接领取候选状态，本地 futex 恢复另从 `Waiting` 开始。[Browser 候选](../Fiberish.Core/Core/KernelScheduler.BrowserLeases.cs)在轮次结束后才移除已执行的队列位置。这些路径需要在各自的执行前校验候选身份。对仍在队列中的候选直接要求位置为空会拒绝合法执行。

### 在 Rust 中核对已出队任务的执行资格

[普通领取调用](../Fiberish.Core/Core/FiberTask.Scheduling.cs)经[生产调度器](../Fiberish.Core/Core/KernelScheduler.cs)向 [Rust 退出协调器](../Fiberish.Kernel/src/exit.rs)传递任务代次和 `NativeTask` 句柄。协调器读取任务固有的线程编号，锁定会话，核对代次、所在任务组的成员关系和登记时保留的对象地址。在同一临界区内，只有队列位置已清空且状态仍为 `Ready` 的任务可以原子切换到 `Running`。成功后，托管层才记录实时调度位置。

[原生测试](../Fiberish.Kernel/src/exit/claim_ready.rs)覆盖重复领取、关闭竞争和编号复用。若关闭先完成，旧任务即使处于 `Ready` 也无法领取。若领取先完成，后续关闭撤销登记，已获得执行权的任务按现有流程收尾。[托管测试](../Fiberish.Tests/Core/KernelSchedulerTests.cs)还构造两套编号和代次相同的调度器，验证交换任务句柄时两边均拒绝领取且状态不变。

### 校验仍在就绪队列中的批量候选

[Native](../Fiberish.Core/Core/KernelScheduler.ReadyLeases.cs) 和 [Browser](../Fiberish.Core/Core/KernelScheduler.BrowserLeases.cs) 提交同一种 [48 字节候选记录](../Fiberish.Core/Core/KernelScheduler.LeaseRoute.cs)。其中 `slot` 是本轮计划的下标，`ready_slot` 是任务在就绪队列中的槽位。调度器在整轮中保持队列成员和槽位稳定，并持有任务及 CPU 的引用。槽位可以在轮次之间复用，单凭下标无法区分同一任务的两次入队。

[Rust 租约表](../Fiberish.Kernel/src/leases.rs) 在开始时通过[退出协调器](../Fiberish.Kernel/src/exit.rs)核对每个任务的代次、组成员关系、实例地址、队列槽位和就绪状态。全部通过才打开新一代计划。每个候选持有一份来自登记槽的任务强引用。任务或组关闭、协调器销毁时，登记槽撤销[任务实例的资格](../Fiberish.Kernel/src/task.rs)。旧引用可以让对象存活，无法让已关闭的实例再次获得执行资格。

选择时，[Native 执行池](../Fiberish.Kernel/src/resident/cpu.rs)核对请求里的任务和 CPU 地址，[Browser 协调器](../Fiberish.Kernel/src/resident/browser.rs)核对候选的线程编号和 CPU 地址。Rust 再检查就绪槽位、状态和登记标记。已撤销的候选不占用领取名额，其他符合条件的候选可以继续参与选择。最后一次读取登记标记时，若资格仍有效，选择即生效。此后发生的关闭按已有的在途工作流程收尾。

这一步保留现有的轮次边界。C# 仍负责准备候选、推进和回收轮次。Native 的后续状态领取、Browser 在汇合后的状态结算和本地 futex 的 `Waiting` 恢复路径保持原有分工。

[任务引用测试](../Fiberish.Kernel/src/exit/lease_pin.rs)检查关闭、编号复用和引用释放。[租约表测试](../Fiberish.Kernel/src/leases/owned_acceptance.rs)验证整批登记失败时没有遗留引用，并让多个线程同时领取候选、关闭登记。[执行池测试](../Fiberish.Kernel/src/resident/cpu/tests/owned_leases.rs)覆盖高优先级候选已经关闭，或其计划下标超出请求数组范围的情况。两种情况下，执行池都应跳过这一项，只执行一次有效候选。

验证真实执行路径时，用[切换测试](../tests/browser/smp/lease_switch.py)在 Native CLI 和 Browser 中运行同一个 AArch64 ELF。单核检查线程身份、绑核和校验和，2 至 4 核还要求主通道以外的执行通道在同一次提交中为两个不同线程完成实际工作。每条通道最多记录两个样本，日志中的样本数不能用作总切换次数。

### B34 在 Native 本地唤醒时领取原来的等待操作

同一任务可以在相同地址上连续等待两次。第一次唤醒留下的通知如果只核对任务编号和 `Waiting` 状态，就可能错误地恢复第二次等待。[本地候选计划](../Fiberish.Core/Core/KernelScheduler.LocalFutex.cs)把 futex 票据与[本次等待](../Fiberish.Core/Core/FiberTaskSimpleSyscallWait.cs)的 64 位异步操作编号配对，同时记录任务代次、任务实例和 CPU 状态地址。准备候选时保留原来的 `Ready` 或 `Waiting` 状态。

[本地队列](../Fiberish.Kernel/src/lanes.rs)通过[退出协调器](../Fiberish.Kernel/src/exit.rs)取得已登记任务的强引用。线程唤醒等待者时，[futex 表](../Fiberish.Kernel/src/futex.rs)保留一份供轮次结束后回收的完成记录，并向候选队列发出一次通知。[执行池](../Fiberish.Kernel/src/resident/cpu.rs)取出通知，释放队列锁，核对计划中的票据、任务和 CPU 状态。即使请求没有启用 Rust 系统调用入口，也要通过这一步。

最后一次检查和领取使用[任务](../Fiberish.Kernel/src/task.rs)已有的异步操作锁。任务仍有执行资格、未排入就绪队列且原操作仍在等待时，Rust 将任务从 `Waiting` 切换到 `Running`，并将[原操作](../Fiberish.Kernel/src/task/async_op.rs)从 `Parked` 改为 `Claimed`。先发生的关闭、取消或普通异步唤醒都会阻止本地恢复。领取成功后到达的异步唤醒无法再次调度该操作。

执行池跳过失效通知，继续寻找下一个候选。跳过的任务没有执行记录，C# 仍能从 futex 表取回完成记录。C# 继续负责轮次推进和回收，只有实际执行的本地候选才会调用 `ConsumeLocalFutex`。

[任务领取测试](../Fiberish.Kernel/src/exit/local_futex_pin.rs)用低 32 位相同的不同操作编号验证匹配范围，并让关闭或异步唤醒与领取同时发生。[队列测试](../Fiberish.Kernel/src/lanes/owned_acceptance.rs)让两个 CPU 争取同一次唤醒，验证只有一个能领取任务。所有已登记候选的引用都保留到计划结束，包括已领取和已跳过的候选。

[执行池测试](../Fiberish.Kernel/src/resident/cpu/tests/owned_local_futex.rs)在同一地址排入两个等待者，交换计划里的票据后，两者都不能运行。若只关闭高优先级任务，另一个任务应执行一次。两种情况下都能取回两条完成记录，再次读取为空。完成队列按哈希桶组织，不同地址也可能共用同一条队列。

### B34 在 Native 工作线程上完成首次就绪切换

[Native CPU 池](../Fiberish.Kernel/src/resident/cpu.rs)为每条活跃通道提交一个初始任务。所有初始任务都提交成功后，如果某条独立工作线程上的 AArch64 主任务用完预算，没有内核活动、待处理事件或停止请求，工作线程就可以从[本轮就绪租约](../Fiberish.Kernel/src/leases.rs)中领取一个符合绑核条件的任务，直接在原线程上执行。先完成的工作线程无需等待其他通道提交完毕，可以交回主任务结果，由后续的 `Advance` 处理。

主任务和候选任务共用一张完成票据，各自记录结果、耗时和工作量。工作线程在进入候选任务前释放租约锁。持有轮次的线程收到完成票据后，先结算主任务，再处理候选任务的结果。排空先于领取时，工作线程不能切换。排空时已有候选任务在执行，轮次会等它退出并结算，期间保留所有借用的缓冲区。

[CPU 池测试](../Fiberish.Kernel/src/resident/cpu/tests/owned_leases.rs)在主任务进入后暂停它，等到 `Begin` 返回才放行。测试在首次 `Advance` 前核对两个任务的宿主线程编号，随后只用一次 `Advance` 收回两份结果。单步执行的对照组需要两次。测试还覆盖最高优先级任务在领取前关闭、候选入口拒绝执行，以及领取前后分别启动排空的情况。

[真实 AArch64 测试](../Fiberish.Tests/Core/NativeCpuLaneTests.cs)让主任务在寄存器中写入 42，再循环到预算耗尽。另一个任务在同一进程的独立 CPU 状态上执行一次 `FUTEX_WAKE_PRIVATE`。第一次调用 `Advance` 前，测试只通过 futex 表读取目标桶的代次，要求恰好增加一。等轮次结束后再检查两份结果、寄存器、系统调用后的程序计数器和唯一一条候选运行记录。这里没有排队等待者，验证的是唤醒系统调用已经执行。

每条活跃通道在一轮内最多自主切换一次。C# 仍准备候选集合、维持内存访问保护并回收结果。单核内联执行和后续切换仍由轮次持有者推进。

### B34 在首次 Advance 前恢复本地 futex 等待者

[Native 工作线程](../Fiberish.Kernel/src/resident/cpu.rs)可以在主任务用完预算且没有内核活动时，领取已经收到唤醒通知的本地等待者。主任务也可以自己执行 `FUTEX_WAKE_PRIVATE`，在同一线程上接着运行一个已唤醒的候选。两次执行共用一个完成票据，各自保留结果、耗时和工作量。

普通服务请求和直接唤醒都可能以 `SERVICE` 退出。工作线程检查主任务是否以 `Yield` 返回、是否使用计划中的 futex 表，以及[内核记录](../Fiberish.Kernel/src/vcpu.rs)中是否有实际唤醒且没有新登记的等待票据。只有确认直接唤醒后，工作线程才允许已有的服务停止位。紧急停止、排空、单步和混合架构执行都会阻止提前恢复。

主任务因唤醒而让出 CPU 时，[执行器](../libfibercpu/src/bindings.cpp)会设置本轮共享的服务停止位。恢复的任务可以继续执行，但[结果记录](../libfibercpu/src/cpu_slice.cpp)仍会读到该位。因此两份结果都可能标为 `SERVICE`。判断等待者是否执行了下一次系统调用，还要检查程序计数器和 futex 表的变化。

[候选队列](../Fiberish.Kernel/src/lanes.rs)在取出通知前和领取原操作前检查是否还能继续。候选失效时，执行池仍可尝试下一个候选。即使跳过通知，futex 表中的普通完成记录仍留给轮次持有者回收。[池测试](../Fiberish.Kernel/src/resident/cpu/tests/owned_local_futex.rs)覆盖高优先级候选已取消、主任务执行期间请求排空、单步执行和普通服务退出。

[真实 AArch64 测试](../Fiberish.Tests/Core/NativeCpuLaneTests.cs)使用两个轮次。第一轮中，等待者执行 `FUTEX_WAIT_PRIVATE`。Rust 比较内存中的值并登记等待票据。CPU 保留 `x0` 中的地址，程序计数器越过 `SVC`。轮次持有者发布这张票据，通过[现有交接流程](../Fiberish.Core/Core/Engine.AArch64Smp.cs)登记异步等待，并保留原来的 `SVC` 地址供信号重启使用。

第二轮中，同一进程的另一个任务执行私有唤醒。工作线程领取原票据对应的等待操作，恢复的任务从 `SVC` 的下一条指令开始，先保存返回值，再对同一地址执行一次空唤醒。第二轮首次 `Advance` 前，测试只读 futex 桶代次，要求它恰好增加两次。一次 `Advance` 收回两份结果后，测试再核对主任务唤醒人数为一、等待返回值为零、两次执行使用同一宿主线程，以及原票据只结算一次。

### B34 在 Browser 首次 Advance 前切换就绪任务

[Browser 工作线程](../Fiberish.Kernel/src/resident/browser.rs)在初始任务全部提交后，可以从[就绪租约](../Fiberish.Kernel/src/leases.rs)中领取一个任务，在同一 pthread 上接着执行。主任务用完预算且没有内核活动或停止请求时可以切换。主任务登记私有 futex 等待后也有一次切换机会。两条路径都要求轮次仍在时限内，且没有待处理的模块工作。提交尚未结束时，先完成的线程可以直接交回结果。

[Browser 系统调用入口](../Fiberish.Kernel/src/browser.rs)为等待和唤醒使用相同的服务编号。工作线程核对主任务的退出结果和内核记录，要求有有效的等待票据、非零掩码和对齐的地址，且唤醒人数为零。共享停止字只能含有服务停止位。工作线程在租约锁内原子地关闭本轮的领取入口，然后尝试选择一个候选。即使没有匹配的候选，入口也保持关闭。紧急请求或排空先关闭入口时，等待者直接交回结果。

工作线程在租约锁内核对候选任务的身份、CPU 亲和性和登记状态，释放锁后才调用执行入口。两次执行共用一张完成票据。轮次持有者收到票据后，按执行顺序结算两个任务的工作量。排空时，已经领取的任务仍须完成结算。候选入口拒绝执行时，主任务的结果仍然有效，整轮报告失败。

[Chrome 测试](../tests/browser/smp/probe.cpp)使用真实的 Rust 任务登记、就绪队列和 Wasm pthread，以测试回调控制执行先后。它让主任务等到 `Begin` 返回，再放行工作线程。首次 `Advance` 前，测试通过独立的原子变量确认两个入口都在同一个工作线程上执行。一次 `Advance` 返回后再核对两份工作量和唯一一次领取。测试也覆盖领取前任务关闭、服务退出、停止请求、候选入口拒绝和领取后排空。

工作线程在领取前查到共享停止请求时，会把观察到的停止位随结果交回。持有轮次的线程据此记录停止原因。共享请求不归到具体任务名下，任务自身触发的服务退出则保留通道号和任务编号。

### B34 在 Native 主任务登记等待后切换到就绪任务

[Native 工作线程](../Fiberish.Kernel/src/resident/cpu.rs)执行私有 futex 等待时，如果 [Rust 内核](../Fiberish.Kernel/src/vcpu.rs)已经完成比较并交出等待票据，工作线程就有机会在同一张执行票据内继续运行一个就绪任务。选择仍遵守本轮租约的优先级、绑核和任务登记约束。执行池不需要预先知道哪个任务会唤醒等待者。

主任务因等待而让出 CPU 时，C++ 执行器已经设置了共享的服务停止位。多条通道可能在 Rust 收到结果前设置同一位。Rust 执行池按原子交换的顺序确定本轮首先报告服务停止的任务。只有它有机会在等待时切换。工作线程核对退出原因、内核记录和票据，保留停止位。紧急停止、排空和已在 Rust 中登记的服务请求都会阻止切换。

[真实 AArch64 测试](../Fiberish.Tests/Core/NativeCpuLaneTests.cs)让主任务对值为零的字执行 `FUTEX_WAIT_PRIVATE`。同一进程的就绪任务随即在相同线程上执行 `FUTEX_WAKE_PRIVATE`。首次 `Advance` 前，测试观察到 futex 桶代次增加一次。收回结果后，测试核对唤醒人数为一、主任务的程序计数器已经越过 `SVC`，而 `x0` 仍保存等待地址。

[轮次持有者](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs)先发布原等待票据，再取出已经到达的唤醒记录。[等待收尾](../Fiberish.Core/Core/Engine.AArch64Smp.cs)将零写入 `x0`，保持程序计数器不变。此次等待已经完成，无需另行登记异步操作。

### B34 直接接收已登记的私有 futex 等待

[执行器](../Fiberish.Core/Core/Engine.AArch64Smp.cs)在轮次结束后把已经登记的等待者交给[等待收尾逻辑](../Fiberish.Core/Syscalls/SyscallManager.ParallelFutex.cs)。Native 和 Browser 共用这条路径。工作线程已完成值比较和入队，轮次持有者无需再调用中断处理程序、解析系统调用或读取 futex 字。

如果同一轮的唤醒已经到达，执行器将零写入 `x0`，程序计数器保持在 `SVC` 的下一条指令。仍需等待时，执行器保留原票据和掩码，沿用普通异步系统调用的挂起记录。信号重启使用原来的系统调用地址，等待期间附加的跟踪器仍能取得系统调用号和首个参数。

[真实客体测试](../Fiberish.Tests/Core/NativeCpuLaneTests.cs)只在收尾期间记录中断处理程序的调用次数。测试分别覆盖同轮已经唤醒的等待、仍挂起的 `WAIT` 和带掩码 `0x40000001` 的 `WAIT_BITSET`。三者都要求调用次数为零。两个挂起用例还会在下一轮恢复原来的客体，检查程序计数器、返回值和等待票据。

### B34 在 Chrome 中验证 AArch64 客体切换

[Browser 线程池](../libfibercpu/src/browser_smp.cpp)启动时会给各线程发送模块通信端口。线程可能在执行第一条客体指令前让出控制权，等端口送达。[Rust](../Fiberish.Kernel/src/resident/browser.rs)在这段时间保留初始任务的调度信息。恢复后，工作线程执行主任务，并在尝试领取就绪任务前再次检查是否还有模块待处理。模块仍未就绪时，线程只交回主任务的结果。

[Chrome 探针](../tests/browser/smp/probe.cpp)在新建的线程池上运行两个 AArch64 客体。主任务只做加法和跳转。就绪任务先给 `x0` 加七，再执行需要宿主服务的 `SVC`。在首次调用 `Advance` 之前，测试只观察共享停止字。主任务不会触发服务请求，因此出现服务停止位就说明就绪任务已经执行。

轮次结束后，测试核对两个任务的工作量、寄存器和就绪租约的领取次数。停止记录还必须指向触发系统调用的任务。

在另一个用例里，主任务执行 `FUTEX_WAIT_PRIVATE`，进入等待时就已经设置了服务停止位。因此测试改为观察就绪任务用 `STLR` 写入的独立标记。首次 `Advance` 前必须能读到这个值。收回结果后，测试确认停止记录仍指向等待者，程序计数器已经越过 `SVC`，`x0` 仍保存等待地址。测试随后唤醒原票据，确认只能取出一次完成记录。

另外两个用例在工作线程上安排异步回调。若模块已经就绪，工作线程恢复后即可运行候选任务，持有者调用一次 `Advance` 就能收回两份结果。若仍有模块待处理，第一次 `Advance` 收回主任务并提交后续任务，返回 `3`。第二次调用才返回 `1`，表示轮次结束。两种情况下就绪租约都只领取一次。

### B34 由 Browser 就绪任务直接唤醒等待者

[托管调度器](../Fiberish.Core/Core/KernelScheduler.BrowserLeases.cs)只向同一进程和地址空间的候选任务借出本轮已有的 futex 表、私有键的所有者编号和用户地址上限。[Rust 执行池](../Fiberish.Kernel/src/resident/browser.rs)在提交第一个任务前检查租约代次仍有效，并逐一核对所有活跃主任务的这三个值。匿名租约、信息不完整或附带其他权限的候选都不能使用这项借用。

候选任务的通用内核入口保持关闭。[系统调用分派](../Fiberish.Kernel/src/browser.rs)只允许它直接执行 `FUTEX_WAKE_PRIVATE`。如果唤醒了等待者，Rust 把原票据放进完成队列。轮次结束后，[调度器](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs)先发布所有新等待者，再排空主任务和候选任务产生的唤醒，最后完成等待。这样，同轮已经唤醒的任务可以直接得到返回值，无需重新入队。

[浏览器探针](../tests/browser/smp/probe.cpp)让两个 AArch64 客体分别执行等待和唤醒。首次调用 `Advance` 前，探针只观察对应 futex 桶的代次，确认它已随客体的唤醒增加一次。轮次结束后，探针核对唤醒者的 X0 为 1、等待队列为空，并确认唯一的完成记录携带原等待票据。

### 用进度证明隔离

1. **服务隔离。** 在 2 核和 4 核下，A 固定在 lane 0，发起真实宿主请求并由测试闸门扣住回复。B 也只能运行在 lane 0，C 固定在另一 lane。扣住期间要求 B 完成、C 的计数跨过新里程碑，A 未恢复且全局停机计数不增加。放行后 A 只接收一次结果。轮换请求 lane，并增加单核 A/B 用例。
2. **完全停住服务泵。** 预装代码和驻留数据，挂起 C# 服务消费，再触发 Rust 调度、定时唤醒、futex 和 Binder 往返。用共享计数器和 Rust 事件记录验证因果顺序，避免打印或文件 I/O 自身引入宿主依赖。超时只用于防挂死。
3. **资源隔离。** 一组任务共享 MM，另一组使用独立 MM。扣住目标确认，验证无关任务继续、原映射不回收。加入跨 MM 别名、同地址重映射、首次宽原子、JIT 回收和退出竞争。普通服务和独立 MM 操作必须分别统计全局停机次数。
4. **恢复和关闭。** 在队列饱和、任务挂起和 Binder 事务已投递时请求快照。停止准入，冻结逻辑等待和待交付结果。对不可序列化的外部副作用先结算或明确拒绝。恢复后重建代次和时间基准，拒绝旧宿主回复。关闭后所有引用、请求额度和工作线程回到零。

沿用[现有验证矩阵](native-rust-roadmap.md#interface-and-completion-criteria)，补充 Browser 和 Native 的 1/2/3/4 核调度、[Binder 系统调用](../Fiberish.Tests/Syscalls/BinderSyscallTests.cs)、[Binder 恢复](../Fiberish.Tests/Snapshots/BinderCheckpointIntegrationTests.cs)及[Android 服务测试](../tests/android/README.md)。性能只与独立工作树的 `main` 比较，保持 guest 二进制与构建配置一致。分别记录吞吐量、服务排队与执行时间、唤醒和中断确认延迟的 p50/p95/p99、空闲 CPU、内存和全局停机时间。
