using Fiberish.Core;
using Fiberish.Auth.Permission;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Auth.Cred;

public static class CredentialService
{
    public readonly record struct ExecIdentity(int Uid, int Euid, int Gid, int Egid, bool Secure);

    public static ExecIdentity ComputeExecIdentity(Process process, Inode executable,
        bool allowPrivilegeGain = true)
    {
        var newEuid = process.EUID;
        var newEgid = process.EGID;

        // PR_SET_NO_NEW_PRIVS: execve must not grant privileges, so setuid/setgid bits
        // (and, in Linux, file capabilities) are ignored for the transition.
        if (allowPrivilegeGain && !process.NoNewPrivs && executable.Type == InodeType.File)
        {
            if ((executable.Mode & 0x800) != 0)
                newEuid = executable.Uid; // S_ISUID
            if ((executable.Mode & 0x408) == 0x408)
                newEgid = executable.Gid; // S_ISGID
        }

        return new ExecIdentity(process.UID, newEuid, process.GID, newEgid,
            newEuid != process.UID || newEgid != process.GID);
    }
    public static void InitializeCredentials(Process process, int uid, int gid,
        IReadOnlyList<int>? supplementaryGroups = null)
    {
        InitializeCredentials(process, uid, gid, supplementaryGroups, androidServices: false);
    }

    public static void InitializeCredentials(Process process, int uid, int gid,
        IReadOnlyList<int>? supplementaryGroups, bool androidServices, bool strictIdentityCapabilities = false)
    {
        process.StrictIdentityCapabilities = androidServices && strictIdentityCapabilities;
        process.IdentityCapabilityConstraint = null;
        var cred = new Cred
        {
            Ruid = uid,
            Euid = uid,
            Suid = uid,
            Fsuid = uid,
            Rgid = gid,
            Egid = gid,
            Sgid = gid,
            Fsgid = gid,
            Groups = new GroupInfo(supplementaryGroups),
            Umask = process.Umask
        };
        Commit(process, cred);
        // Trusted initial credential creation seeds the minimal capability
        // set. A later identity/group update must never recreate discarded bits.
        NormalizeCapabilityState(process);
        if (androidServices && uid == 0)
        {
            process.UseLinuxCapabilityTransitions = true;
            // Zygote can pass CAP_KILL to system_server only if it inherits the capability from init.
            if (process.HasBoundingCapability(Process.CapabilityKill))
                process.SetCapability(Process.CapabilityKill, true, true, false);
            if (process.HasBoundingCapability(Process.CapabilitySetPcap))
                process.SetCapability(Process.CapabilitySetPcap, true, true, false);
            // Android's zygote passes CAP_SYS_NICE to Bluetooth for its FIFO timer threads.
            if (process.HasBoundingCapability(Process.CapabilitySysNice))
                process.SetCapability(Process.CapabilitySysNice, true, true, false);
            if (process.HasBoundingCapability(Process.CapabilityWakeAlarm))
                process.SetCapability(Process.CapabilityWakeAlarm, true, true, false);
            if (process.HasBoundingCapability(Process.CapabilityBlockSuspend))
                process.SetCapability(Process.CapabilityBlockSuspend, true, true, false);
        }
    }

    public static void CopyCredentials(Process source, Process destination)
    {
#if FIBER_NATIVE_KERNEL
        NativeProcess.fk_credentials_read(source.NativeState, out var credentials);
        NativeProcess.fk_credentials_commit(destination.NativeState, credentials, out _);
#else
        destination.UID = source.UID;
        destination.EUID = source.EUID;
        destination.SUID = source.SUID;
        destination.FSUID = source.FSUID;

        destination.GID = source.GID;
        destination.EGID = source.EGID;
        destination.SGID = source.SGID;
        destination.FSGID = source.FSGID;

#endif
        destination.SupplementaryGroups.Clear();
        destination.SupplementaryGroups.AddRange(source.SupplementaryGroups);
#if !FIBER_NATIVE_KERNEL
        destination.Umask = source.Umask;
#endif
        destination.KeepCapabilities = source.KeepCapabilities;
        destination.UseLinuxCapabilityTransitions = source.UseLinuxCapabilityTransitions;
        destination.StrictIdentityCapabilities = source.StrictIdentityCapabilities;
        destination.IdentityCapabilityConstraint = source.IdentityCapabilityConstraint;

        Array.Copy(source.CapEffective, destination.CapEffective, destination.CapEffective.Length);
        Array.Copy(source.CapPermitted, destination.CapPermitted, destination.CapPermitted.Length);
        Array.Copy(source.CapInheritable, destination.CapInheritable, destination.CapInheritable.Length);
        Array.Copy(source.CapBounding, destination.CapBounding, destination.CapBounding.Length);
        // Do not normalize here: a root process that deliberately dropped its
        // capabilities must not silently regain CAP_SYS_ADMIN in a forked child.
    }

