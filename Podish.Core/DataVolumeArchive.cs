using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;

namespace Podish.Core;

/// <summary>
/// Exports an already-stopped data filesystem, independent of its root image
/// or runtime mount namespace. WriteTar callers must hold the exclusive volume lease.
/// </summary>
public static class DataVolumeArchive
{
    public static void ExportNativeSilkFs(string storeDirectory, string outputPath) =>
        ExportNative(storeDirectory, outputPath, "silkfs");

    public static void ExportNative(string storeDirectory, string outputPath, string? format = null)
    {
        var store = Path.GetFullPath(storeDirectory);
        format ??= File.Exists(Path.Combine(store, NativePersistentVolumeStorage.FileName)) ? "persistentfs" : "silkfs";
        var output = Path.GetFullPath(outputPath);
        var relative = Path.GetRelativePath(store, output);
        if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
                                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            throw new ArgumentException("Archive output must be outside the data volume store.");

        var gzip = output.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                   output.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
        if (!gzip && !output.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide a .tar, .tar.gz, or .tgz output path.");
        if (File.Exists(output))
            throw new IOException("Archive output already exists.");

        using var lease = ContainerStorageMounts.AcquireVolumeLease(store, mustExist: true, format: format);
        using var memory = new MemoryRuntimeContext();
        // Hold storage explicitly even when archive creation fails before the
        // mounted superblock obtains references. Dispose is idempotent.
        using var persistentStorage = format == "persistentfs"
            ? new NativePersistentVolumeStorage(Path.Combine(store, NativePersistentVolumeStorage.FileName), existing: true)
            : null;
        var type = new FileSystemType { Name = "silkfs", Factory = devices => new SilkFileSystem(devices, memory) };
        var superBlock = persistentStorage != null
            ? PersistentIndexedSuperBlock.Open(new DeviceNumberManager(), memory, persistentStorage)
            : type.CreateFileSystem(new DeviceNumberManager(), memory).ReadSuper(type, 0, store, null);
        var tempOutput = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        superBlock.Get(); // keep a reference until output is finalized
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var outputStream = new FileStream(tempOutput, options))
            {
                if (gzip)
                {
                    using var compressed = new GZipStream(outputStream, CompressionLevel.Optimal, leaveOpen: true);
                    WriteTar(superBlock, compressed);
                }
                else
                    WriteTar(superBlock, outputStream);
                outputStream.Flush(flushToDisk: true);
            }

            File.Move(tempOutput, output, overwrite: false);
        }
        finally
        {
            try { superBlock.Put(); }
            finally
            {
                if (File.Exists(tempOutput)) File.Delete(tempOutput);
            }
        }
    }

    public static void WriteTar(SuperBlock superBlock, Stream output)
    {
        ArgumentNullException.ThrowIfNull(superBlock);
        ArgumentNullException.ThrowIfNull(output);
        var mount = new Mount(superBlock, superBlock.Root) { Flags = LinuxConstants.MS_RDONLY };
        mount.Get();
        try
        {
            using var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
            WriteTree(writer, superBlock.Root, mount, ".", new Dictionary<ulong, string>());
        }
        finally
        {
            mount.Put();
        }
    }

    private static void WriteTree(TarWriter writer, Dentry dentry, Mount mount, string path,
        Dictionary<ulong, string> seenInodes)
    {
        var inode = dentry.Inode ?? throw new IOException($"Unresolved inode at {path}.");
        var kind = inode.Type switch
        {
            InodeType.Directory => TarEntryType.Directory,
            InodeType.File => TarEntryType.RegularFile,
            InodeType.Symlink => TarEntryType.SymbolicLink,
            InodeType.Fifo => TarEntryType.Fifo,
            InodeType.CharDev => TarEntryType.CharacterDevice,
            InodeType.BlockDev => TarEntryType.BlockDevice,
            _ => throw new NotSupportedException($"Cannot represent inode type {inode.Type} in a data-volume tar.")
        };
        string? firstPath = null;
        var isHardlink = inode.Type != InodeType.Directory && seenInodes.TryGetValue(inode.Ino, out firstPath);
        if (isHardlink)
            kind = TarEntryType.HardLink;

        var entry = new PaxTarEntry(kind, path, ExportExtendedAttributes(inode))
        {
            Mode = (UnixFileMode)(inode.Mode & 0xFFF),
            Uid = inode.Uid,
            Gid = inode.Gid,
            ModificationTime = new DateTimeOffset(inode.MTime.ToUniversalTime())
        };

        if (isHardlink)
            entry.LinkName = firstPath!;
        else if (inode.Type == InodeType.Symlink)
        {
            var rc = inode.Readlink(out byte[]? target);
            if (rc < 0 || target is not { Length: > 0 })
                throw new IOException($"Could not read symlink {path}: errno {-rc}.");
            entry.LinkName = FsEncoding.DecodeUtf8Strict(target);
        }
        else if (inode.Type is InodeType.CharDev or InodeType.BlockDev)
        {
            entry.DeviceMajor = (int)(inode.Rdev >> 8);
            entry.DeviceMinor = (int)(inode.Rdev & 0xFF);
        }

        if (kind == TarEntryType.RegularFile)
        {
            using var contents = new InodeReadStream(dentry, mount);
            entry.DataStream = contents;
            writer.WriteEntry(entry);
        }
        else
            writer.WriteEntry(entry);

        if (inode.Type != InodeType.Directory)
        {
            if (!isHardlink)
                seenInodes.Add(inode.Ino, path);
            return;
        }

        foreach (var child in inode.GetEntries().Where(e => e.Name != "." && e.Name != "..")
                     .OrderBy(e => e.Name, FsName.BytewiseComparer))
        {
            // Use the data superblock directly, not guest path walking, so
            // host shares and bind aliases never enter a volume backup.
            var childDentry = inode.Lookup(child.Name) ??
                              throw new IOException($"Missing directory entry during export: {path}.");
            var childName = FsEncoding.DecodeUtf8Strict(child.Name.Bytes);
            WriteTree(writer, childDentry, mount, path + "/" + childName, seenInodes);
        }
    }

    private static Dictionary<string, string> ExportExtendedAttributes(Inode inode)
    {
        var attrs = new Dictionary<string, string>
        {
            ["atime"] = UnixTimestamp(inode.ATime),
            ["ctime"] = UnixTimestamp(inode.CTime)
        };
        var len = inode.ListXAttr(Span<byte>.Empty);
        if (len == -(int)Errno.EOPNOTSUPP) return attrs;
        if (len < 0) throw new IOException($"Could not enumerate inode {inode.Ino} xattrs: errno {-len}.");
        if (len == 0) return attrs;
        var names = new byte[len];
        if (inode.ListXAttr(names) != len)
            throw new IOException("Extended attributes changed during stopped-volume export.");

        var start = 0;
        while (start < names.Length)
        {
            var end = Array.IndexOf(names, (byte)0, start);
            if (end <= start) throw new IOException("Invalid xattr name list.");
            var name = names.AsSpan(start, end - start);
            var valueLen = inode.GetXAttr(name, Span<byte>.Empty);
            if (valueLen < 0) throw new IOException($"Could not read inode {inode.Ino} xattr.");
            var value = new byte[valueLen];
            if (inode.GetXAttr(name, value) != valueLen)
                throw new IOException("Extended attribute value changed during archive export.");

            // libarchive PAX convention: escaped attribute name and unpadded
            // base64 value (supports binary xattrs, unlike a UTF-8 string value).
            attrs["LIBARCHIVE.xattr." + EscapeAttributeName(name)] = Convert.ToBase64String(value).TrimEnd('=');
            start = end + 1;
        }
        return attrs;
    }

    private static string EscapeAttributeName(ReadOnlySpan<byte> name)
    {
        var builder = new StringBuilder();
        foreach (var b in name)
            if (b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or
                >= (byte)'0' and <= (byte)'9' or (byte)'.' or (byte)'-' or (byte)'_' or (byte)'~')
                builder.Append((char)b);
            else
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        return builder.ToString();
    }

    private static string UnixTimestamp(DateTime time) =>
        ((decimal)(time.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond)
        .ToString(CultureInfo.InvariantCulture);

    private sealed class InodeReadStream : Stream
    {
        private readonly LinuxFile _file;
        private readonly Inode _inode;
        private readonly long _length;
        private long _position;
        private bool _disposed;

        internal InodeReadStream(Dentry dentry, Mount mount)
        {
            _inode = dentry.Inode!;
            _length = checked((long)_inode.Size);
            _file = new LinuxFile(dentry, FileFlags.O_RDONLY, mount);
            try { _inode.Open(_file); }
            catch { _file.Close(); throw; }
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length) throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var count = (int)Math.Min(buffer.Length, _length - _position);
            if (count == 0) return 0;
            var n = _inode.ReadToHost(null, _file, buffer[..count], _position);
            if (n <= 0 || n > count)
                throw new IOException($"Short or failed read during archive export of inode {_inode.Ino}: {n}.");
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(_length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return Position;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _file.Close();
            }
            base.Dispose(disposing);
        }
    }
}
