using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.VFS;

internal sealed partial class BinderDeviceInode
{
    private const uint BcIncRefsDone = 0x40106308, BcAcquireDone = 0x40106309;
    private const uint BcRequestDeath = 0x400c630e, BcClearDeath = 0x400c630f, BcDeadBinderDone = 0x40086310;
    private const uint BrIncRefs = 0x80107207, BrAcquire = 0x80107208, BrRelease = 0x80107209,
        BrDecRefs = 0x8010720a;
    private const uint BrDeadBinder = 0x8008720f, BrClearDeathDone = 0x80087210;
    private const uint TypeBinder = 0x73622a85, TypeWeakBinder = 0x77622a85, TypeHandle = 0x73682a85,
        TypeWeakHandle = 0x77682a85, TypeFd = 0x66642a85, TypePtr = 0x70742a85, TypeFdArray = 0x66646185;
    private const uint FlatFlagAcceptsFds = 0x100, FlatFlagSecurityContext = 0x1000;
    private const int ObjectSize = 24, BufferObjectSize = 40, FdArrayObjectSize = 32;
    private const int MaxParcelObjects = 256, MaxParcelFds = 256, MaxReferences = 8192;
    private const uint BufferHasParent = 1;

    private const uint TfOneWay = 1;

    private BinderNode? _contextNode;

    private sealed class BinderNode(Connection owner, ulong pointer, ulong cookie, bool acceptsFds = false)
    {
        internal readonly Connection Owner = owner;
        internal readonly ulong Pointer = pointer;
        internal readonly ulong Cookie = cookie;
        internal readonly bool AcceptsFds = acceptsFds;
        internal readonly HashSet<HandleReference> References = new();
        internal readonly Queue<Message> Deferred = new();
        internal long StrongCount;
        internal int TargetBuffers;
        internal long WeakCount;
        internal bool StrongNotified;
        internal bool WeakNotified;
        internal bool StrongAwaitingAck;
        internal bool WeakAwaitingAck;
        internal bool OneWayInFlight;
    }

    private sealed class HandleReference(Connection holder, uint handle, BinderNode node)
    {
        internal readonly Connection Holder = holder;
        internal readonly uint Handle = handle;
        internal readonly BinderNode Node = node;
        internal int StrongCount;
        internal int WeakCount;
        internal int TransferStrong;
        internal int TransferWeak;
        internal ulong? DeathCookie;
        internal bool DeathPending;
        internal bool ClearPending;

        internal bool HasStrong => StrongCount != 0 || TransferStrong != 0;
        internal bool HasReference => HasStrong || WeakCount != 0 || TransferWeak != 0;
    }

    private readonly record struct ObjectTransfer(int Offset, BinderNode Node, bool Strong);
    private readonly record struct BufferReference(HandleReference Reference, bool Strong);
    private readonly record struct FdObject(int Offset, int Fd, bool CloseOnBufferFree = false);
    private readonly record struct PointerFixup(int DestinationOffset, int BufferOffset);

    private sealed record ParcelBuffer(int Offset, int Length)
    {
        internal int MinimumFixupOffset;
    }
    private sealed record FdTransfer(int[] Offsets, List<LinuxFile> Files, bool[] ParcelOwned)
    {
        internal void Release()
        {
            foreach (var file in Files) file.Close();
        }
    }

    private static int UpdateHandleReference(Connection connection, uint handle, uint command)
    {
        // The context-manager node itself is pinned for the lifetime of the device registration.
        if (handle == 0) return 0;
        if (!connection.Handles.TryGetValue(handle, out var reference)) return -(int)Errno.EINVAL;
        var strong = command is BcAcquire or BcRelease;
        ref var count = ref (strong ? ref reference.StrongCount : ref reference.WeakCount);
        var delta = command is BcAcquire or BcIncRefs ? 1 : -1;
        if ((delta < 0 && count == 0) || (delta > 0 && count == int.MaxValue)) return -(int)Errno.EINVAL;
        count += delta;
        UpdateNodeReference(reference.Node, strong, delta);
        RemoveUnusedHandle(reference);
        return 0;
    }

    private static void ChangeBufferReference(HandleReference reference, bool strong, int delta,
        BinderThread? originatingThread)
    {
        if (strong) reference.TransferStrong += delta;
        else reference.TransferWeak += delta;
        UpdateNodeReference(reference.Node, strong, delta, originatingThread);
        if (delta < 0) RemoveUnusedHandle(reference);
    }

    private static void RemoveUnusedHandle(HandleReference reference)
    {
        if (reference.HasReference || reference.DeathCookie.HasValue) return;
        if (ReferenceEquals(reference.Holder.Handles.GetValueOrDefault(reference.Handle), reference))
            reference.Holder.Handles.Remove(reference.Handle);
        reference.Holder.HandlesByNode.Remove(reference.Node);
        reference.Node.References.Remove(reference);
    }