    public static Cred Get(Process process)
    {
#if FIBER_NATIVE_KERNEL
        NativeProcess.fk_credentials_read(process.NativeState, out var c);
        return new Cred
        {
            Ruid = c.Uid.Real, Euid = c.Uid.Effective, Suid = c.Uid.Saved, Fsuid = c.Uid.Fs,
            Rgid = c.Gid.Real, Egid = c.Gid.Effective, Sgid = c.Gid.Saved, Fsgid = c.Gid.Fs,
            Groups = new GroupInfo(process.SupplementaryGroups), Umask = c.Umask
        };
#else
        return new Cred
        {
            Ruid = process.UID,
            Euid = process.EUID,
            Suid = process.SUID,
            Fsuid = process.FSUID,
            Rgid = process.GID,
            Egid = process.EGID,
            Sgid = process.SGID,
            Fsgid = process.FSGID,
            Groups = new GroupInfo(process.SupplementaryGroups),
            Umask = process.Umask
        };
#endif
    }

    public static void Commit(Process process, Cred cred)
    {
#if FIBER_NATIVE_KERNEL
        var next = new NativeCredentials
        {
            Uid = new(cred.Ruid, cred.Euid, cred.Suid, cred.Fsuid),
            Gid = new(cred.Rgid, cred.Egid, cred.Sgid, cred.Fsgid),
            Umask = cred.Umask
        };
        NativeProcess.fk_credentials_commit(process.NativeState, next, out var previous);
        var oldEffectiveUid = previous.Uid.Effective;
        var hadRootUid = previous.Uid.Real == 0 || oldEffectiveUid == 0 || previous.Uid.Saved == 0;
#else
        var oldEffectiveUid = process.EUID;
        var hadRootUid = process.UID == 0 || process.EUID == 0 || process.SUID == 0;
        process.UID = cred.Ruid;
        process.EUID = cred.Euid;
        process.SUID = cred.Suid;
        process.FSUID = cred.Fsuid;

        process.GID = cred.Rgid;
        process.EGID = cred.Egid;
        process.SGID = cred.Sgid;
        process.FSGID = cred.Fsgid;

#endif
        process.SupplementaryGroups.Clear();
        process.SupplementaryGroups.AddRange(cred.Groups.Groups);
#if !FIBER_NATIVE_KERNEL
        process.Umask = cred.Umask;
#endif
        bool leavingRoot = hadRootUid && cred.Ruid != 0 && cred.Euid != 0 && cred.Suid != 0;
        if (leavingRoot && process.StrictIdentityCapabilities)
        {
            // Never transfer the new identity capabilities through an unfiltered
            // root-to-nonroot transition. The trusted image installs its base
            // Android policy before this point. All task chains must agree.
            var baseFilter = process.Threads.FirstOrDefault()?.SeccompFilters;
            if (!process.KeepCapabilities || baseFilter == null ||
                process.Threads.Any(t => !ReferenceEquals(t.SeccompFilters, baseFilter)))
            {
                process.SetCapability(Process.CapabilitySetUid, false, false, false);
                process.SetCapability(Process.CapabilitySetGid, false, false, false);
                process.IdentityCapabilityConstraint = null;
            }
            else
            {
                process.IdentityCapabilityConstraint = baseFilter;
                process.CapEffective[0] &= ~IdentityCapabilityMask;
            }
        }
        if (leavingRoot && !process.KeepCapabilities)
        {
            Array.Clear(process.CapEffective);
            Array.Clear(process.CapPermitted);
            return;
        }

        // PR_SET_KEEPCAPS retains permitted capabilities on leaving uid 0.
        // The guest must explicitly activate a permitted subset with capset.
        if (oldEffectiveUid == 0 && cred.Euid != 0)
            Array.Clear(process.CapEffective);
        else if (oldEffectiveUid != 0 && cred.Euid == 0)
            Array.Copy(process.CapPermitted, process.CapEffective, process.CapEffective.Length);
    }

