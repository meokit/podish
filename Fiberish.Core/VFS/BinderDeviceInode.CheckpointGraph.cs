using Fiberish.Core;
using Fiberish.VFS;

namespace Fiberish.Syscalls
{
    internal sealed class BinderDeviceCheckpoint
    {
        public string Path { get; set; } = "";
        public BinderIdleCheckpoint State { get; set; } = new();
    }

    public partial class SyscallManager
    {
        private static readonly (string Path, ulong Device)[] BinderCheckpointDevices =
        [ ("/dev/binder", 0x0a3f), ("/dev/hwbinder", 0x0a3e), ("/dev/vndbinder", 0x0a3d) ];

        private Dictionary<string, BinderDeviceInode> FindBinderCheckpointDevices()
        {
            var devices = new Dictionary<string, BinderDeviceInode>();
            foreach (var (path, number) in BinderCheckpointDevices)
            {
                var inode = PathWalk(path).Dentry?.Inode;
                if (inode == null) continue;
                if (inode is not BinderDeviceInode binder || binder.Rdev != number)
                    throw new InvalidDataException($"Binder device identity mismatch at {path}.");
                devices.Add(path, binder);
            }
            if (devices.Count is not (0 or 3) || devices.Values.Distinct(ReferenceEqualityComparer.Instance).Count() != devices.Count)
                throw new InvalidDataException("Incomplete or aliased Binder device set.");
            return devices;
        }

        // Descriptions contains exactly the Binder files across all participating processes.
        internal List<BinderDeviceCheckpoint> CaptureBinderCheckpoint(IReadOnlyDictionary<int, LinuxFile> descriptions,
            Func<LinuxFile, int>? captureArena = null, Func<LinuxFile, int>? captureParcelFile = null)
        {
            ArgumentNullException.ThrowIfNull(descriptions);
            var devices = FindBinderCheckpointDevices();
            if (descriptions.Any(pair => pair.Key < 0 || pair.Value == null ||
                pair.Value.OpenedInode is not BinderDeviceInode inode || !devices.Values.Contains(inode)))
                throw new NotSupportedException("Unexpected Binder open description.");
            var result = new List<BinderDeviceCheckpoint>();
            foreach (var (path, device) in devices)
            {
                var files = descriptions.Where(x => ReferenceEquals(x.Value.OpenedInode, device))
                    .ToDictionary(x => x.Key, x => x.Value);
                result.Add(new BinderDeviceCheckpoint { Path = path, State = device.CaptureIdleCheckpoint(files, captureArena, captureParcelFile) });
            }
            return result;
        }

        // Files are fresh, unbound descriptions. Arena resolver returns borrowed references.
        // This runs after task and VMA restoration, before the guest may resume.
        internal void RestoreBinderCheckpoint(IReadOnlyList<BinderDeviceCheckpoint> snapshots,
            IReadOnlyDictionary<int, LinuxFile> descriptions, IReadOnlyDictionary<int, FiberTask> tasks,
            Func<int, LinuxFile>? resolveArena = null, Func<int, LinuxFile>? resolveParcelFile = null)
        {
            ArgumentNullException.ThrowIfNull(snapshots);
            ArgumentNullException.ThrowIfNull(descriptions);
            ArgumentNullException.ThrowIfNull(tasks);
            var devices = FindBinderCheckpointDevices();
            if (snapshots.Count != devices.Count || snapshots.Any(s => s == null || s.State == null || string.IsNullOrEmpty(s.Path) ||
                    !devices.ContainsKey(s.Path)) || snapshots.Select(s => s.Path).Distinct().Count() != snapshots.Count)
                throw new InvalidDataException("Invalid Binder device set.");
            var staged = new List<(BinderDeviceInode Device, BinderIdleCheckpoint State, Dictionary<int, LinuxFile> Files)>();
            var allIds = new HashSet<int>();
            var allFiles = new HashSet<LinuxFile>(ReferenceEqualityComparer.Instance);
            var bindings = new List<(BinderDeviceInode Device, LinuxFile File, FiberTask Owner)>();
            foreach (var snapshot in snapshots)
            {
                var device = devices[snapshot.Path];
                if (snapshot.State.Device != device.Rdev || snapshot.State.Connections == null)
                    throw new InvalidDataException("Invalid Binder device identity.");
                device.ValidateFreshCheckpointDevice();
                var files = new Dictionary<int, LinuxFile>();
                foreach (var connection in snapshot.State.Connections)
                {
                    if (connection == null || connection.Description < 0 || !allIds.Add(connection.Description) ||
                        !descriptions.TryGetValue(connection.Description, out var file) || file == null ||
                        !allFiles.Add(file) || !ReferenceEquals(file.OpenedInode, device) || file.PrivateData != null)
                        throw new InvalidDataException("Invalid Binder description identity.");
                    var owners = tasks.Values.Where(t => t != null && t.Process.TGID == connection.Owner).ToArray();
                    if (owners.Length == 0 || owners.Any(t => !ReferenceEquals(t.Process, owners[0].Process)) ||
                        !tasks.TryGetValue(owners[0].TID, out var indexed) || !ReferenceEquals(indexed, owners[0]))
                        throw new InvalidDataException("Missing Binder connection owner.");
                    files.Add(connection.Description, file);
                    bindings.Add((device, file, owners[0]));
                }
                staged.Add((device, snapshot.State, files));
            }
            if (allIds.Count != descriptions.Count)
                throw new InvalidDataException("Unreferenced Binder description.");
            try
            {
                foreach (var (device, file, owner) in bindings) device.BindTaskContext(file, owner);
                foreach (var (device, state, files) in staged) device.RestoreIdleCheckpoint(state, files, tasks, resolveArena, resolveParcelFile);
            }
            catch
            {
                foreach (var device in devices.Values) device.RollbackCheckpointRestore();
                foreach (var (_, file, _) in bindings) file.PrivateData = null;
                throw;
            }
        }
    }
}

namespace Fiberish.VFS
{
    internal sealed partial class BinderDeviceInode
    {
        internal void ValidateFreshCheckpointDevice()
        {
            if (_connections.Count != 0 || _contextNode != null || _managerUid != null)
                throw new InvalidDataException("Binder restore requires fresh devices.");
        }

        // The restore helper only calls this on fresh devices it exclusively populated.
        internal void RollbackCheckpointRestore()
        {
            foreach (var connection in _connections)
            {
                foreach (var thread in connection.Threads.Values)
                    thread.Task.Retiring -= connection.OnTaskRetiring;
                connection.Arena?.Close();
                connection.Arena = null;
                connection.Closed = true;
            }
            // Detach the freshly created connections from files in the caller below.
            _connections.Clear();
            _contextNode = null;
            _managerUid = null;
        }
    }
}
