using System.Buffers;
using System.Text;
using System.Text.Json.Serialization;

using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;

namespace Fiberish.VFS;

public class LayerFileSystem : FileSystem
{
    public LayerFileSystem(DeviceNumberManager? devManager = null, MemoryRuntimeContext? memoryContext = null)
        : base(devManager, memoryContext)
    {
        Name = "layerfs";
    }

    public override SuperBlock ReadSuper(FileSystemType fsType, int flags, string devName, object? data)
    {
        if (data is not LayerMountOptions options)
            throw new ArgumentException("LayerFS requires LayerMountOptions in data");

        var index = options.Index;
        if (index == null)
        {
            if (options.Root == null)
                throw new ArgumentException(
                    "LayerFS requires either LayerMountOptions.Index or LayerMountOptions.Root");
            index = LayerIndex.FromNodeTree(options.Root);
        }

        var contentProvider = options.ContentProvider ?? new InMemoryLayerContentProvider();
        var sb = new LayerSuperBlock(fsType, index, contentProvider, DevManager, MemoryContext,
            options.MinimumReadAheadBytes);
        sb.Root = new Dentry(FsName.Empty, sb.GetOrCreateInode("/"), null, sb);
        sb.Root.Parent = sb.Root;
        return sb;
    }
}

public class LayerMountOptions
{
    public LayerNode? Root { get; init; }
    public LayerIndex? Index { get; init; }
    public ILayerContentProvider? ContentProvider { get; init; }
    public int MinimumReadAheadBytes { get; init; }
}

public interface ILayerContentProvider
{
    bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead);
}

public interface IAsyncLayerContentProvider : ILayerContentProvider
{
    ValueTask<int> ReadAsync(LayerIndexEntry entry, long offset, Memory<byte> buffer, FiberTask task, bool noWait);
}

public sealed class InMemoryLayerContentProvider : ILayerContentProvider
{
    public bool TryRead(LayerIndexEntry entry, long offset, Span<byte> buffer, out int bytesRead)
    {
        bytesRead = 0;
        if (entry.Type != InodeType.File) return true;
        if (entry.InlineData == null) return false;
        if (offset >= entry.InlineData.Length) return true;

        var remaining = entry.InlineData.Length - (int)offset;
        var toCopy = Math.Min(buffer.Length, remaining);
        entry.InlineData.AsSpan((int)offset, toCopy).CopyTo(buffer);
        bytesRead = toCopy;
        return true;
    }
}

public sealed class LayerIndex
{
    private readonly Dictionary<string, List<LayerDirectoryChild>> _children = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _childPathsByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FsNameMap<string>> _childrenByBytes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LayerIndexEntry> _entries = new(StringComparer.Ordinal);

    public LayerIndex()
    {
        AddEntry(new LayerIndexEntry("/", InodeType.Directory, 0x1ED)); // 0755
    }

    public IReadOnlyDictionary<string, LayerIndexEntry> Entries => _entries;

    public void AddEntry(LayerIndexEntry entry)
    {
        var normalizedPath = NormalizePath(entry.Path);
        ValidateUtf8Representable(normalizedPath, nameof(entry.Path));
        var encodedSymlinkTarget = entry.Type == InodeType.Symlink
            ? EncodeUtf8Strict(entry.SymlinkTarget, nameof(entry.SymlinkTarget))
            : null;
        var childName = normalizedPath == "/"
            ? FsName.Empty
            : FsName.FromOwnedBytes(EncodeUtf8Strict(GetBaseName(normalizedPath), nameof(entry.Path)));
        var normalizedEntry = entry with
        {
            Path = normalizedPath,
            Name = childName,
            EncodedSymlinkTarget = encodedSymlinkTarget
        };
        _entries[normalizedPath] = normalizedEntry;

        if (normalizedEntry.Type == InodeType.Directory)
        {
            _childPathsByName.TryAdd(normalizedPath, new Dictionary<string, string>(StringComparer.Ordinal));
            _children.TryAdd(normalizedPath, []);
            _childrenByBytes.TryAdd(normalizedPath, new FsNameMap<string>());
        }

        if (normalizedPath == "/") return;

        var parentPath = GetParentPath(normalizedPath);
        EnsureDirectory(parentPath);
        var childNameString = GetBaseName(normalizedPath);
        _childPathsByName[parentPath][childNameString] = normalizedPath;
        _childrenByBytes[parentPath].Set(childName, normalizedPath);

        var parentChildren = _children[parentPath];
        var child = new LayerDirectoryChild(childName, normalizedPath);
        for (var i = 0; i < parentChildren.Count; i++)
            if (parentChildren[i].Name == childName)
            {
                parentChildren[i] = child;
                return;
            }

        parentChildren.Add(child);
    }