    public static void NormalizeCapabilityState(Process process)
    {
        Array.Clear(process.CapEffective, 0, process.CapEffective.Length);
        Array.Clear(process.CapPermitted, 0, process.CapPermitted.Length);
        Array.Clear(process.CapInheritable, 0, process.CapInheritable.Length);

        process.IdentityCapabilityConstraint = null;
        if (process.EUID == 0 && process.HasBoundingCapability(Process.CapabilitySysAdmin))
            process.SetCapability(Process.CapabilitySysAdmin, true, true, false);
        if (process.EUID == 0 && process.StrictIdentityCapabilities)
        {
            if (process.HasBoundingCapability(Process.CapabilitySetUid))
                process.SetCapability(Process.CapabilitySetUid, true, true, false);
            if (process.HasBoundingCapability(Process.CapabilitySetGid))
                process.SetCapability(Process.CapabilitySetGid, true, true, false);
        }
    }

    internal const uint IdentityCapabilityMask =
        (1U << Process.CapabilitySetUid) | (1U << Process.CapabilitySetGid);

    // Root's installed base policy must remain in every task chain. A
    // source-verified Bionic identity-range program must also be present in
    // each chain after the root drop, not merely an arbitrary extra filter.
    internal static bool HasIdentityCapabilityConstraint(Process process) =>
        TryGetIdentityCapabilityRange(process, out _, out _);

    private static bool TryGetIdentityCapabilityRange(Process process, out uint minimum, out uint maximum)
    {
        minimum = 0;
        maximum = uint.MaxValue;
        var baseline = process.IdentityCapabilityConstraint;
        if (!process.NoNewPrivs || baseline == null || process.Threads.Count == 0)
            return false;
        foreach (var thread in process.Threads)
        {
            var chain = thread.SeccompFilters;
            bool provedRange = false;
            uint arch = thread.CPU.IsAArch64 ? SeccompFilter.AuditArchAarch64 : SeccompFilter.AuditArchI386;
            while (chain != null && !ReferenceEquals(chain, baseline))
            {
                if (chain.TryGetBoundedIdentityRange(arch, out var lower, out var upper))
                {
                    provedRange = true;
                    minimum = Math.Max(minimum, lower);
                    maximum = Math.Min(maximum, upper);
                }
                chain = chain.Previous;
            }
            if (chain == null || !provedRange || maximum < minimum) return false;
        }
        return true;
    }

    // Android allocates isolated IDs in these classes for each Android user.
    // The strict profile enforces the platform-wide allocation contract in
    // addition to the source-supplied range. There is no package-specific or
    // single isolated-GID exception.
    private static bool DelegatedIdentityIdsAllowed(Process process, int real, int effective, int saved)
    {
        if (!TryGetIdentityCapabilityRange(process, out var minimum, out var maximum))
            return false;
        bool Allowed(int id) => id == -1 ||
            (id >= 0 && (uint)id >= minimum && (uint)id <= maximum &&
             id % 100000 is >= 90000 and <= 99999);
        return Allowed(real) && Allowed(effective) && Allowed(saved);
    }

    private static bool CanChangeIdentity(Process process, int capability, bool rangeFiltered = false)
    {
        if (!process.StrictIdentityCapabilities) return process.EUID == 0;
        if (!process.HasEffectiveCapability(capability)) return false;
        // The AOSP range policy applies to setresuid/setresgid. Do not
        // authorize other UID/GID APIs through these delegated bits.
        return process.EUID == 0 || (rangeFiltered && HasIdentityCapabilityConstraint(process));
    }

#if FIBER_NATIVE_KERNEL
    private enum IdOperation { Set, SetRe, SetRes, SetFs }

