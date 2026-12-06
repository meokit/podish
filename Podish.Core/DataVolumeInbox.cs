using Fiberish.VFS;

namespace Podish.Core;

/// <summary>Explicit stopped Linux-volume file import into a dedicated inbox.
/// This is not an Android app-private-data or package installation API.</summary>
public static class DataVolumeInbox
{
    public static void ImportFile(PersistentIndexedSuperBlock volume, string fileName, IPersistentVolumeStorage source)
    {
        if (string.IsNullOrEmpty(fileName) || fileName is "." or ".." || fileName.Contains('/') ||
            fileName.Contains('\\') || fileName.Contains('\0') ||
            FsEncoding.EncodeUtf8(fileName).Length > 255)
            throw new ArgumentException("Upload must have a single valid filename.");
        var name = FsName.FromString(fileName);
        if (volume.QuotaBytes > 0 && source.Length > Math.Max(0, volume.QuotaBytes - volume.UsedBytes))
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
        if (inbox.Inode is not { Type: InodeType.Directory } directory)
            throw new IOException("The upload inbox is not a directory.");

        var temporary = FsName.FromString(".podish-upload-" + Guid.NewGuid().ToString("N"));
        var staged = new Dentry(temporary, null, inbox, volume);
        bool stagedCreated = false;
        bool renamed = false;
        var mount = new Mount(volume, root);
        mount.Get();
        try
        {
            Check(directory.Create(staged, 0x1A4, 0, 0), "create upload staging file");
            stagedCreated = true;
            var file = new LinuxFile(staged, FileFlags.O_WRONLY, mount);
            try
            {
                staged.Inode!.Open(file);
                byte[] buffer = new byte[64 * 1024];
                long position = 0;
                while (position < source.Length)
                {
                    int read = source.Read(position, buffer.AsSpan(0, (int)Math.Min(buffer.Length, source.Length - position)));
                    if (read <= 0) throw new EndOfStreamException("Upload staging file ended prematurely.");
                    int written = staged.Inode.WriteFromHost(null, file, buffer.AsSpan(0, read), position);
                    Check(written, "write upload");
                    if (written != read) throw new IOException("Upload did not fit in the data volume.");
                    position += written;
                }
            }
            finally { file.Close(); }
            Check(directory.Rename(temporary.Bytes, directory, name.Bytes), "publish uploaded file");
            renamed = true;
            Check(volume.Commit(), "persist uploaded file");
        }
        finally
        {
            try
            {
                if (stagedCreated && !renamed) Check(directory.Unlink(temporary.Bytes), "clean incomplete upload");
                if (createdInbox && !renamed) _ = rootInode.Rmdir("inbox");
            }
            finally { mount.Put(); }
        }
    }

    private static void Check(int result, string operation)
    {
        if (result < 0) throw new IOException($"Failed to {operation}: errno {-result}.");
    }
}
