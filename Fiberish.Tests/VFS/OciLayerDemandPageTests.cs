#if FIBER_AARCH64_SMP
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.VFS;

public sealed class OciLayerDemandPageTests
{
    private const int PageSize = LinuxConstants.PageSize;

    [Fact]
    public unsafe void DemandFillPublishesOnePageAndClearsTheFileTail()
    {
        using var context = new MemoryRuntimeContext();
        var data = new byte[PageSize + 37];
        Array.Fill(data, (byte)0x6f);
        var provider = new IndexedContent(data);
        var inode = Mount(context, provider);
        var allocated = context.GetAllocationClassStats().Sum(stat => stat.AllocatedPages);

        var first = GetPage(inode, 0, PageSize);
        var tail = GetPage(inode, 1, 37);
        var tailBytes = new ReadOnlySpan<byte>((void*)tail, PageSize);
        Assert.Equal(data.AsSpan(0, PageSize).ToArray(), new ReadOnlySpan<byte>((void*)first, PageSize).ToArray());
        Assert.Equal(data.AsSpan(PageSize).ToArray(), tailBytes[..37].ToArray());
        Assert.All(tailBytes[37..].ToArray(), value => Assert.Equal((byte)0, value));
        Assert.Equal(new long[] { 0, PageSize }, provider.Offsets);
        Assert.Equal(first, GetPage(inode, 0, PageSize));
        Assert.Equal(tail, GetPage(inode, 1, 37));
        Assert.Equal(2, provider.Offsets.Count);
        Assert.Equal(allocated + 2, context.GetAllocationClassStats().Sum(stat => stat.AllocatedPages));
    }

    [Fact]
    public void ShortReadRetriesAndLeavesNoResidentPage()
    {
        using var context = new MemoryRuntimeContext();
        var provider = new IndexedContent(new byte[PageSize]) { ShortRead = true };
        var inode = Mount(context, provider);
        var livePages = context.BackingPagePool.GetAllocatedPageCount();

        var page = inode.AcquireMappingPage(null, 0, 0, PageCacheAccessMode.Read, PageSize, out var error);

        Assert.Equal(IntPtr.Zero, page);
        Assert.Equal(-(int)Errno.EIO, error);
        Assert.False(inode.HasResidentMappingPage(0));
        Assert.Equal(new long[] { 0, 0 }, provider.Offsets);
        Assert.Equal(livePages, context.BackingPagePool.GetAllocatedPageCount());
    }

    [Fact]
    public void ConfiguredReadAheadPopulatesTheAdjacentPage()
    {
        using var context = new MemoryRuntimeContext();
        var provider = new IndexedContent(new byte[2 * PageSize]);
        var inode = Mount(context, provider, readAheadBytes: 2 * PageSize);

        GetPage(inode, 0, PageSize);

        Assert.Equal(new long[] { 0, PageSize }, provider.Offsets);
        Assert.True(inode.HasResidentMappingPage(1));
        GetPage(inode, 1, PageSize);
        Assert.Equal(2, provider.Offsets.Count);
    }

    [Fact]
    public unsafe void PartialPrefillPreservesTheCompleteCachePage()
    {
        using var context = new MemoryRuntimeContext();
        var data = new byte[PageSize];
        data[^1] = 0xc4;
        var provider = new IndexedContent(data);
        var inode = Mount(context, provider);

        var page = GetPage(inode, 0, 7);

        Assert.Equal((byte)0xc4, new ReadOnlySpan<byte>((void*)page, PageSize)[^1]);
        Assert.Equal(page, GetPage(inode, 0, PageSize));
        Assert.Single(provider.Offsets);
    }

    private static IntPtr GetPage(LayerInode inode, uint index, int length)
    {
        var page = inode.AcquireMappingPage(null, index, (long)index * PageSize, PageCacheAccessMode.Read, length,
            out var error);
        Assert.Equal(0, error);
        Assert.NotEqual(IntPtr.Zero, page);
        return page;
    }

    private static LayerInode Mount(MemoryRuntimeContext context, IndexedContent provider, int readAheadBytes = 0)
    {
        var index = new LayerIndex();
        index.AddEntry(new LayerIndexEntry("/asset", InodeType.File, 0x124, Size: (ulong)provider.Length,
            DataOffset: 512, BlobDigest: "test-layer"));
        var fs = new LayerFileSystem(memoryContext: context);
        var sb = fs.ReadSuper(new FileSystemType { Name = "layerfs" }, 0, "immutable-test",
            new LayerMountOptions { Index = index, ContentProvider = provider, MinimumReadAheadBytes = readAheadBytes });
        return Assert.IsType<LayerInode>(sb.Root.Inode!.Lookup("asset")!.Inode);
    }

    private sealed class IndexedContent(byte[] data) : ILayerContentProvider
    {
        public bool ShortRead { get; init; }
        public int Length => data.Length;
        public List<long> Offsets { get; } = [];

        public bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead)
        {
            Offsets.Add(offset);
            bytesRead = Math.Min(buffer.Length, data.Length - (int)offset);
            if (ShortRead) bytesRead--;
            data.AsSpan((int)offset, bytesRead).CopyTo(buffer);
            return true;
        }
    }
}
#endif
