using Fiberish.Memory;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public class InodeInvariantTests
{
#if FIBER_NATIVE_KERNEL
    [Fact]
    public void WriterIsVisibleDuringOpenAndRolledBackOnFailure()
    {
        var sb = new TestSuperBlock();
        var root = new Dentry(FsName.Empty, null, null, sb);
        root.Parent = root;
        sb.Root = root;
        var inode = new OpenObservingInode(sb);
        inode.SetInitialLinkCount(1, "test");
        var dentry = new Dentry(FsName.FromString("writer"), inode, root, sb);
        Assert.Throws<InvalidOperationException>(() => new LinuxFile(dentry, FileFlags.O_WRONLY, null));
        Assert.True(inode.SawWriter);
        Assert.False(inode.HasWritableOpenFile);
    }

    private sealed class OpenObservingInode : Inode
    {
        internal bool SawWriter;
        internal OpenObservingInode(SuperBlock sb) { SuperBlock = sb; Type = InodeType.File; }
        public override void Open(LinuxFile file)
        {
            SawWriter = HasWritableOpenFile;
            throw new InvalidOperationException("test open failure");
        }
    }

    [Fact]
    public void UnlinkedAliasCleanupRechecksRuntimeReferencesUnderGate()
    {
        var sb = new TestSuperBlock();
        var root = new Dentry(FsName.Empty, null, null, sb);
        root.Parent = root;
        sb.Root = root;
        var inode = new TestInode(109, sb);
        inode.SetInitialLinkCount(1, "test");
        var alias = new Dentry(FsName.FromString("gone"), inode, root, sb);
        using var started = new ManualResetEventSlim();
        Task unlink;
        using (sb.Lock.EnterScope())
        {
            unlink = Task.Run(() => { started.Set(); inode.DecLink("test"); });
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            inode.AcquireRef(InodeRefKind.FileOpen, "test");
        }
        Assert.True(unlink.Wait(TimeSpan.FromSeconds(5)));
        Assert.Same(inode, alias.Inode);
        inode.ReleaseRef(InodeRefKind.FileOpen, "test");
        Assert.Null(alias.Inode);
    }

    [Fact]
    public void NativeAliasesLruAndOpenDescriptionStayConsistent()
    {
        var sb = new TestSuperBlock();
        var root = new Dentry(FsName.Empty, null, null, sb);
        root.Parent = root;
        sb.Root = root;
        var inode = new TestInode(98, sb);
        inode.SetInitialLinkCount(1, "test");
        var first = new Dentry(FsName.FromString("first"), inode, root, sb);
        var second = new Dentry(FsName.FromString("second"), inode, root, sb);
        Assert.Equal(new[] { first, second }, inode.Dentries);
        Assert.False(first.IsNegative);
        first.Get("test");
        Assert.DoesNotContain(first, sb.SnapshotDentryLru());
        first.Put("test");
        Assert.Equal(first, sb.SnapshotDentryLru().Last());
        Assert.True(first.UnbindInode("test"));
        Assert.True(first.IsNegative);
        Assert.Equal(new[] { second }, inode.Dentries);

        var file = new LinuxFile(second, FileFlags.O_PATH, null);
        file.Position = 123;
        Assert.Equal(125, file.Seek(2, 1, 0, false));
        Assert.Equal(-22, file.Seek(-1, 0, 0, false));
        Assert.Equal(-29, file.Seek(0, 0, 0, true));
        file.Get();
        file.Close();
        Assert.False(file.IsClosed);
        Assert.Equal(125, file.Position);
        Assert.Equal(FileFlags.O_PATH, file.Flags);
        file.Close();
        Assert.True(file.IsClosed);
        file.Close();
        Assert.Throws<InvalidOperationException>(() => file.Get());
    }

    [Fact]
    public void ConcurrentTypedReferencesPreserveCountsAndLinkedInode()
    {
        var inode = new TestInode(99, new TestSuperBlock());
        inode.SetInitialLinkCount(1, "test");
        Parallel.For(0, 4, kind =>
        {
            for (var i = 0; i < 500; i++)
            {
                inode.AcquireRef((InodeRefKind)kind, "test");
                inode.ReleaseRef((InodeRefKind)kind, "test");
            }
        });
        Assert.Equal(0, inode.RefCount);
        Assert.Equal(0, inode.KernelInternalRefCount);
        Assert.Equal(0, inode.FileOpenRefCount);
        Assert.Equal(0, inode.FileMmapRefCount);
        Assert.Equal(0, inode.PathPinRefCount);
        Assert.False(inode.IsFinalized);
        Assert.False(inode.IsCacheEvicted);
    }
#endif

    [Fact]
    public void RemovingRecentAndOlderInodesPreservesTrackingOrder()
    {
        var sb = new TestSuperBlock();
        var nodes = Enumerable.Range(0, 24).Select(i => new TestInode((ulong)i, sb)).ToList();
        foreach (var inode in nodes) sb.EnsureInodeTracked(inode);
        foreach (var index in new[] { 23, 17, 0, 10 })
        {
            var inode = nodes[index];
            sb.RemoveInodeFromTracking(inode);
            sb.RemoveInodeFromTracking(inode);
            nodes.RemoveAt(index);
            Assert.Equal<Inode>(nodes, sb.Inodes);
            sb.EnsureInodeTracked(inode);
            sb.EnsureInodeTracked(inode);
            nodes.Add(inode);
            Assert.Equal<Inode>(nodes, sb.Inodes);
        }
    }

    [Fact]
    public void ReleaseRef_Underflow_ThrowsInStrictMode()
    {
        var strictBefore = VfsDebugTrace.StrictInvariants;
        var enabledBefore = VfsDebugTrace.Enabled;
        try
        {
            VfsDebugTrace.StrictInvariants = true;
            VfsDebugTrace.Enabled = false;

            var sb = new TestSuperBlock();
            var inode = new TestInode(100, sb);

            var ex = Assert.Throws<InvalidOperationException>(() =>
                inode.ReleaseRef(InodeRefKind.KernelInternal, "test"));
            Assert.Contains("underflow", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, inode.RefCount);
        }
        finally
        {
            VfsDebugTrace.StrictInvariants = strictBefore;
            VfsDebugTrace.Enabled = enabledBefore;
        }
    }

    [Fact]
    public void AssertDentryMembership_ThrowsAfterDetachWithoutUnbind()
    {
        var strictBefore = VfsDebugTrace.StrictInvariants;
        var enabledBefore = VfsDebugTrace.Enabled;
        try
        {
            VfsDebugTrace.StrictInvariants = true;
            VfsDebugTrace.Enabled = false;

            var sb = new TestSuperBlock();
            var parent = new Dentry(FsName.Empty, null, null, sb);
            parent.Parent = parent;
            sb.Root = parent;

            var inode = new TestInode(101, sb);
            var dentry = new Dentry(FsName.FromString("file"), inode, parent, sb);

            Assert.Contains(dentry, inode.Dentries);
            Assert.True(inode.DetachAliasDentry(dentry, "InodeInvariantTests"));
            Assert.DoesNotContain(dentry, inode.Dentries);

            Assert.Throws<InvalidOperationException>(() =>
                VfsDebugTrace.AssertDentryMembership(dentry, "InodeInvariantTests"));

            dentry.UnbindInode("InodeInvariantTests.cleanup");
        }
        finally
        {
            VfsDebugTrace.StrictInvariants = strictBefore;
            VfsDebugTrace.Enabled = enabledBefore;
        }
    }

    [Fact]
    public void RefTrace_RecordsAcquireAndReleaseRef()
    {
        var strictBefore = VfsDebugTrace.StrictInvariants;
        var enabledBefore = VfsDebugTrace.Enabled;
        try
        {
            VfsDebugTrace.StrictInvariants = true;
            VfsDebugTrace.Enabled = false;
            VfsDebugTrace.ClearRefTrace();

            var sb = new TestSuperBlock();
            var inode = new TestInode(102, sb);

            inode.AcquireRef(InodeRefKind.KernelInternal, "test");
            inode.ReleaseRef(InodeRefKind.KernelInternal, "test");

            var trace = VfsDebugTrace.SnapshotRefTrace().Where(t => t.Ino == inode.Ino).ToList();
            if (!VfsDebugTrace.CompilerEnabled)
            {
                Assert.Empty(trace);
                return;
            }

            Assert.Contains(trace,
                t => t.Operation == "Inode.AcquireRef.KernelInternal" && t.RefBefore == 0 && t.RefAfter == 1);
            Assert.Contains(trace,
                t => t.Operation == "Inode.ReleaseRef.KernelInternal" && t.RefBefore == 1 && t.RefAfter == 0);
        }
        finally
        {
            VfsDebugTrace.StrictInvariants = strictBefore;
            VfsDebugTrace.Enabled = enabledBefore;
            VfsDebugTrace.ClearRefTrace();
        }
    }

    [Fact]
    public void DecLink_Underflow_ThrowsInStrictMode()
    {
        var strictBefore = VfsDebugTrace.StrictInvariants;
        var enabledBefore = VfsDebugTrace.Enabled;
        try
        {
            VfsDebugTrace.StrictInvariants = true;
            VfsDebugTrace.Enabled = false;

            var sb = new TestSuperBlock();
            var inode = new TestInode(103, sb);
            inode.SetInitialLinkCount(0, "test");

            var ex = Assert.Throws<InvalidOperationException>(() => inode.DecLink("test"));
            Assert.Contains("underflow", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            VfsDebugTrace.StrictInvariants = strictBefore;
            VfsDebugTrace.Enabled = enabledBefore;
        }
    }

    [Fact]
    public void UnbindInode_RemovesMembershipAndKernelInternalRef()
    {
        var strictBefore = VfsDebugTrace.StrictInvariants;
        var enabledBefore = VfsDebugTrace.Enabled;
        try
        {
            VfsDebugTrace.StrictInvariants = true;
            VfsDebugTrace.Enabled = false;

            var sb = new TestSuperBlock();
            var parent = new Dentry(FsName.Empty, null, null, sb);
            parent.Parent = parent;
            sb.Root = parent;

            var inode = new TestInode(104, sb);
            var dentry = new Dentry(FsName.FromString("file"), inode, parent, sb);
            Assert.Equal(1, inode.RefCount);
            Assert.Equal(1, inode.KernelInternalRefCount);
            Assert.Contains(dentry, inode.Dentries);

            Assert.True(dentry.UnbindInode("test"));
            Assert.Null(dentry.Inode);
            Assert.DoesNotContain(dentry, inode.Dentries);
            Assert.Equal(0, inode.RefCount);
            Assert.Equal(0, inode.KernelInternalRefCount);
        }
        finally
        {
            VfsDebugTrace.StrictInvariants = strictBefore;
            VfsDebugTrace.Enabled = enabledBefore;
        }
    }

    [Fact]
    public void LinkCount_DefaultsByInodeType_WhenNotExplicit()
    {
        var sb = new TestSuperBlock();

        var fileInode = new TestInode(105, sb) { Type = InodeType.File };
        Assert.False(fileInode.HasExplicitLinkCount);
        Assert.Equal(1u, fileInode.GetLinkCountForStat());
        fileInode.IncLink("test-file");
        Assert.True(fileInode.HasExplicitLinkCount);
        Assert.Equal(2, fileInode.LinkCount);

        var dirInode = new TestInode(106, sb) { Type = InodeType.Directory };
        Assert.False(dirInode.HasExplicitLinkCount);
        Assert.Equal(2u, dirInode.GetLinkCountForStat());
        dirInode.DecLink("test-dir");
        Assert.True(dirInode.HasExplicitLinkCount);
        Assert.Equal(1, dirInode.LinkCount);
    }

    [Fact]
    public void ReleaseRef_ToZero_DoesNotEvictWithoutShrinker_WhenLinked()
    {
        var sb = new TestSuperBlock();
        var inode = new TestInode(108, sb);
        var root = new Dentry(FsName.Empty, null, null, sb);
        root.Parent = root;
        sb.Root = root;
        var alias = new Dentry(FsName.FromString("leaf"), inode, root, sb);
        Assert.True(alias.UnbindInode("test-setup"));

        inode.SetInitialLinkCount(1, "test");
        inode.AcquireRef(InodeRefKind.FileOpen, "test");

        inode.ReleaseRef(InodeRefKind.FileOpen, "test");

        Assert.Equal(0, inode.RefCount);
        Assert.False(inode.IsCacheEvicted);
        Assert.False(inode.IsFinalized);

        var evicted = VfsShrinker.EvictUnusedInodes(sb);
        Assert.Equal(1, evicted);
        Assert.True(inode.IsCacheEvicted);
    }

    [Fact]
    public void FinalizeDelete_EvictsImmediately_WhenRefAndLinkDropToZero()
    {
        var sb = new TestSuperBlock();
        var inode = new TestInode(109, sb);
        inode.SetInitialLinkCount(1, "test");
        inode.AcquireRef(InodeRefKind.FileOpen, "test");

        inode.DecLink("test");
        Assert.False(inode.IsFinalized);

        inode.ReleaseRef(InodeRefKind.FileOpen, "test");
        Assert.True(inode.IsFinalized);
        Assert.True(inode.IsCacheEvicted);
    }

    [Fact]
    public void DentryPut_Underflow_ThrowsInStrictMode()
    {
        var strictBefore = VfsDebugTrace.StrictInvariants;
        var enabledBefore = VfsDebugTrace.Enabled;
        try
        {
            VfsDebugTrace.StrictInvariants = true;
            VfsDebugTrace.Enabled = false;

            var sb = new TestSuperBlock();
            var parent = new Dentry(FsName.Empty, null, null, sb);
            parent.Parent = parent;
            sb.Root = parent;
            var dentry = new Dentry(FsName.FromString("leaf"), null, parent, sb);

            var ex = Assert.Throws<InvalidOperationException>(() => dentry.Put("test"));
            Assert.Contains("underflow", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            VfsDebugTrace.StrictInvariants = strictBefore;
            VfsDebugTrace.Enabled = enabledBefore;
        }
    }

    [Fact]
    public void DentryGetPut_TransitionsSuperblockLruMembership()
    {
        var sb = new TestSuperBlock();
        var root = new Dentry(FsName.Empty, null, null, sb);
        root.Parent = root;
        sb.Root = root;

        var dentry = new Dentry(FsName.FromString("leaf"), null, root, sb);
        root.CacheChild(dentry, "test");

        Assert.True(dentry.IsTrackedBySuperBlock);
        Assert.True(dentry.IsHashed);
        Assert.True(dentry.IsNegative);
        Assert.True(dentry.IsOnLru);
        Assert.Contains(dentry, sb.SnapshotDentryLru());

        dentry.Get("test");
        Assert.Equal(1, dentry.DentryRefCount);
        Assert.False(dentry.IsOnLru);
        Assert.DoesNotContain(dentry, sb.SnapshotDentryLru());

        dentry.Put("test");
        Assert.Equal(0, dentry.DentryRefCount);
        Assert.True(dentry.IsHashed);
        Assert.True(dentry.IsOnLru);
        Assert.Contains(dentry, sb.SnapshotDentryLru());
    }

    [Fact]
    public void DentryLru_ReacquireAndRetrackMaintainOrderAndMembership()
    {
        var sb = new TestSuperBlock();
        var root = new Dentry(FsName.Empty, null, null, sb);
        root.Parent = root;
        sb.Root = root;
        root.Get("test-root-pin");

        var first = new Dentry(FsName.FromString("first"), null, root, sb);
        var second = new Dentry(FsName.FromString("second"), null, root, sb);
        root.CacheChild(first, "test");
        root.CacheChild(second, "test");

        for (var i = 0; i < 2; i++)
        {
            first.Get("test");
            first.Put("test");
            Assert.Equal(new[] { second, first }, sb.SnapshotDentryLru());
        }

        Assert.True(root.TryUncacheChild(first.Name, "test", out _));
        first.UntrackFromSuperBlock("test");
        Assert.False(first.IsTrackedBySuperBlock);
        Assert.Equal(new[] { second }, sb.SnapshotDentryLru());

        var otherSb = new TestSuperBlock();
        var otherRoot = new Dentry(FsName.Empty, null, null, otherSb);
        otherRoot.Parent = otherRoot;
        otherSb.Root = otherRoot;
        otherRoot.Get("test-root-pin");

        first.SuperBlock = otherSb;
        otherRoot.CacheChild(first, "test");
        Assert.Equal(new[] { first }, otherSb.SnapshotDentryLru());
        first.Get("test");
        Assert.Empty(otherSb.SnapshotDentryLru());
        first.Put("test");
        Assert.Equal(new[] { first }, otherSb.SnapshotDentryLru());
        Assert.Equal(new[] { second }, sb.SnapshotDentryLru());
    }

    [Fact]
    public void DropDentryCache_ReclaimsLeafAndUntracksDentry()
    {
        var sb = new TestSuperBlock();
        var root = new Dentry(FsName.Empty, null, null, sb);
        root.Parent = root;
        sb.Root = root;
        root.Get("test-root-pin");

        var inode = new TestInode(107, sb);
        var leaf = new Dentry(FsName.FromString("leaf"), inode, root, sb);
        root.CacheChild(leaf, "test");
        Assert.True(leaf.IsHashed);
        Assert.False(leaf.IsNegative);

        var dropped = VfsShrinker.DropDentryCache(sb);

        Assert.Equal(1, dropped);
        Assert.False(root.TryGetCachedChild("leaf", out _));
        Assert.Null(leaf.Inode);
        Assert.False(leaf.IsHashed);
        Assert.True(leaf.IsNegative);
        Assert.False(leaf.IsTrackedBySuperBlock);
        Assert.DoesNotContain(leaf, sb.SnapshotDentryLru());
    }

    [Fact]
    public void TryUncacheChild_MountedChild_ThrowsInStrictMode()
    {
        var strictBefore = VfsDebugTrace.StrictInvariants;
        var enabledBefore = VfsDebugTrace.Enabled;
        try
        {
            VfsDebugTrace.StrictInvariants = true;
            VfsDebugTrace.Enabled = false;

            var sb = new TestSuperBlock();
            var root = new Dentry(FsName.Empty, null, null, sb);
            root.Parent = root;
            sb.Root = root;

            var leaf = new Dentry(FsName.FromString("leaf"), null, root, sb);
            root.CacheChild(leaf, "test");
            var mount = new Mount(sb, root, leaf);
            mount.Get();

            Assert.Throws<InvalidOperationException>(() =>
                root.TryUncacheChild("leaf", "test", out _));
            Assert.True(root.TryGetCachedChild("leaf", out var cached));
            Assert.Same(leaf, cached);
            Assert.True(leaf.IsHashed);
            mount.Put();
        }
        finally
        {
            VfsDebugTrace.StrictInvariants = strictBefore;
            VfsDebugTrace.Enabled = enabledBefore;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedMountpoint_RemainsProtectedUntilLastDetach(bool reverse)
    {
        var sb = new TestSuperBlock();
        var root = new Dentry(FsName.Empty, null, null, sb);
        root.Parent = root;
        sb.Root = root;
        var leaf = new Dentry(FsName.FromString("leaf"), new TestInode(108, sb), root, sb);
        root.CacheChild(leaf, "test");

        var firstParent = new Mount(sb, root);
        var secondParent = new Mount(sb, root);
        firstParent.Get();
        secondParent.Get();
        var first = new Mount(sb, root, leaf, firstParent);
        var second = new Mount(sb, root);
        first.Get();
        second.Get();
        second.Attach(leaf, secondParent);
        Assert.Equal(2, leaf.DentryRefCount);
        Assert.True(leaf.IsMounted);

        var removed = reverse ? second : first;
        var remaining = reverse ? first : second;
        removed.Put(); // release path also detaches
        Assert.True(leaf.IsMounted);
        Assert.Equal(1, leaf.DentryRefCount);
        Assert.Equal(0, VfsShrinker.DetachCachedSubtree(leaf));
        Assert.True(leaf.IsHashed);
        remaining.Detach();
        remaining.Detach(); // idempotent
        Assert.False(leaf.IsMounted);
        Assert.Equal(0, leaf.DentryRefCount);
        Assert.Equal(1, VfsShrinker.DetachCachedSubtree(leaf));
        Assert.False(leaf.IsHashed);
        remaining.Put();
        firstParent.Put();
        secondParent.Put();
    }

    private sealed class TestSuperBlock : SuperBlock
    {
        public TestSuperBlock() : base(null, new MemoryRuntimeContext())
        {
            Type = new FileSystemType
            {
                Name = "test",
                Factory = _ => throw new NotSupportedException("Not used in tests.")
            };
        }
    }

    private sealed class TestInode : Inode
    {
        public TestInode(ulong ino, SuperBlock sb)
        {
            Ino = ino;
            SuperBlock = sb;
            Type = InodeType.File;
            Mode = 0x1A4;
        }
    }
}
