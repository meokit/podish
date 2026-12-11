using Fiberish.Native;
using Fiberish.VFS;

namespace Podish.Core;

/// <summary>Explicit stopped Linux-volume file import into a dedicated inbox.
/// This is not an Android app-private-data or package installation API.</summary>
public static class DataVolumeInbox
{
    public static void ImportFile(SilkSuperBlock volume, string fileName, Stream source)
    {
        if (string.IsNullOrEmpty(fileName) || fileName is "." or ".." || fileName.Contains('/') ||
            fileName.Contains('\\') || fileName.Contains('\0') ||
            FsEncoding.EncodeUtf8(fileName).Length > 255)
            throw new ArgumentException("Upload must have a single valid filename.");
        var name = FsName.FromString(fileName);
        var length = source.Length - source.Position;
        if (length < 0) throw new IOException("Invalid upload source length.");
        if (volume.QuotaBytes > 0 && length > Math.Max(0, volume.QuotaBytes - volume.UsedBytes))
            throw new IOException("Upload exceeds logical data volume quota.");
        var root = volume.Root;
        var rootInode = root.Inode!;
        var inbox = rootInode.Lookup("inbox");
        if (inbox != null)
        {
            if (inbox.Inode is not { Type: InodeType.Directory } existingDir)
                throw new IOException("The upload inbox is not a directory.");
            if (existingDir.Lookup(name.Bytes) != null)
                throw new IOException("An inbox entry with that name already exists; upload does not replace files.");
        }
        bool createdInbox = false;
        if (inbox == null)
        {
            inbox = new Dentry(FsName.FromString("inbox"), null, root, volume);
            Check(rootInode.Mkdir(inbox, 0x1ED, 0, 0), "create upload inbox");
            createdInbox = true;
        }
        if (inbox.Inode is not SilkInode { Type: InodeType.Directory } directory)
            throw new IOException("The upload inbox is not a directory.");

        bool published = false;
        var mount = new Mount(volume, root);
        mount.Get();
        try
        {
            using (var file = directory.OpenUnlinkedStagingFile(inbox, mount, 0x1A4))
            {
                var inode = file.OpenedInode!;
                byte[] buffer = new byte[64 * 1024];
                long position = 0, writtenBack = 0;
                while (position < length)
                {
                    int read = source.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - position)));
                    if (read <= 0) throw new EndOfStreamException("Upload staging file ended prematurely.");
                    int written = inode.WriteFromHost(null, file, buffer.AsSpan(0, read), position);
                    Check(written, "write upload");
                    if (written != read) throw new IOException("Upload did not fit in the data volume.");
                    position += written;
                    // Bound the dirty cache footprint while uploading very large files.
                    if (position - writtenBack >= 512 * 1024)
                    {
                        var firstPage = writtenBack / LinuxConstants.PageSize;
                        var lastPage = position / LinuxConstants.PageSize - 1;
                        Check(inode.WritePages(file,
                            new WritePagesRequest(firstPage, lastPage, PageWritebackMode.WritebackOnly)), "stage upload data");
                        for (var page = firstPage; page <= lastPage; page++)
                            inode.ReleaseFolio(page);
                        writtenBack = (lastPage + 1) * LinuxConstants.PageSize;
                    }
                }
                Check(inode.WritePages(file, new WritePagesRequest(0, long.MaxValue, PageWritebackMode.Durable)), "sync upload");
                var destination = new Dentry(name, null, inbox, volume);
                Check(directory.Link(destination, inode), "publish uploaded file");
                published = true;
                // The anonymous dentry is not a namespace alias of the published file.
                file.Dentry.UnbindInode("DataVolumeInbox.publish");
            }
            volume.FlushVolume();
        }
        finally
        {
            try
            {
                if (createdInbox && !published) _ = rootInode.Rmdir("inbox");
            }
            finally { mount.Put(); }
        }
    }

    private static void Check(int result, string operation)
    {
        if (result < 0) throw new IOException($"Failed to {operation}: errno {-result}.");
    }
}