    // The scheduler owns credential changes. Rust validates the proposed values
    // before Commit publishes them and updates the managed capability policy.
    private static int ChangeIds(Process process, bool group, IdOperation op, int real, int effective = -1, int saved = -1)
    {
        var privileged = CanChangeIdentity(process, group ? Process.CapabilitySetGid : Process.CapabilitySetUid,
            rangeFiltered: op == IdOperation.SetRes);
        if (op == IdOperation.SetRes && privileged && process.StrictIdentityCapabilities && process.EUID != 0 &&
            !DelegatedIdentityIdsAllowed(process, real, effective, saved))
            return -(int)Errno.EPERM;

        var cred = Get(process);
        var ids = group ? new NativeIds(cred.Rgid, cred.Egid, cred.Sgid, cred.Fsgid)
                        : new NativeIds(cred.Ruid, cred.Euid, cred.Suid, cred.Fsuid);
        var oldFs = ids.Fs;
        var result = NativeProcess.fk_ids_change(ref ids, (int)op, privileged ? 1 : 0, real, effective, saved);
        if (result == 0)
        {
            if (group)
                (cred.Rgid, cred.Egid, cred.Sgid, cred.Fsgid) = (ids.Real, ids.Effective, ids.Saved, ids.Fs);
            else
                (cred.Ruid, cred.Euid, cred.Suid, cred.Fsuid) = (ids.Real, ids.Effective, ids.Saved, ids.Fs);
            Commit(process, cred);
        }
        return op == IdOperation.SetFs ? oldFs : result;
    }

    public static int SetUid(Process process, int uid) => ChangeIds(process, false, IdOperation.Set, uid);
    public static int SetGid(Process process, int gid) => ChangeIds(process, true, IdOperation.Set, gid);
    public static int SetReUid(Process process, int ruid, int euid) => ChangeIds(process, false, IdOperation.SetRe, ruid, euid);
    public static int SetReGid(Process process, int rgid, int egid) => ChangeIds(process, true, IdOperation.SetRe, rgid, egid);
    public static int SetResUid(Process process, int ruid, int euid, int suid) => ChangeIds(process, false, IdOperation.SetRes, ruid, euid, suid);
    public static int SetResGid(Process process, int rgid, int egid, int sgid) => ChangeIds(process, true, IdOperation.SetRes, rgid, egid, sgid);
    public static int SetFsUid(Process process, int uid) => ChangeIds(process, false, IdOperation.SetFs, uid);
    public static int SetFsGid(Process process, int gid) => ChangeIds(process, true, IdOperation.SetFs, gid);

#else
    public static int SetUid(Process process, int uid)
    {
        if (uid < 0) return -(int)Errno.EINVAL;

        var cred = Get(process);
        if (CanChangeIdentity(process, Process.CapabilitySetUid))
        {
            cred.Ruid = uid;
            cred.Euid = uid;
            cred.Suid = uid;
            cred.Fsuid = uid;
            Commit(process, cred);
            return 0;
        }

        if (uid == cred.Ruid || uid == cred.Suid)
        {
            cred.Euid = uid;
            cred.Fsuid = uid;
            Commit(process, cred);
            return 0;
        }

        return -(int)Errno.EPERM;
    }

    public static int SetGid(Process process, int gid)
    {
        if (gid < 0) return -(int)Errno.EINVAL;

        var cred = Get(process);
        if (CanChangeIdentity(process, Process.CapabilitySetGid))
        {
            cred.Rgid = gid;
            cred.Egid = gid;
            cred.Sgid = gid;
            cred.Fsgid = gid;
            Commit(process, cred);
            return 0;
        }

        if (gid == cred.Rgid || gid == cred.Sgid)
        {
            cred.Egid = gid;
            cred.Fsgid = gid;
            Commit(process, cred);
            return 0;
        }

        return -(int)Errno.EPERM;
    }