    public bool TryGetEntry(string path, out LayerIndexEntry entry)
    {
        return _entries.TryGetValue(NormalizePath(path), out entry!);
    }

    public bool TryGetChildPath(string parentPath, string name, out string childPath)
    {
        childPath = string.Empty;
        var p = NormalizePath(parentPath);
        if (!_childPathsByName.TryGetValue(p, out var map)) return false;
        return map.TryGetValue(name, out childPath!);
    }

    public bool TryGetChildPath(string parentPath, ReadOnlySpan<byte> name, out string childPath)
    {
        childPath = string.Empty;
        var p = NormalizePath(parentPath);
        if (!_childrenByBytes.TryGetValue(p, out var map)) return false;
        return map.TryGetValue(name, out childPath!);
    }

    public IReadOnlyList<LayerDirectoryChild> GetChildren(string parentPath)
    {
        var p = NormalizePath(parentPath);
        if (!_children.TryGetValue(p, out var children)) return Array.Empty<LayerDirectoryChild>();
        return children;
    }

    public static LayerIndex FromNodeTree(LayerNode root)
    {
        var index = new LayerIndex();
        index.AddFromNode(root, "/");
        return index;
    }

    private void AddFromNode(LayerNode node, string path)
    {
        var entry = new LayerIndexEntry(
            path,
            node.Type,
            node.Mode,
            node.Uid,
            node.Gid,
            node.Size,
            node.SymlinkTarget,
            node.MTime,
            node.ATime,
            node.CTime,
            node.Content);
        AddEntry(entry);

        if (node.Type != InodeType.Directory || node.Children == null) return;
        foreach (var child in node.Children.Values)
            AddFromNode(child, path == "/" ? "/" + child.Name : path + "/" + child.Name);
    }

    private void EnsureDirectory(string path)
    {
        var p = NormalizePath(path);
        if (_entries.TryGetValue(p, out var existing))
        {
            if (existing.Type != InodeType.Directory)
                throw new InvalidOperationException($"Path '{p}' already exists and is not a directory");
            _childPathsByName.TryAdd(p, new Dictionary<string, string>(StringComparer.Ordinal));
            _children.TryAdd(p, []);
            _childrenByBytes.TryAdd(p, new FsNameMap<string>());
            return;
        }

        AddEntry(new LayerIndexEntry(p, InodeType.Directory, 0x1ED));
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var p = path.Replace('\\', '/');
        if (!p.StartsWith('/')) p = "/" + p;
        while (p.Contains("//", StringComparison.Ordinal)) p = p.Replace("//", "/", StringComparison.Ordinal);
        if (p.Length > 1 && p.EndsWith('/')) p = p.TrimEnd('/');
        return p;
    }

    private static string GetParentPath(string path)
    {
        if (path == "/") return "/";
        var lastSlash = path.LastIndexOf('/');
        if (lastSlash <= 0) return "/";
        return path[..lastSlash];
    }

    private static string GetBaseName(string path)
    {
        if (path == "/") return "/";
        var lastSlash = path.LastIndexOf('/');
        return lastSlash < 0 ? path : path[(lastSlash + 1)..];
    }

    private static void ValidateUtf8Representable(string value, string paramName)
    {
        if (!FsEncoding.TryEncodeUtf8(value, out _))
            throw new ArgumentException("Layerfs adapter only accepts UTF-8 representable strings.", paramName);
    }

    private static byte[] EncodeUtf8Strict(string value, string paramName)
    {
        try
        {
            return FsEncoding.EncodeUtf8Strict(value);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException("Layerfs adapter only accepts UTF-8 representable strings.", paramName, ex);
        }
    }
}

public readonly record struct LayerDirectoryChild(FsName Name, string Path);

public sealed record LayerIndexEntry(
    string Path,
    InodeType Type,
    int Mode,
    int Uid = 0,
    int Gid = 0,
    ulong Size = 0,
    string SymlinkTarget = "",
    DateTime? MTime = null,
    DateTime? ATime = null,
    DateTime? CTime = null,
    byte[]? InlineData = null,
    long DataOffset = -1,
    string BlobDigest = "",
    [property: JsonIgnore] FsName Name = default,
    byte[]? EncodedSymlinkTarget = null);

