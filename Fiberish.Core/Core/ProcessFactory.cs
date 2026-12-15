using Fiberish.Auth.Cred;
using Fiberish.Core.VFS.TTY;
using Fiberish.Memory;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Fiberish.Core;

public static class ProcessFactory
{
    public static Process CreateEngineInitProcess(KernelRuntime runtime, KernelScheduler scheduler,
        UTSNamespace? uts = null)
    {
        var initPid = scheduler.AllocateTaskId();
        var proc = new Process(initPid, runtime.Memory, runtime.Syscalls, uts)
        {
            PGID = initPid,
            SID = initPid,
            Name = "podish-init"
        };

        scheduler.RegisterProcess(proc);
        scheduler.SetInitPid(proc.TGID);
        ProcFsManager.OnProcessStart(runtime.Syscalls, proc);
        return proc;
    }

    public static FiberTask CreateInitProcess(KernelRuntime runtime, Dentry dentry, string guestPath, string[] args,
        string[] envs,
        KernelScheduler scheduler, TtyDiscipline? tty = null, Mount? mount = null, UTSNamespace? uts = null,
        int parentPid = 0, Action<Process>? configureProcess = null, PathLocation? initialWorkingDirectory = null)
    {
        return CreateInitProcess(
            runtime, dentry,
            FsEncoding.EncodeUtf8(guestPath),
            args.Select(FsEncoding.EncodeUtf8).ToArray(),
            envs.Select(FsEncoding.EncodeUtf8).ToArray(),
            scheduler, tty, mount, uts, parentPid, configureProcess, initialWorkingDirectory);
    }

    public static FiberTask CreateInitProcess(KernelRuntime runtime, Dentry dentry, byte[] guestPathRaw,
        byte[][] argsRaw, byte[][] envsRaw,
        KernelScheduler scheduler, TtyDiscipline? tty = null, Mount? mount = null, UTSNamespace? uts = null,
        int parentPid = 0, Action<Process>? configureProcess = null, PathLocation? initialWorkingDirectory = null)
    {
        var initPid = scheduler.AllocateTaskId();
        var proc = new Process(initPid, runtime.Memory, runtime.Syscalls, uts)
        {
            PGID = 0,
            SID = 0,
            PPID = parentPid
        };

        proc.PGID = proc.TGID;
        proc.SID = proc.TGID;

        if (tty != null)
        {
            tty.SessionId = proc.SID;
            tty.ForegroundPgrp = proc.PGID;
            proc.ControllingTty = tty;
        }

        configureProcess?.Invoke(proc);
        scheduler.RegisterProcess(proc);
        scheduler.SetInitPid(proc.TGID);

        if (initialWorkingDirectory is { IsValid: true } cwd)
            proc.Syscalls.UpdateCurrentWorkingDirectory(cwd, "ProcessFactory.CreateInitProcess");

        FiberTask? mainTask = null;
        try
        {
            mainTask = new FiberTask(proc.TGID, proc, runtime.Engine, scheduler);
            mainTask.OwnsCPU = false;
            runtime.Engine.Owner = mainTask;

            proc.LoadExecutable(dentry, guestPathRaw, argsRaw, envsRaw, mount ?? runtime.Syscalls.RootMount!);
            ProcFsManager.OnProcessStart(runtime.Syscalls, proc);

            if (parentPid > 0)
            {
                var parent = scheduler.GetProcess(parentPid);
                if (parent != null)
                    if (!parent.Children.Contains(proc.TGID))
                        parent.Children.Add(proc.TGID);
            }

            return mainTask;
        }
        catch
        {
            if (mainTask != null)
            {
                scheduler.DetachProcessTasks(proc);
                runtime.Engine.Owner = null;
            }

            scheduler.UnregisterProcess(proc);
            throw;
        }
    }

    public static FiberTask CreateVirtualDaemonProcess(SyscallManager templateSyscalls, KernelScheduler scheduler,
        string name, UTSNamespace? uts = null, int parentPid = 0, int? restoredPid = null)
    {
        scheduler.AssertSchedulerThread();

        var pid = restoredPid ?? scheduler.AllocateTaskId();
        if (pid <= 0 || scheduler.GetProcess(pid) != null || scheduler.GetTask(pid) != null)
            throw new InvalidDataException("Invalid virtual daemon process ID.");
        var mem = new VMAManager(templateSyscalls.MemoryContext);
        var engine = new Engine(templateSyscalls.MemoryContext);
        var syscalls = templateSyscalls.Clone(mem, false, true);
        syscalls.CurrentSyscallEngine = engine;
        syscalls.RegisterEngine(engine);
        engine.CurrentSyscallManager = syscalls;

        var proc = new Process(pid, mem, syscalls, uts)
        {
            PGID = pid,
            SID = pid,
            PPID = parentPid,
            Kind = ProcessKind.VirtualDaemon,
            VirtualDaemonName = name,
            Name = name
        };

        var parent = parentPid > 0 ? scheduler.GetProcess(parentPid) : null;
        if (parent != null)
            CredentialService.CopyCredentials(parent, proc);

        var registered = false;
        var procStarted = false;
        var linked = false;
        FiberTask? task = null;
        try
        {
            scheduler.RegisterProcess(proc);
            registered = true;
            ProcFsManager.OnProcessStart(syscalls, proc);
            procStarted = true;

            task = new FiberTask(proc.TGID, proc, engine, scheduler)
            {
                ExecutionMode = TaskExecutionMode.HostService,
                Status = FiberTaskStatus.Waiting
            };
            engine.Owner = task;

            if (parentPid > 0 && parent != null && !parent.Children.Contains(proc.TGID))
            {
                parent.Children.Add(proc.TGID);
                linked = true;
            }

            return task;
        }
        catch
        {
            if (task != null)
            {
                try { scheduler.DetachTask(task); }
                catch { }
                try { task.TryFinalizeTaskRetirement(); }
                catch { }
            }
            if (linked && parent != null) parent.Children.Remove(proc.TGID);
            if (procStarted)
                try { ProcFsManager.OnProcessExit(syscalls, proc.TGID); }
                catch { }
            if (registered)
                try { scheduler.UnregisterProcess(proc); }
                catch { }
            try { syscalls.Close(); }
            catch { }
            try { engine.Dispose(); }
            catch { }
            throw;
        }
    }
}