    public static int SetReUid(Process process, int ruid, int euid)
    {
        var cred = Get(process);
        var privileged = CanChangeIdentity(process, Process.CapabilitySetUid);
        var oldRuid = cred.Ruid;

        if (ruid < -1 || euid < -1) return -(int)Errno.EINVAL;
        // Validate both IDs against the original credential before mutating
        // either one: setreuid(other, old_ruid) is a legal unprivileged swap.
        if (!privileged)
        {
            if (ruid != -1 && !MatchesAnyUid(cred, ruid)) return -(int)Errno.EPERM;
            if (euid != -1 && !MatchesAnyUid(cred, euid)) return -(int)Errno.EPERM;
        }

        if (ruid != -1) cred.Ruid = ruid;
        if (euid != -1)
        {
            cred.Euid = euid;
            cred.Fsuid = euid;
        }

        // setreuid(2): the saved UID follows the new effective UID only when
        // the real UID changes or the effective UID changes away from the old
        // real UID. Privilege alone must not overwrite it.
        if ((ruid != -1 && ruid != oldRuid) || (euid != -1 && euid != oldRuid))
            cred.Suid = cred.Euid;

        Commit(process, cred);
        return 0;
    }

    public static int SetReGid(Process process, int rgid, int egid)
    {
        var cred = Get(process);
        var privileged = CanChangeIdentity(process, Process.CapabilitySetGid);
        var oldRgid = cred.Rgid;

        if (rgid < -1 || egid < -1) return -(int)Errno.EINVAL;
        if (!privileged)
        {
            if (rgid != -1 && !MatchesAnyGid(cred, rgid)) return -(int)Errno.EPERM;
            if (egid != -1 && !MatchesAnyGid(cred, egid)) return -(int)Errno.EPERM;
        }

        if (rgid != -1) cred.Rgid = rgid;
        if (egid != -1)
        {
            cred.Egid = egid;
            cred.Fsgid = egid;
        }

        if ((rgid != -1 && rgid != oldRgid) || (egid != -1 && egid != oldRgid))
            cred.Sgid = cred.Egid;

        Commit(process, cred);
        return 0;
    }

    public static int SetResUid(Process process, int ruid, int euid, int suid)
    {
        var cred = Get(process);
        var privileged = CanChangeIdentity(process, Process.CapabilitySetUid, rangeFiltered: true);
        if (privileged && process.StrictIdentityCapabilities && process.EUID != 0 &&
            !DelegatedIdentityIdsAllowed(process, ruid, euid, suid))
            return -(int)Errno.EPERM;

        if (ruid != -1)
        {
            if (ruid < 0) return -(int)Errno.EINVAL;
            if (!privileged && !MatchesAnyUid(cred, ruid)) return -(int)Errno.EPERM;
            cred.Ruid = ruid;
        }

        if (euid != -1)
        {
            if (euid < 0) return -(int)Errno.EINVAL;
            if (!privileged && !MatchesAnyUid(cred, euid)) return -(int)Errno.EPERM;
            cred.Euid = euid;
            cred.Fsuid = euid;
        }

        if (suid != -1)
        {
            if (suid < 0) return -(int)Errno.EINVAL;
            if (!privileged && !MatchesAnyUid(cred, suid)) return -(int)Errno.EPERM;
            cred.Suid = suid;
        }

        Commit(process, cred);
        return 0;
    }

    public static int SetResGid(Process process, int rgid, int egid, int sgid)
    {
        var cred = Get(process);
        var privileged = CanChangeIdentity(process, Process.CapabilitySetGid, rangeFiltered: true);
        if (privileged && process.StrictIdentityCapabilities && process.EUID != 0 &&
            !DelegatedIdentityIdsAllowed(process, rgid, egid, sgid))
            return -(int)Errno.EPERM;

        if (rgid != -1)
        {
            if (rgid < 0) return -(int)Errno.EINVAL;
            if (!privileged && !MatchesAnyGid(cred, rgid)) return -(int)Errno.EPERM;
            cred.Rgid = rgid;
        }

        if (egid != -1)
        {
            if (egid < 0) return -(int)Errno.EINVAL;
            if (!privileged && !MatchesAnyGid(cred, egid)) return -(int)Errno.EPERM;
            cred.Egid = egid;
            cred.Fsgid = egid;
        }

        if (sgid != -1)
        {
            if (sgid < 0) return -(int)Errno.EINVAL;
            if (!privileged && !MatchesAnyGid(cred, sgid)) return -(int)Errno.EPERM;
            cred.Sgid = sgid;
        }

        Commit(process, cred);
        return 0;
    }