public class LayerSuperBlock : SuperBlock
{
    private readonly Dictionary<string, ulong> _inoByPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LayerInode> _inodeByPath = new(StringComparer.Ordinal);
    private readonly ulong _logicalBlocks;

    public LayerSuperBlock(FileSystemType fsType, LayerIndex index, ILayerContentProvider contentProvider,
        DeviceNumberManager? devManager = null, MemoryRuntimeContext? memoryContext = null,
        int minimumReadAheadBytes = 0) : base(devManager, memoryContext ?? new MemoryRuntimeContext())
    {
        Type = fsType;
        Index = index;
        ContentProvider = contentProvider;
        MinimumReadAheadBytes = Math.Max(0, minimumReadAheadBytes);
        foreach (var path in Index.Entries.Keys.OrderBy(static p => p, StringComparer.Ordinal))
        {
            _inoByPath[path] = (ulong)(_inoByPath.Count + 1);
            var entry = Index.Entries[path];
            if (entry.Type != InodeType.File) continue;
            var blocks = entry.Size / LinuxConstants.PageSize +
                         (entry.Size % LinuxConstants.PageSize == 0 ? 0UL : 1UL);
            _logicalBlocks = blocks > ulong.MaxValue - _logicalBlocks
                ? ulong.MaxValue : _logicalBlocks + blocks;
        }
    }

    public LayerIndex Index { get; }
    public ILayerContentProvider ContentProvider { get; }
    public int MinimumReadAheadBytes { get; }

    // The indexed image has no writable backing. Report logical occupied
    // file blocks, not capacity of the host cache or another mounted volume.
    public override FileSystemCapacity GetCapacity() => new(_logicalBlocks, 0, 0);

    public LayerInode GetOrCreateInode(string path)
    {
        var normalized = path.StartsWith('/') ? path : "/" + path;
        if (_inodeByPath.TryGetValue(normalized, out var inode))
        {
            if (!inode.IsCacheEvicted && !inode.IsFinalized)
                return inode;
            _inodeByPath.Remove(normalized);
        }

        if (!Index.TryGetEntry(normalized, out var entry))
            throw new InvalidOperationException($"Layer index entry not found: {normalized}");
        if (!_inoByPath.TryGetValue(normalized, out var ino))
            throw new InvalidOperationException($"Layer inode number missing: {normalized}");

        inode = new LayerInode(this, normalized, entry, ino);
        _inodeByPath[normalized] = inode;
        return inode;
    }

    public ulong GetStableIno(string path)
    {
        var normalized = path.StartsWith('/') ? path : "/" + path;
        if (!_inoByPath.TryGetValue(normalized, out var ino))
            throw new InvalidOperationException($"Layer inode number missing: {normalized}");
        return ino;
    }

    internal void UnregisterInode(string path, LayerInode inode)
    {
        var normalized = path.StartsWith('/') ? path : "/" + path;
        if (_inodeByPath.TryGetValue(normalized, out var existing) && ReferenceEquals(existing, inode))
            _inodeByPath.Remove(normalized);
    }
}

public sealed class LayerNode
{
    private LayerNode(string name, InodeType type, int mode)
    {
        Name = name;
        Type = type;
        Mode = mode;
        Children = type == InodeType.Directory
            ? new Dictionary<string, LayerNode>(StringComparer.Ordinal)
            : null;
    }

    public string Name { get; }
    public InodeType Type { get; }
    public int Mode { get; }
    public int Uid { get; init; }
    public int Gid { get; init; }
    public DateTime MTime { get; init; } = DateTime.UnixEpoch;
    public DateTime ATime { get; init; } = DateTime.UnixEpoch;
    public DateTime CTime { get; init; } = DateTime.UnixEpoch;
    public byte[] Content { get; init; } = [];
    public string SymlinkTarget { get; init; } = string.Empty;
    public Dictionary<string, LayerNode>? Children { get; }
    public ulong Size => (ulong)(Type == InodeType.File ? Content.Length : 0);

    public static LayerNode Directory(string name, int mode = 0x1ED)
    {
        ValidateUtf8Representable(name, nameof(name));
        return new LayerNode(name, InodeType.Directory, mode);
    }

    public static LayerNode File(string name, byte[] content, int mode = 0x1A4)
    {
        ValidateUtf8Representable(name, nameof(name));
        return new LayerNode(name, InodeType.File, mode) { Content = content };
    }

