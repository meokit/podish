using Fiberish.Auth.Cred;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Auth;

public class CredentialServiceTests
{
    [Fact]
    public void SetUid_Root_Success()
    {
        var p = new TestProcess(0, 0);
        Assert.Equal(0, CredentialService.SetUid(p, 1000));
        Assert.Equal(1000, p.UID);
        Assert.Equal(1000, p.EUID);
        Assert.Equal(1000, p.SUID);
        Assert.Equal(1000, p.FSUID);
    }

    [Fact]
    public void SetUid_NonRoot_Success_IfSelf()
    {
        var p = new TestProcess(1000, 1000);
        // Can set EUID to RUID (1000)
        Assert.Equal(0, CredentialService.SetUid(p, 1000));
        Assert.Equal(1000, p.EUID);
    }

    [Fact]
    public void SetUid_NonRoot_Fail_IfOther()
    {
        var p = new TestProcess(1000, 1000);
        Assert.Equal(-(int)Errno.EPERM, CredentialService.SetUid(p, 2000));
    }

    [Fact]
    public void SetReUid_Root_Success()
    {
        var p = new TestProcess(0, 0);
        Assert.Equal(0, CredentialService.SetReUid(p, 1000, 2000));
        Assert.Equal(1000, p.UID);
        Assert.Equal(2000, p.EUID);
        // SUID follows the new EUID because the real UID changed.
        Assert.Equal(2000, p.SUID);
    }

    [Fact]
    public void SetReUid_PreservesSavedUid_WhenEuidMatchesOldRuid()
    {
        var p = new TestProcess(0, 0);
        Assert.Equal(0, CredentialService.SetReUid(p, 1000, 0));
        Assert.Equal(0, p.SUID);

        Assert.Equal(0, CredentialService.SetReUid(p, -1, 1000));

        Assert.Equal(1000, p.UID);
        Assert.Equal(1000, p.EUID);
        Assert.Equal(0, p.SUID);
    }

    [Fact]
    public void SetReUid_NonRoot_Swap()
    {
        var p = new TestProcess(1000, 1000);
        p.EUID = 2000; // Simulate previous setreuid

        // Swap RUID and EUID
        Assert.Equal(0, CredentialService.SetReUid(p, 2000, 1000));
        Assert.Equal(2000, p.UID);
        Assert.Equal(1000, p.EUID);
    }

    [Fact]
    public void SetResUid_Root_Success()
    {
        var p = new TestProcess(0, 0);
        Assert.Equal(0, CredentialService.SetResUid(p, 1000, 2000, 3000));
        Assert.Equal(1000, p.UID);
        Assert.Equal(2000, p.EUID);
        Assert.Equal(3000, p.SUID);
        Assert.Equal(2000, p.FSUID);
    }

    [Fact]
    public void StrictIdentityDelegation_NonRootWithoutRangeConstraintCannotChangeIdentity()
    {
        var p = new TestProcess(0, 0);
        CredentialService.InitializeCredentials(p, 0, 0, null, androidServices: true,
            strictIdentityCapabilities: true);
        p.SetCapability(Process.CapabilitySetUid, true, true, false);
        p.SetCapability(Process.CapabilitySetGid, true, true, false);
        // A non-root process that kept the delegated bits but has no verified
        // identity-range filter must not be able to switch identities.
        p.UID = p.EUID = p.SUID = 1000;
        p.GID = p.EGID = p.SGID = 1000;
        p.IdentityCapabilityConstraint = null;

        Assert.False(CredentialService.HasIdentityCapabilityConstraint(p));
        Assert.Equal(-(int)Errno.EPERM, CredentialService.SetResUid(p, 90010, 90010, 90010));
        Assert.Equal(-(int)Errno.EPERM, CredentialService.SetResGid(p, 90010, 90010, 90010));
        Assert.Equal(1000, p.EUID);
        Assert.Equal(1000, p.EGID);
    }

    [Fact]
    public void SetGroups_Root_Success()
    {
        var p = new TestProcess(0, 0);
        int[] groups = { 10, 20, 30 };
        Assert.Equal(0, CredentialService.SetGroups(p, groups));
        Assert.Equal(groups, p.SupplementaryGroups);
    }

    [Fact]
    public void SetGroups_NonRoot_Fail()
    {
        var p = new TestProcess(1000, 1000);
        int[] groups = { 10, 20 };
        Assert.Equal(-(int)Errno.EPERM, CredentialService.SetGroups(p, groups));
    }

    [Fact]
    public void ApplyExecSetId_SetUidBit()
    {
        var p = new TestProcess(1000, 1000);
        // Mode 04755 (S_ISUID | rwxr-xr-x) owned by root (0)
        var inode = new TestInode(0, 0, 0x9ED);

        CredentialService.ApplyExecSetIdOnExec(p, inode);

        Assert.Equal(1000, p.UID); // RUID unchanged
        Assert.Equal(0, p.EUID); // EUID becomes owner (0)
        Assert.Equal(0, p.SUID); // SUID becomes new EUID
        Assert.Equal(0, p.FSUID);
    }

