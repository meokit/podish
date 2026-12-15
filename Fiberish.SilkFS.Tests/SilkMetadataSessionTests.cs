namespace Fiberish.SilkFS.Tests;

public class SilkMetadataSessionTests
{
    [Fact]
    public void QueuedBatchesRollBackAndDrainBeforeCloseEvenWithoutPolling()
    {
        var root = Path.Combine(Path.GetTempPath(), $"silkfs-queued-{Guid.NewGuid():N}");
        try
        {
            var repo = new SilkRepository(SilkFsOptions.FromSource(root));
            repo.Initialize();
            using var session = repo.OpenMetadataSession();
            var wakes = 0;
            var caller = Environment.CurrentManagedThreadId;
            int owner = 0;
            void Wake()
            {
                owner = Environment.CurrentManagedThreadId;
                Interlocked.Increment(ref wakes);
            }

            using var invalid = new SilkMetadataStore.SilkMetadataTransaction();
            invalid.UpsertInode(2, SilkInodeKind.File, 0x1A4, 0, 0);
            invalid.UpsertDentry(1, "missing"u8, 3);
            using var rejected = session.TrySubmit(invalid, Wake);
            Assert.NotNull(rejected);
            Assert.False(session.InodeExists(2)); // synchronous FIFO barrier
            Assert.Equal(-5, rejected.Poll());

            using var valid = new SilkMetadataStore.SilkMetadataTransaction();
            valid.UpsertInode(3, SilkInodeKind.File, 0x1A4, 0, 0);
            valid.UpsertDentry(1, "saved"u8, 3);
            using var saved = session.TrySubmit(valid, Wake);
            Assert.NotNull(saved);
            session.Dispose();
            Assert.Equal(2, Volatile.Read(ref wakes));
            Assert.NotEqual(caller, owner);
            saved.Dispose(); // waiter gone after commit
            using var reopened = repo.OpenMetadataSession();
            Assert.Equal(3, reopened.LookupDentry(1, "saved"u8));
            Assert.Null(reopened.LookupDentry(1, "missing"u8));
            Assert.False(reopened.InodeExists(2));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Transaction_RollsBackOnCallbackOrConstraintFailureAndCopiesInputBytes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"silkfs-transaction-{Guid.NewGuid():N}");
        try
        {
            var repo = new SilkRepository(SilkFsOptions.FromSource(root));
            repo.Initialize();
            using var session = repo.OpenMetadataSession();
            const long ino = 2;
            Assert.Throws<OperationCanceledException>(() => session.ExecuteTransaction(tx =>
            {
                tx.UpsertInode(ino, SilkInodeKind.File, 0x1A4, 0, 0);
                throw new OperationCanceledException();
            }));
            Assert.False(session.InodeExists(ino));

            // The dentry references a nonexistent inode. Even the earlier
            // successful command must roll back when Rust rejects the batch.
            Assert.Throws<InvalidOperationException>(() => session.ExecuteTransaction(tx =>
            {
                tx.UpsertInode(ino, SilkInodeKind.File, 0x1A4, 0, 0);
                tx.UpsertDentry(1, "missing"u8, ino + 1);
            }));
            Assert.False(session.InodeExists(ino));
            Assert.Null(session.LookupDentry(1, "missing"u8));

            session.ExecuteTransaction(tx =>
            {
                tx.UpsertInode(ino, SilkInodeKind.File, 0x1A4, 0, 0, size: 2);
                byte[] scratch = [0xff, 0x61];
                tx.UpsertDentry(1, scratch, ino);
                scratch[0] = 0;
                tx.SetInlineData(ino, scratch);
                Array.Clear(scratch);
            });
            Assert.Equal(ino, session.LookupDentry(1, new byte[] { 0xff, 0x61 }));
            Assert.Equal(new byte[] { 0, 0x61 }, session.GetInlineData(ino));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void BridgePreservesWideFieldsEmptyBlobsAndRawNames()
    {
        var root = Path.Combine(Path.GetTempPath(), $"silkfs-wire-{Guid.NewGuid():N}");
        try
        {
            var repo = new SilkRepository(SilkFsOptions.FromSource(root));
            repo.Initialize();
            using var session = repo.OpenMetadataSession();
            const long ino = (1L << 34) + 37;
            const long size = (1L << 33) + 13;
            const long time = 1_600_000_000_000_000_000;
            var name = new byte[] { 0xff, 0x61 };
            session.ExecuteTransaction(tx =>
            {
                tx.UpsertInode(ino, SilkInodeKind.File, 0x1a4, 42, 71, 1, uint.MaxValue,
                    size, time, time + 1, time + 2);
                tx.UpsertDentry(1, name, ino);
            });

            var expected = new SilkInodeRecord(ino, SilkInodeKind.File, 0x1a4, 42, 71, 1,
                uint.MaxValue, size, time, time + 1, time + 2);
            Assert.Equal(expected, session.GetInode(ino));
            Assert.Contains(expected, session.ListInodes());
            Assert.Equal(ino, session.InodeHighWater);
            var entry = Assert.Single(session.ListDentriesByParent(1));
            Assert.Equal(ino, entry.Ino);
            Assert.Equal(name, entry.Name);
            Assert.Null(session.GetXAttr(ino, name));
            session.SetXAttr(ino, name, []);
            Assert.Empty(session.GetXAttr(ino, name)!);
            Assert.Empty(Assert.Single(session.ListXAttrs(ino)).Value);
            session.RemoveXAttr(ino, name);
            Assert.Null(session.GetXAttr(ino, name));

            session.UpdateInlinePayload(ino, [], 0);
            Assert.Empty(session.GetInlineData(ino)!);
            session.UpdateInlinePayload(ino, null, size);
            Assert.Null(session.GetInlineData(ino));
            session.ExecuteTransaction(tx =>
            {
                tx.RemoveDentry(1, name);
                tx.SetLinkCount(ino, 0);
            });
            Assert.Equal(ino, Assert.Single(session.ListOrphanInodes()));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Dispose_ClosesRustSessionAndItsStatementCacheBeforeFinalization()
    {
        var root = Path.Combine(Path.GetTempPath(), $"silkfs-session-{Guid.NewGuid():N}");
        try
        {
            var repo = new SilkRepository(SilkFsOptions.FromSource(root));
            repo.Initialize();

            // The native session owns the cached statements and the connection together.
            var session = repo.OpenMetadataSession();
            var handle = session.Handle;
            using (session)
            {
                Assert.False(handle.IsClosed);
                Assert.NotNull(session.GetInode(SilkMetadataStore.RootInode));
            }

            Assert.True(handle.IsClosed);
            Assert.Throws<ObjectDisposedException>(() => session.GetInode(SilkMetadataStore.RootInode));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.True(handle.IsClosed);

            using var reopened = repo.OpenMetadataSession();
            Assert.NotNull(reopened.GetInode(SilkMetadataStore.RootInode));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