    public static int SetFsUid(Process process, int uid)
    {
        var cred = Get(process);
        var old = cred.Fsuid;

        if (uid < 0) return old;
        if (CanChangeIdentity(process, Process.CapabilitySetUid) || uid == cred.Ruid || uid == cred.Euid || uid == cred.Suid || uid == cred.Fsuid)
        {
            cred.Fsuid = uid;
            Commit(process, cred);
        }

        return old;
    }

    public static int SetFsGid(Process process, int gid)
    {
        var cred = Get(process);
        var old = cred.Fsgid;

        if (gid < 0) return old;
        if (CanChangeIdentity(process, Process.CapabilitySetGid) || gid == cred.Rgid || gid == cred.Egid || gid == cred.Sgid || gid == cred.Fsgid)
        {
            cred.Fsgid = gid;
            Commit(process, cred);
        }

        return old;
    }

#endif
    public static int SetGroups(Process process, IReadOnlyList<int> groups)
    {
        var cred = Get(process);
        // Delegated SETGID may only drop existing supplementary groups.
        // The AOSP identity-range cBPF cannot inspect the groups array.
        if (!CanChangeIdentity(process, Process.CapabilitySetGid) &&
            !(process.StrictIdentityCapabilities && process.EUID != 0 &&
              process.HasEffectiveCapability(Process.CapabilitySetGid) &&
              HasIdentityCapabilityConstraint(process) &&
              groups.All(g => cred.Groups.Groups.Contains(g))))
            return -(int)Errno.EPERM;
        if (groups.Any(g => g < 0)) return -(int)Errno.EINVAL;

        cred.Groups = new GroupInfo(groups);
        Commit(process, cred);
        return 0;
    }

    public static IReadOnlyList<int> GetGroups(Process process)
    {
        return process.SupplementaryGroups;
    }

    public static int SetUmask(Process process, int newUmask)
    {
#if FIBER_NATIVE_KERNEL
        return NativeProcess.fk_process_write(process.NativeState, NativeProcess.Field.Umask, newUmask & 0x1FF);
#else
        var old = process.Umask;
        process.Umask = newUmask & 0x1FF;
        return old;
#endif
    }

    public static bool IsPrivileged(Cred cred)
    {
        return cred.Euid == 0;
    }

    public static bool IsPrivileged(Process process)
    {
        return process.EUID == 0;
    }

    public static bool IsInGroup(Process process, int gid)
    {
        if (gid == process.FSGID || gid == process.EGID || gid == process.GID || gid == process.SGID) return true;
        return process.SupplementaryGroups.Contains(gid);
    }

    private static bool MatchesAnyUid(Cred cred, int uid)
    {
        return uid == cred.Ruid || uid == cred.Euid || uid == cred.Suid;
    }

    private static bool MatchesAnyGid(Cred cred, int gid)
    {
        return gid == cred.Rgid || gid == cred.Egid || gid == cred.Sgid;
    }

    public static void ApplyExecSetIdOnExec(Process process, Inode executable, bool allowPrivilegeGain = true)
    {
        ApplyExecIdentity(process, ComputeExecIdentity(process, executable, allowPrivilegeGain));
    }

    internal static void ApplyExecIdentity(Process process, ExecIdentity identity)
    {
        var changed = identity.Euid != process.EUID || identity.Egid != process.EGID;

        process.EUID = identity.Euid;
        process.EGID = identity.Egid;

        // Linux exec semantics: saved IDs become effective IDs after exec transitions.
        process.SUID = identity.Euid;
        process.SGID = identity.Egid;
        process.FSUID = identity.Euid;
        process.FSGID = identity.Egid;
        process.KeepCapabilities = false;

        if (changed)
            NormalizeCapabilityState(process);
        else if (process.EUID != 0)
        {
            // This runtime does not grant file or ambient capabilities. Retained
            // capabilities from setuid cannot carry through a nonroot exec.
            Array.Clear(process.CapEffective);
            Array.Clear(process.CapPermitted);
        }
    }
}