    private static void UpdateNodeReference(BinderNode node, bool strong, int delta,
        BinderThread? originatingThread = null)
    {
        if (strong) node.StrongCount += delta;
        else node.WeakCount += delta;
        RefreshNodeNotifications(node, originatingThread);
    }

    private static void RefreshNodeNotifications(BinderNode node, BinderThread? originatingThread = null)
    {
        if (node.Owner.Closed || node.Pointer == 0) return;
        var hasStrong = node.StrongCount != 0 || node.TargetBuffers != 0;
        var hasWeak = hasStrong || node.WeakCount != 0;
        if (hasWeak && !node.WeakNotified)
        {
            node.WeakNotified = true;
            node.WeakAwaitingAck = true;
            PublishNodeNotification(node, BrIncRefs, originatingThread);
        }
        if (hasStrong && !node.StrongNotified)
        {
            node.StrongNotified = true;
            node.StrongAwaitingAck = true;
            PublishNodeNotification(node, BrAcquire, originatingThread);
        }
        if (!hasStrong && node.StrongNotified && !node.StrongAwaitingAck)
        {
            node.StrongNotified = false;
            PublishNodeNotification(node, BrRelease, originatingThread);
        }
        if (!hasWeak && node.WeakNotified && !node.WeakAwaitingAck && !node.StrongNotified)
        {
            node.WeakNotified = false;
            PublishNodeNotification(node, BrDecRefs, originatingThread);
        }
    }

    private static void PublishNodeNotification(BinderNode node, uint command, BinderThread? originatingThread)
    {
        var message = new Message(command, Pointer: node.Pointer, Cookie: node.Cookie,
            ReleasedNode: command == BrDecRefs ? node : null);
        if (originatingThread != null)
            node.Owner.Enqueue(originatingThread, message);
        else
            node.Owner.EnqueueIncoming(message);
    }

    private static int AcknowledgeNode(Connection owner, BinderThread thread, uint command, ReadOnlySpan<byte> body)
    {
        if (!owner.Nodes.TryGetValue(U64(body, 0), out var node) || node.Cookie != U64(body, 8))
            return -(int)Errno.EINVAL;
        ref var pending = ref (command == BcAcquireDone ? ref node.StrongAwaitingAck : ref node.WeakAwaitingAck);
        if (!pending) return -(int)Errno.EINVAL;
        pending = false;
        RefreshNodeNotifications(node, thread);
        return 0;
    }

    private int SetDeathNotification(Connection connection, BinderThread thread, uint command, ReadOnlySpan<byte> body)
    {
        var handle = U32(body, 0);
        var cookie = U64(body, 4);
        HandleReference? reference;
        if (handle == 0 && command == BcRequestDeath && _contextNode != null)
            reference = connection.GetOrAddHandle(_contextNode);
        else if (handle == 0 && command == BcClearDeath)
            reference = connection.HandlesByNode.Values.FirstOrDefault(
                candidate => candidate.Handle == 0 && candidate.DeathCookie == cookie);
        else
            reference = connection.Handles.GetValueOrDefault(handle);
        if (reference == null) return -(int)Errno.EINVAL;
        if (command == BcRequestDeath)
        {
            if (reference.DeathCookie.HasValue) return -(int)Errno.EBUSY;
            reference.DeathCookie = cookie;
            if (reference.Node.Owner.Closed) NotifyDeath(reference, thread);
        }
        else
        {
            if (reference.DeathCookie != cookie || reference.ClearPending) return -(int)Errno.EINVAL;
            if (reference.DeathPending) reference.ClearPending = true;
            else ClearDeathNotification(reference, thread);
        }
        return 0;
    }

    private static void NotifyDeath(HandleReference reference, BinderThread? thread = null)
    {
        if (reference.DeathCookie is not ulong cookie || reference.Holder.Closed || reference.DeathPending) return;
        reference.DeathPending = true;
        var message = new Message(BrDeadBinder, Cookie: cookie);
        if (thread != null) reference.Holder.Enqueue(thread, message);
        else reference.Holder.EnqueueIncoming(message);
    }

    private static void ClearDeathNotification(HandleReference reference, BinderThread thread)
    {
        reference.Holder.Enqueue(thread, new Message(BrClearDeathDone, Cookie: reference.DeathCookie!.Value));
        reference.DeathCookie = null;
        reference.ClearPending = false;
        RemoveUnusedHandle(reference);
    }