    public static LayerNode Symlink(string name, string target, int mode = 0x1FF)
    {
        ValidateUtf8Representable(name, nameof(name));
        ValidateUtf8Representable(target, nameof(target));
        return new LayerNode(name, InodeType.Symlink, mode) { SymlinkTarget = target };
    }

    public LayerNode AddChild(LayerNode child)
    {
        if (Children == null) throw new InvalidOperationException("Only directories can have children");
        Children[child.Name] = child;
        return this;
    }

    private static void ValidateUtf8Representable(string value, string paramName)
    {
        if (!FsEncoding.TryEncodeUtf8(value, out _))
            throw new ArgumentException("Layerfs adapter only accepts UTF-8 representable strings.", paramName);
    }
}

public class LayerInode : MappingBackedInode
{
    private readonly LayerIndexEntry _entry;
    private readonly string _path;
    private List<DirectoryEntry>? _cachedEntries;

    public LayerInode(LayerSuperBlock sb, string path, LayerIndexEntry entry, ulong ino)
    {
        SuperBlock = sb;
        _path = path;
        _entry = entry;
        Ino = ino;
        Type = entry.Type;
        Mode = entry.Mode;
        Uid = entry.Uid;
        Gid = entry.Gid;
        Size = entry.Size;
        MTime = entry.MTime ?? DateTime.UnixEpoch;
        ATime = entry.ATime ?? DateTime.UnixEpoch;
        CTime = entry.CTime ?? DateTime.UnixEpoch;
        SetInitialLinkCount(ComputeInitialLinkCount(sb, path, entry), "LayerInode.ctor");
    }

    internal string CheckpointPath => _path;

    public override bool SupportsMmap => _entry.Type == InodeType.File;

    public override Dentry? Lookup(string name)
    {
        if (_entry.Type != InodeType.Directory) return null;

        var sb = (LayerSuperBlock)SuperBlock;
        if (!sb.Index.TryGetChildPath(_path, name, out var childPath)) return null;

        var parentDentry = Dentries.Count > 0 ? Dentries[0] : null;
        var childEntry = sb.Index.Entries[childPath];
        return new Dentry(childEntry.Name, sb.GetOrCreateInode(childPath), parentDentry, SuperBlock);
    }

    public override Dentry? Lookup(ReadOnlySpan<byte> name)
    {
        if (_entry.Type != InodeType.Directory) return null;

        var sb = (LayerSuperBlock)SuperBlock;
        if (!sb.Index.TryGetChildPath(_path, name, out var childPath))
        {
            SetLookupFailureError(-(int)Errno.ENOENT);
            return null;
        }

        var parentDentry = Dentries.Count > 0 ? Dentries[0] : null;
        return new Dentry(sb.Index.Entries[childPath].Name, sb.GetOrCreateInode(childPath), parentDentry, SuperBlock);
    }

    private static int ComputeInitialLinkCount(LayerSuperBlock sb, string path, LayerIndexEntry entry)
    {
        if (entry.Type != InodeType.Directory)
            return 1;

        var childDirCount = 0;
        foreach (var child in sb.Index.GetChildren(path))
        {
            if (!sb.Index.TryGetEntry(child.Path, out var childEntry)) continue;
            if (childEntry.Type == InodeType.Directory)
                childDirCount++;
        }

        return 2 + childDirCount;
    }

    public override int ReadToHost(FiberTask? task, LinuxFile linuxFile, Span<byte> buffer,
        long offset)
    {
        _ = task;
        if (offset < 0) return -(int)Errno.EINVAL;
        if (_entry.Type != InodeType.File) return 0;
        return ReadWithPageCache(linuxFile, buffer, offset);
    }

#if FIBER_AARCH64_SMP
    internal bool TryReadResident(long offset, Span<byte> destination, out int count)
    {
        count = 0;
        if (offset < 0) return false;
        var remaining = (long)_entry.Size - offset;
        if (remaining <= 0) return true;
        var wanted = (int)Math.Min(destination.Length, remaining);

        var sb = (LayerSuperBlock)SuperBlock;
        if (sb.ContentProvider is InMemoryLayerContentProvider inline)
            return inline.TryRead(_entry, offset, destination[..wanted], out count);

        // Cache misses defer the entire call before committing the guest copy or
        // file position. An OCI content provider may perform blocking host I/O.
        var pages = Mapping?.Pages;
        if (pages == null) return false;
        for (var copied = 0; copied < wanted;)
        {
            var position = offset + copied;
            var index = (ulong)position / LinuxConstants.PageSize;
            if (index > uint.MaxValue) return false;
            var inPage = (int)(position & LinuxConstants.PageOffsetMask);
            var chunk = Math.Min(LinuxConstants.PageSize - inPage, wanted - copied);
            if (!pages.TryCopyImmutableResidentPage((uint)index, inPage, destination.Slice(copied, chunk))) return false;
            copied += chunk;
        }
        count = wanted;
        return true;
    }
#endif