    [Fact]
    public void ApplyExecSetId_NoSetUidBit()
    {
        var p = new TestProcess(1000, 1000);
        // Mode 0755
        var inode = new TestInode(0, 0, 0x1ED);

        CredentialService.ApplyExecSetIdOnExec(p, inode);

        Assert.Equal(1000, p.EUID);
    }

    [Fact]
    public void SetUid_DroppingFromRoot_ClearsCapabilities()
    {
        var p = new TestProcess(0, 0);

        Assert.True(p.HasEffectiveCapability(Process.CapabilitySysAdmin));
        Assert.Equal(0, CredentialService.SetUid(p, 1000));

        Assert.False(p.HasEffectiveCapability(Process.CapabilitySysAdmin));
        Assert.All(p.CapEffective, value => Assert.Equal(0u, value));
        Assert.All(p.CapPermitted, value => Assert.Equal(0u, value));
        Assert.All(p.CapInheritable, value => Assert.Equal(0u, value));
    }

    [Fact]
    public void ApplyExecSetId_NoNewPrivs_IgnoresSetUidAndSetGidBits()
    {
        var p = new TestProcess(1000, 1000) { NoNewPrivs = true };
        // Mode 06755 (S_ISUID | S_ISGID | rwxr-xr-x) owned by root (0:0).
        var inode = new TestInode(0, 0, 0xFED);

        CredentialService.ApplyExecSetIdOnExec(p, inode);

        Assert.Equal(1000, p.EUID);
        Assert.Equal(1000, p.EGID);
        Assert.Equal(1000, p.SUID);
        Assert.Equal(1000, p.FSUID);
        Assert.False(p.HasEffectiveCapability(Process.CapabilitySysAdmin));
    }

    [Fact]
    public void ApplyExecSetId_NoNewPrivs_PreservesDroppedRootCapabilities()
    {
        var p = new TestProcess(0, 0) { NoNewPrivs = true };
        ClearCapabilities(p);
        var inode = new TestInode(0, 0, 0x1ED); // 0755, no setid bits

        CredentialService.ApplyExecSetIdOnExec(p, inode);

        Assert.Equal(0, p.EUID);
        Assert.False(p.HasEffectiveCapability(Process.CapabilitySysAdmin));
        Assert.All(p.CapPermitted, value => Assert.Equal(0u, value));
    }

    [Fact]
    public void CopyCredentials_DoesNotRestoreDroppedRootCapabilities()
    {
        var source = new TestProcess(0, 0);
        ClearCapabilities(source);
        var destination = new TestProcess(0, 0);

        CredentialService.CopyCredentials(source, destination);

        Assert.Equal(0, destination.EUID);
        Assert.False(destination.HasEffectiveCapability(Process.CapabilitySysAdmin));
        Assert.All(destination.CapPermitted, value => Assert.Equal(0u, value));
    }

    [Fact]
    public void ApplyExecSetId_SetUidBit_StillGainsCapabilitiesWithoutNoNewPrivs()
    {
        var p = new TestProcess(1000, 1000);
        var inode = new TestInode(0, 0, 0x9ED); // 04755

        CredentialService.ApplyExecSetIdOnExec(p, inode);

        Assert.Equal(0, p.EUID);
        Assert.True(p.HasEffectiveCapability(Process.CapabilitySysAdmin));
    }

    private static void ClearCapabilities(Process process)
    {
        Array.Clear(process.CapEffective);
        Array.Clear(process.CapPermitted);
        Array.Clear(process.CapInheritable);
    }

    [Fact]
    public void ApplyExecSetId_RestoringRoot_RebuildsMinimalCapabilitySet()
    {
        var p = new TestProcess(1000, 1000);
        var inode = new TestInode(0, 0, 0x9ED);

        CredentialService.ApplyExecSetIdOnExec(p, inode);

        Assert.True(p.HasEffectiveCapability(Process.CapabilitySysAdmin));
        Assert.Equal(0u, p.CapInheritable[0]);
    }

    private class TestProcess : Process
    {
        public TestProcess(int uid, int gid) : base(1, new VMAManager(new MemoryRuntimeContext()), null!)
        {
            UID = uid;
            GID = gid;
            EUID = uid;
            EGID = gid;
            SUID = uid;
            SGID = gid;
            FSUID = uid;
            FSGID = gid;
            CredentialService.NormalizeCapabilityState(this);
        }
    }

    private class TestInode : Inode
    {
        public TestInode(int uid, int gid, int mode)
        {
            Uid = uid;
            Gid = gid;
            Mode = mode;
            Type = InodeType.File;
        }

        public override Dentry? Lookup(string name)
        {
            return null;
        }
    }
}