    private static int AcknowledgeDeath(Connection owner, BinderThread thread, ulong cookie)
    {
        foreach (var reference in owner.HandlesByNode.Values)
        {
            if (reference.DeathCookie != cookie || !reference.DeathPending) continue;
            reference.DeathPending = false;
            if (reference.ClearPending) ClearDeathNotification(reference, thread);
            return 0;
        }
        return -(int)Errno.EINVAL;
    }

    private bool TryResolveObjectTransfers(Engine cpu, Connection source, Span<byte> parcel, int dataSize,
        int offsetsSize, bool acceptsFds, bool scatterGather, out List<ObjectTransfer>? objects,
        out List<FdObject>? fileDescriptors, out List<PointerFixup>? pointerFixups,
        out Dictionary<ulong, BinderNode>? newNodes)
    {
        objects = null;
        newNodes = null;
        fileDescriptors = null;
        pointerFixups = null;
        if (offsetsSize == 0) return true;
        var offsetsStart = Align8(dataSize);
        var offsetsEnd = offsetsStart + offsetsSize;
        var nextBufferOffset = offsetsEnd;
        Dictionary<int, ParcelBuffer>? buffers = null;
        var minimumOffset = 0UL;
        for (var index = offsetsStart; index < offsetsEnd; index += 8)
        {
            var offset = U64(parcel, index);
            if ((offset & 3) != 0 || offset < minimumOffset || offset > (ulong)dataSize ||
                (ulong)dataSize - offset < ObjectSize)
                return false;
            var type = U32(parcel, (int)offset);
            var objectSize = type switch
            {
                TypePtr => BufferObjectSize,
                TypeFdArray => FdArrayObjectSize,
                _ => ObjectSize
            };
            if ((ulong)dataSize - offset < (ulong)objectSize) return false;
            minimumOffset = offset + (ulong)objectSize;
            var obj = parcel.Slice((int)offset, objectSize);
            BinderNode? node;
            switch (type)
            {
                case TypeBinder:
                case TypeWeakBinder:
                    var pointer = U64(obj, 8);
                    var cookie = U64(obj, 16);
                    if (pointer == 0 && cookie == 0) continue; // A null local Binder remains a null object.
                    var flatFlags = U32(obj, 4);
                    if (pointer == 0 || (flatFlags & FlatFlagSecurityContext) != 0) return false;
                    if (!source.Nodes.TryGetValue(pointer, out node))
                    {
                        newNodes ??= new();
                        if (!newNodes.TryGetValue(pointer, out node))
                        {
                            if (source.Nodes.Count + newNodes.Count >= MaxReferences) return false;
                            node = new BinderNode(source, pointer, cookie, (flatFlags & FlatFlagAcceptsFds) != 0);
                            newNodes.Add(pointer, node);
                        }
                    }
                    if (node.Cookie != cookie) return false;
                    break;
                case TypeHandle:
                case TypeWeakHandle:
                    var handle = U32(obj, 8);
                    if (handle == 0)
                        node = _contextNode;
                    else if (source.Handles.TryGetValue(handle, out var reference) &&
                             (type == TypeHandle ? reference.HasStrong : reference.HasReference))
                        node = reference.Node;
                    else
                        return false;
                    if (node == null || node.Owner.Closed) return false;
                    break;
                case TypeFd:
                    if (!acceptsFds) return false;
                    fileDescriptors ??= new();
                    if (fileDescriptors.Count >= MaxParcelFds) return false;
                    fileDescriptors.Add(new FdObject((int)offset + 8, unchecked((int)U32(obj, 8))));
                    Put64(obj, 8, 0);
                    continue;
                case TypePtr:
                    if (!scatterGather) return false;
                    buffers ??= new Dictionary<int, ParcelBuffer>();
                    pointerFixups ??= new List<PointerFixup>();
                    if (!CopyParcelBuffer(cpu, parcel, (int)offset, (index - offsetsStart) / 8, buffers,
                            pointerFixups, ref nextBufferOffset))
                        return false;
                    continue;
                case TypeFdArray:
                    if (!acceptsFds || buffers == null) return false;
                    fileDescriptors ??= new();
                    if (!ReadParcelFdArray(obj, parcel, (index - offsetsStart) / 8, buffers, fileDescriptors))
                        return false;
                    continue;
                default:
                    return false;
            }

            objects ??= new();
            objects.Add(new ObjectTransfer((int)offset, node, type is TypeBinder or TypeHandle));
        }
        return true;
    }