    public override bool SupportsAsyncRead => ((LayerSuperBlock)SuperBlock).ContentProvider is IAsyncLayerContentProvider;
    public override bool SupportsAsyncMappingRead => SupportsAsyncRead;

    public override ValueTask<int> ReadToHostAsync(FiberTask? task, LinuxFile? file, Memory<byte> buffer, long offset,
        bool noWait = false)
    {
        return task != null && ((LayerSuperBlock)SuperBlock).ContentProvider is IAsyncLayerContentProvider provider
            ? provider.ReadAsync(_entry, offset, buffer, task, noWait)
            : base.ReadToHostAsync(task, file, buffer, offset, noWait);
    }

    public override int Readlink(out string? target)
    {
        if (_entry.Type != InodeType.Symlink)
        {
            target = null;
            return -(int)Errno.EINVAL;
        }

        target = _entry.SymlinkTarget;
        return 0;
    }

    public override int Readlink(out byte[]? target)
    {
        if (_entry.Type != InodeType.Symlink)
        {
            target = null;
            return -(int)Errno.EINVAL;
        }

        target = _entry.EncodedSymlinkTarget;
        return 0;
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile linuxFile,
        ReadOnlySpan<byte> buffer, long offset)
    {
        _ = task;
        return -(int)Errno.EROFS;
    }

#if FIBER_AARCH64_SMP
    protected override bool TryPopulateMappingPage(LinuxFile? linuxFile, uint pageIndex, long fileOffset,
        int prefillLength, Span<byte> pageBuffer, out int error)
    {
        if (GetType() != typeof(LayerInode) || _entry.Type != InodeType.File ||
            _entry.DataOffset < 0 || string.IsNullOrWhiteSpace(_entry.BlobDigest) ||
            ((LayerSuperBlock)SuperBlock).MinimumReadAheadBytes > LinuxConstants.PageSize ||
            fileOffset != (long)pageIndex * LinuxConstants.PageSize ||
            prefillLength <= 0 || prefillLength > pageBuffer.Length ||
            prefillLength != Math.Min(LinuxConstants.PageSize, (long)_entry.Size - fileOffset))
            return base.TryPopulateMappingPage(linuxFile, pageIndex, fileOffset, prefillLength, pageBuffer, out error);

        // This page is already reserved for the address space. Read into it
        // directly and let the caller publish its completed backing once.
        pageBuffer.Clear();
        if (TryReadBackingContent(fileOffset, pageBuffer[..prefillLength], requireFullRead: true, out _))
        {
            error = 0;
            return true;
        }

        // The ordinary page-fill path retries a failed initial read once.
        pageBuffer.Clear();
        var read = TryReadBackingContent(fileOffset, pageBuffer[..prefillLength], requireFullRead: true, out _);
        error = read ? 0 : -(int)Errno.EIO;
        return read;
    }
#endif

    protected override int AopsReadPage(LinuxFile? linuxFile, PageIoRequest request, Span<byte> pageBuffer)
    {
        if (request.Length < 0 || request.Length > pageBuffer.Length)
            return -(int)Errno.EINVAL;
        pageBuffer.Clear();
        if (request.Length == 0) return 0;
        if (_entry.Type != InodeType.File) return 0;

        if (Mapping != null)
        {
            PopulatePageCacheWindow(request.PageIndex, GetMinimumReadAheadPageCount());

            var pagePtr = Mapping.PeekPage((uint)request.PageIndex);
            if (pagePtr != IntPtr.Zero)
            {
                unsafe
                {
                    var src = new ReadOnlySpan<byte>((void*)pagePtr, LinuxConstants.PageSize);
                    src[..request.Length].CopyTo(pageBuffer);
                }

                return 0;
            }
        }

        return TryReadBackingContent(request.FileOffset, pageBuffer[..request.Length], requireFullRead: true,
            out _)
            ? 0
            : -(int)Errno.EIO;
    }

    protected override int AopsReadahead(LinuxFile? linuxFile, ReadaheadRequest request)
    {
        if (_entry.Type != InodeType.File || request.PageCount <= 0 || Mapping == null) return 0;

        PopulatePageCacheWindow(request.StartPageIndex, Math.Max(request.PageCount, GetMinimumReadAheadPageCount()));

        return 0;
    }

