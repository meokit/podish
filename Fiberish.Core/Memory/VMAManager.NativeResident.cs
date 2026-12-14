#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Memory;

public partial class VMAManager
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Transfer
    {
        public ulong Source, Destination;
        public uint From, To;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WritebackWindow
    {
        public ulong Start, End;
        public uint First, Last;
    }

    [Flags]
    private enum TransferAction : uint
    {
        Move = 1, Dirty = 2, Unmap = 4, Anon = 8, Shared = 16, Rebind = 32, Pin = 64, Wx = 128
    }

    [DllImport(NativeKernel.Library)]
    private static extern unsafe int fk_vm_transfers(NativeRangeHandle src, NativeRangeHandle dst,
        ulong start, ulong target, ulong length, Transfer* records, int count);
    [DllImport(NativeKernel.Library)]
    private static extern TransferAction fk_vm_transfer_action(NativeRangeHandle dst, int binding,
        int dirty, int privateSlot, int sharedSlot);
    [DllImport(NativeKernel.Library)]
    private static extern byte fk_vm_transfer_perms(NativeRangeHandle dst, int anon, int zero, int owners);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_area_writeback(NativeRangeHandle area, ulong start, ulong end, out WritebackWindow window);
    [DllImport(NativeKernel.Library)]
    private static extern int fk_area_reclaim(NativeRangeHandle area, ulong page, int dirty, int privateSlot,
        int zeroSource, int matches, int recoverable, int backingDirty);

    private static bool WritebackRange(VmArea area, ulong start, ulong end, out WritebackWindow window)
    {
        var rc = fk_area_writeback(area.Range, start, end, out window);
        if (rc < 0) throw new OverflowException("File writeback exceeds the backing page index.");
        return rc != 0;
    }

    private unsafe void TransferPages(VmArea src, ulong start, VmArea dst, ulong target, ulong length, Engine engine)
    {
        var end = checked(start + length);
        var pages = new List<Transfer>();
        PageMapping.VisitMappedPages(start, end, (page, _) => pages.Add(new Transfer { Source = page }));
        if (src.VmAnonVma is { } anon)
        {
            var (first, last) = GetObjectPageRange(src, start, end);
            anon.Pages.VisitResidentPagesInRange(first, last,
                (index, _) => pages.Add(new Transfer { Source = src.GetGuestPageStart(index) }));
        }

        var span = CollectionsMarshal.AsSpan(pages);
        int count;
        fixed (Transfer* ptr = span)
            count = fk_vm_transfers(src.Range, dst.Range, start, target, length, ptr, span.Length);
        if (count < 0) throw new InvalidOperationException("Invalid resident page transfer window.");
        foreach (ref readonly var page in span[..count])
        {
            PageMapping.TryGetBinding(page.Source, out var binding);
            var shared = binding?.OwnerKind == MappedPageOwnerKind.AddressSpace
                ? dst.VmMapping?.PeekVmPage(page.To) : null;
            var action = fk_vm_transfer_action(dst.Range, binding.HasValue ? (int)binding.Value.OwnerKind + 1 : 0,
                binding.HasValue && engine.IsDirty(page.Source) ? 1 : 0,
                src.VmAnonVma is { } owner && owner.PeekPage(page.From) != IntPtr.Zero ? 1 : 0, shared.HasValue ? 1 : 0);
            if ((action & TransferAction.Move) != 0)
            {
                var source = src.VmAnonVma!;
                if ((action & TransferAction.Dirty) != 0) source.MarkDirty(page.From);
                if (!source.TryMovePage(page.From, EnsurePrivateObject(dst, source), page.To))
                    throw new InvalidOperationException("mremap owner changed under the address-space gate.");
            }
            if ((action & TransferAction.Unmap) != 0)
            {
                var old = binding!.Value;
                var fallback = (action & TransferAction.Rebind) != 0;
                // A translation may be the last remaining reference. Keep its generation alive
                // until the destination PTE has acquired the replacement binding.
                if (fallback && !old.HostPage.TryPin())
                    throw new InvalidOperationException("mremap source mapping lost its backing.");
                try
                {
                    engine.MemUnmap(page.Source, LinuxConstants.PageSize);
                    PageMapping.Release(page.Source, preserveOwnerBinding: true);
                    MappedPageBinding next;
                    if ((action & TransferAction.Anon) != 0)
                    {
                        if (dst.VmAnonVma?.PeekVmPage(page.To) is not { } moved) continue;
                        if ((action & TransferAction.Dirty) != 0) dst.VmAnonVma.MarkDirty(page.To);
                        next = MappedPageBinding.FromAnonVmaPage(dst.VmAnonVma, page.To, moved);
                    }
                    else if ((action & (TransferAction.Shared | TransferAction.Rebind)) != 0)
                    {
                        if ((action & TransferAction.Dirty) != 0) dst.VmMapping?.MarkDirty(page.To);
                        next = fallback ? old.RebindAddressSpace(dst.VmMapping, page.To)
                            : MappedPageBinding.FromAddressSpacePage(dst.VmMapping!, page.To, shared!.Value);
                    }
                    else continue;

                    var perms = fk_vm_transfer_perms(dst.Range, (int)next.OwnerKind,
                        next.HostPage.Kind == HostPageKind.Zero ? 1 : 0, next.HostPage.OwnerResidentCount);
                    EnsureNativeMapping(page.Destination, next, perms, engine);
                    if ((action & TransferAction.Wx) != 0) TbCoh.ApplyWx(MemoryContext, next.Ptr);
                }
                finally
                {
                    if (fallback) old.HostPage.Unpin();
                }
            }
            if ((action & TransferAction.Pin) != 0) _ = EnsureGuestPageLocked(dst, page.Destination);
        }
    }
}
#endif