    private static bool ReadParcelFdArray(ReadOnlySpan<byte> obj, Span<byte> parcel, int objectIndex,
        Dictionary<int, ParcelBuffer> buffers, List<FdObject> files)
    {
        var count = U64(obj, 8);
        var parentIndex = U64(obj, 16);
        var parentOffset = U64(obj, 24);
        if (count > (ulong)(MaxParcelFds - files.Count) || parentIndex >= (ulong)objectIndex ||
            !buffers.TryGetValue((int)parentIndex, out var parent) || (parentOffset & 3) != 0 ||
            parentOffset < (ulong)parent.MinimumFixupOffset || parentOffset > (ulong)parent.Length ||
            count * 4 > (ulong)parent.Length - parentOffset)
            return false;

        parent.MinimumFixupOffset = (int)(parentOffset + count * 4);
        var start = parent.Offset + (int)parentOffset;
        for (var i = 0; i < (int)count; i++)
        {
            var offset = start + i * 4;
            files.Add(new FdObject(offset, unchecked((int)U32(parcel, offset)), CloseOnBufferFree: true));
            Put32(parcel, offset, 0);
        }
        return true;
    }

    private static bool CopyParcelBuffer(Engine cpu, Span<byte> parcel, int objectOffset, int objectIndex,
        Dictionary<int, ParcelBuffer> buffers, List<PointerFixup> fixups, ref int nextBufferOffset)
    {
        var obj = parcel.Slice(objectOffset, BufferObjectSize);
        var flags = U32(obj, 4);
        var sourceAddress = U64(obj, 8);
        var length = U64(obj, 16);
        if ((flags & ~BufferHasParent) != 0 || length > (ulong)(parcel.Length - nextBufferOffset) ||
            Align8((int)length) > parcel.Length - nextBufferOffset)
            return false;

        if ((flags & BufferHasParent) != 0)
        {
            var parentIndex = U64(obj, 24);
            var parentOffset = U64(obj, 32);
            if (parentIndex >= (ulong)objectIndex || !buffers.TryGetValue((int)parentIndex, out var parent) ||
                parentOffset < (ulong)parent.MinimumFixupOffset || parent.Length < 8 ||
                parentOffset > (ulong)(parent.Length - 8))
                return false;
            parent.MinimumFixupOffset = (int)parentOffset + 8;
            fixups.Add(new PointerFixup(parent.Offset + (int)parentOffset, nextBufferOffset));
        }

        if (length != 0 && !cpu.CopyFromUser(sourceAddress, parcel.Slice(nextBufferOffset, (int)length)))
            return false;
        fixups.Add(new PointerFixup(objectOffset + 8, nextBufferOffset));
        buffers.Add(objectIndex, new ParcelBuffer(nextBufferOffset, (int)length));
        nextBufferOffset += Align8((int)length);
        return true;
    }

    private static bool TryPinFileTransfers(FiberTask sender, List<FdObject>? objects, out FdTransfer? transfer)
    {
        transfer = null;
        if (objects == null || objects.Count == 0) return true;
        var offsets = new int[objects.Count];
        var parcelOwned = new bool[objects.Count];
        var files = new List<LinuxFile>(objects.Count);
        for (var i = 0; i < objects.Count; i++)
        {
            var obj = objects[i];
            var file = sender.Process.Syscalls.PinBinderTransferFile(sender, obj.Fd);
            if (file == null)
            {
                foreach (var pinned in files) pinned.Close();
                return false;
            }
            offsets[i] = obj.Offset;
            parcelOwned[i] = obj.CloseOnBufferFree;
            files.Add(file);
        }
        transfer = new FdTransfer(offsets, files, parcelOwned);
        return true;
    }

    private static List<BufferReference>? RewriteObjectTransfers(Connection target, Span<byte> parcel,
        List<ObjectTransfer>? objects)
    {
        if (objects == null) return null;
        var held = new List<BufferReference>(objects.Count);
        foreach (var transfer in objects)
        {
            var obj = parcel.Slice(transfer.Offset, ObjectSize);
            var node = transfer.Node;
            if (node.Pointer == 0 && ReferenceEquals(node.Owner, target))
            {
                // The old context-manager ioctl registers a node whose local pointer is zero.
                Put32(obj, 0, transfer.Strong ? TypeBinder : TypeWeakBinder);
                Put64(obj, 8, node.Pointer);
                Put64(obj, 16, node.Cookie);
                continue;
            }
            var reference = target.GetOrAddHandle(node);
            held.Add(new BufferReference(reference, transfer.Strong));
            if (ReferenceEquals(node.Owner, target))
            {
                Put32(obj, 0, transfer.Strong ? TypeBinder : TypeWeakBinder);
                Put64(obj, 8, node.Pointer);
                Put64(obj, 16, node.Cookie);
            }
            else
            {
                Put32(obj, 0, transfer.Strong ? TypeHandle : TypeWeakHandle);
                Put64(obj, 8, reference.Handle);
                Put64(obj, 16, 0);
            }
        }
        return held;
    }

    private static int Align8(int size) => (size + 7) & ~7;
}