    private int GetMinimumReadAheadPageCount()
    {
        var minimumBytes = ((LayerSuperBlock)SuperBlock).MinimumReadAheadBytes;
        if (minimumBytes <= 0)
            return 1;

        return Math.Max(1, (minimumBytes + LinuxConstants.PageSize - 1) / LinuxConstants.PageSize);
    }

    private void PopulatePageCacheWindow(long startPageIndex, int pageCount)
    {
        if (pageCount <= 0 || Mapping == null)
            return;

        var maxPageCount = (int)(((long)Size + LinuxConstants.PageSize - 1) / LinuxConstants.PageSize);
        if (maxPageCount <= 0 || startPageIndex >= maxPageCount)
            return;

        var page = ArrayPool<byte>.Shared.Rent(LinuxConstants.PageSize);
        try
        {
            var endPageIndex = Math.Min(startPageIndex + pageCount, maxPageCount);
            for (var pageIndex = startPageIndex; pageIndex < endPageIndex; pageIndex++)
            {
                if (Mapping.PeekPage((uint)pageIndex) != IntPtr.Zero) continue;

                var ptr = Mapping.GetOrCreatePage((uint)pageIndex, p =>
                {
                    page.AsSpan().Clear();
                    var fileOffset = pageIndex * LinuxConstants.PageSize;
                    if (!TryReadBackingContent(fileOffset, page, requireFullRead: true, out var readLen))
                        return false;
                    unsafe
                    {
                        var dst = new Span<byte>((void*)p, LinuxConstants.PageSize);
                        dst.Clear();
                        if (readLen > 0) page.AsSpan(0, readLen).CopyTo(dst);
                    }

                    return true;
                }, out _, true, AllocationClass.Readahead);

                if (ptr == IntPtr.Zero)
                    return;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(page, clearArray: true);
        }
    }

    protected override int AopsWritePage(LinuxFile? linuxFile, PageIoRequest request, ReadOnlySpan<byte> pageBuffer,
        bool sync)
    {
        return -(int)Errno.EROFS;
    }

    protected override int AopsWritePages(LinuxFile? linuxFile, WritePagesRequest request)
    {
        return -(int)Errno.EROFS;
    }

    protected override int AopsSetPageDirty(long pageIndex)
    {
        return -(int)Errno.EROFS;
    }

    public override int Truncate(long length)
    {
        return -(int)Errno.EROFS;
    }

    public override List<DirectoryEntry> GetEntries()
    {
        if (_entry.Type != InodeType.Directory) return [];
        if (_cachedEntries != null) return _cachedEntries;

        var sb = (LayerSuperBlock)SuperBlock;
        var children = sb.Index.GetChildren(_path);
        var entries = new List<DirectoryEntry>(children.Count);
        foreach (var child in children)
        {
            if (!sb.Index.TryGetEntry(child.Path, out var childEntry)) continue;
            entries.Add(new DirectoryEntry
            {
                Name = child.Name,
                Ino = sb.GetStableIno(child.Path),
                Type = childEntry.Type
            });
        }

        _cachedEntries = entries;
        return entries;
    }

    protected override void OnEvictCache()
    {
        ((LayerSuperBlock)SuperBlock).UnregisterInode(_path, this);
        base.OnEvictCache();
    }

    protected override void OnFinalizeDelete()
    {
        ((LayerSuperBlock)SuperBlock).UnregisterInode(_path, this);
        base.OnFinalizeDelete();
    }

    protected internal override int BackendRead(LinuxFile? linuxFile, Span<byte> buffer, long offset)
    {
        return TryReadBackingContent(offset, buffer, requireFullRead: false, out var n) ? n : -(int)Errno.EIO;
    }

    private bool TryReadBackingContent(long offset, Span<byte> buffer, bool requireFullRead, out int bytesRead)
    {
        bytesRead = 0;
        if (_entry.Type != InodeType.File || buffer.Length == 0)
            return true;
        if (offset < 0)
            return false;

        var remaining = (long)_entry.Size - offset;
        if (remaining <= 0)
            return true;

        var expected = (int)Math.Min(buffer.Length, remaining);
        var sb = (LayerSuperBlock)SuperBlock;
        if (!sb.ContentProvider.TryRead(_entry, offset, buffer[..expected], out bytesRead))
            return false;
        if ((uint)bytesRead > (uint)expected)
            return false;

        return !requireFullRead || bytesRead == expected;
    }
}
