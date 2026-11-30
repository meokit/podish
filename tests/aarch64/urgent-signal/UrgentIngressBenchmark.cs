#if FIBER_GUEST_AARCH64 && FIBER_AARCH64_SMP
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Loader;

public partial class Elf64LoaderTests
{
    private const int IngressSignal = (int)Signal.SIGUSR1;
    private const int HandlerOffset = 128;
    private const int CommandOffset = 0;
    private const int MarkerOffset = 64;
    private const int StopOffset = 128;
    private const int UnblockOffset = 192;
    private const int InactiveUnblockOffset = 256;
    private const int MaskOffset = 320;
    private const int PulseOffset = 384;
    private const int TrialLimit = 200;
    private static readonly TimeSpan IngressTimeout = TimeSpan.FromSeconds(9);

    [Fact]
    public async Task UrgentIngressFirstSignalInstructionBenchmark()
    {
        var output = Environment.GetEnvironmentVariable("PODISH_INGRESS_MEASUREMENT");
        if (output == null) return;
        Assert.InRange(Environment.ProcessorCount, 4, int.MaxValue);
        var codePath = Environment.GetEnvironmentVariable("PODISH_INGRESS_CODE")!;
        var code = MemoryMarshal.Cast<byte, uint>(File.ReadAllBytes(codePath).AsSpan()).ToArray();
        Assert.Equal(0x889ffe80u, code[HandlerOffset / 4]);
        var nativeModes = new[] { 1, 4 };
        var all = new List<object>();
        foreach (var runnable in nativeModes)
            all.Add(await MeasureSignals(code, runnable, masked: false));
        all.Add(await MeasureSignals(code, 4, masked: true));
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            frequency = Stopwatch.Frequency,
            timedMarker = "first guest STLR w0,[x20], observed by producer Volatile.Read",
            rows = all
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static unsafe int ReadIngressWord(nint memory, int offset) =>
        Volatile.Read(ref *(int*)(memory + offset));

    private static unsafe void WriteIngressWord(nint memory, int offset, int value) =>
        Volatile.Write(ref *(int*)(memory + offset), value);

    private static void WaitForWord(nint memory, int offset, int value)
    {
        var start = Stopwatch.GetTimestamp();
        do
        {
            if (ReadIngressWord(memory, offset) == value) return;
            Thread.SpinWait(12);
        } while (Stopwatch.GetElapsedTime(start) < IngressTimeout);
        throw new TimeoutException($"Word {offset} expected {value}, got {ReadIngressWord(memory, offset)}.");
    }

    private static async Task<object> MeasureSignals(uint[] code, int runnable, bool masked)
    {
        using var runtime = CreateRuntime();
        using var scheduler = new KernelScheduler(4);
        WriteProgram(runtime, code);
        var target = Start(runtime, scheduler);
        var mem = target.Process.Mem;
        var pc = target.CPU.InstructionPointer;
        var guest = mem.Mmap(0, LinuxConstants.PageSize, Protection.Read | Protection.Write,
            MapFlags.Private | MapFlags.Anonymous, null, 0, "[ingress-measurement]", target.CPU);
        Assert.True(target.CPU.CopyToUser(guest, new byte[1024]));
        Assert.True(mem.PageMapping.TryGet(guest, out var host));
        Assert.NotEqual<nint>(0, host);
        var signalMask = 1UL << (IngressSignal - 1);
        WriteIngressWord(host, MaskOffset, (int)signalMask);
        target.Process.SignalActions[IngressSignal] = new SigAction
        {
            Handler = pc + HandlerOffset,
            Flags = LinuxConstants.SA_SIGINFO
        };
        if (masked) target.SignalMask = signalMask;

        var tasks = new List<FiberTask> { target };
        const int clone = (int)(LinuxConstants.CLONE_VM | LinuxConstants.CLONE_THREAD | LinuxConstants.CLONE_SIGHAND);
        for (var i = 1; i < runnable; ++i)
            tasks.Add(await target.Clone(clone, 0, 0, 0, 0));
        for (var i = 0; i < tasks.Count; ++i)
        {
            var cpu = tasks[i].CPU;
            Assert.True(mem.PrefaultRange(pc & LinuxConstants.PageMask64, LinuxConstants.PageSize, cpu, false));
            cpu.WriteArmRegister(20, guest + MarkerOffset);
            cpu.WriteArmRegister(21, guest + (ulong)(PulseOffset + i * 64));
            cpu.WriteArmRegister(22, guest + StopOffset);
            cpu.WriteArmRegister(23, guest + CommandOffset);
            cpu.WriteArmRegister(24, 28_000 + (ulong)i * 1500);
            cpu.WriteArmRegister(25, guest + MaskOffset);
            cpu.WriteArmRegister(26, guest + (ulong)(i == 0 ? UnblockOffset : InactiveUnblockOffset));
        }

        var rows = new List<object>();
        var maskProbe = new
        {
            queued = false,
            handlerInhibited = false,
            resumedAfterHandler = false
        };
        ExceptionDispatchInfo? error = null;
        using var inspected = new ManualResetEventSlim();
        var producer = Task.Factory.StartNew(() =>
        {
            try
            {
                if (masked)
                {
                    Pulse(1);
                    scheduler.SignalTaskFromAnyThread(target, IngressSignal);
                    scheduler.ScheduleFromAnyThread(() =>
                    {
                        try
                        {
                            Assert.Equal(signalMask, target.PendingSignals & signalMask);
                            Assert.Equal(signalMask, target.SignalMask & signalMask);
                        }
                        catch (Exception ex)
                        {
                            error = ExceptionDispatchInfo.Capture(ex);
                        }
                        inspected.Set();
                    });
                    if (!inspected.Wait(IngressTimeout)) throw new TimeoutException("Owner did not inspect pending signal.");
                    error?.Throw();
                    Pulse(2);
                    Assert.Equal(0, ReadIngressWord(host, MarkerOffset));
                    WriteIngressWord(host, UnblockOffset, 1);
                    WaitForWord(host, MarkerOffset, IngressSignal);
                    Pulse(3);
                    maskProbe = new { queued = true, handlerInhibited = true, resumedAfterHandler = true };
                }
                else
                {
                    for (var trial = 0; trial < TrialLimit; ++trial)
                    {
                        WriteIngressWord(host, MarkerOffset, 0);
                        Pulse(trial + 1);
                        var before = Stopwatch.GetTimestamp();
                        scheduler.SignalTaskFromAnyThread(target, IngressSignal);
                        var posted = Stopwatch.GetTimestamp();
                        WaitForWord(host, MarkerOffset, IngressSignal);
                        var seen = Stopwatch.GetTimestamp();
                        rows.Add(new { trial, before, posted, seen, warmup = trial < 15 });
                    }
                    Pulse(TrialLimit + 1);
                }
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                WriteIngressWord(host, StopOffset, 1);
                scheduler.WakeUp();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        scheduler.Run(25_000);
        await producer;
        error?.Throw();
        Assert.All(tasks, task =>
        {
            Assert.True(task.Exited, $"Guest task {task.TID} failed to exit.");
            Assert.Equal(42, task.ExitStatus);
        });
        if (masked)
        {
            Assert.True(maskProbe.queued);
            Assert.True(maskProbe.handlerInhibited);
            Assert.True(maskProbe.resumedAfterHandler);
        }
        else
            Assert.Equal(TrialLimit, rows.Count);
        return new { vcpus = 4, runnable, masked, rows, maskProbe };

        void Pulse(int epoch)
        {
            WriteIngressWord(host, CommandOffset, epoch);
            for (var lane = 0; lane < runnable; ++lane)
                WaitForWord(host, PulseOffset + lane * 64, epoch);
        }
    }
}
#endif
