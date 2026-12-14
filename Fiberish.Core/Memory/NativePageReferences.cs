#if FIBER_NATIVE_KERNEL
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.Memory;

internal sealed class NativePageReferences : SafeHandleZeroOrMinusOneIsInvalid
{
    private sealed class Identity(ulong value) { internal readonly ulong Value = value; }
    private static readonly ConditionalWeakTable<object, Identity> OwnerIds = new();
    private static long _nextOwnerId;
    private static ulong OwnerId(in HostPageOwnerBinding binding)
    {
        object? root = binding.OwnerKind == HostPageOwnerKind.AddressSpace ? binding.Mapping : binding.AnonVmaRoot;
        return root == null ? 0 : OwnerIds.GetValue(root,
            static _ => new Identity(unchecked((ulong)Interlocked.Increment(ref _nextOwnerId)))).Value;
    }
    internal NativePageReferences() : base(true) => SetHandle(fk_page_refs_new());
    internal bool Flag(byte bit) => fk_page_refs_flag(this, bit) != 0;
    internal void SetFlag(byte bit, bool value) => fk_page_refs_set_flag(this, bit, value ? 1 : 0);
    internal int Get(int kind) => fk_page_refs_get(this, (nuint)kind);
    internal void Set(int kind, int value) => fk_page_refs_set(this, (nuint)kind, value);
    internal int Add(int kind, int delta) => fk_page_refs_add(this, (nuint)kind, delta);
    internal int CoherenceCount(bool exec) => fk_page_coherence_count(this, exec ? 1 : 0);
    internal bool UpdateCoherence(nuint identity, Protection oldPerms, Protection newPerms) =>
        fk_page_coherence_update(this, identity, (int)oldPerms, (int)newPerms) != 0;
    internal TbCohExecSummary ExecSummary()
    {
        fk_page_coherence_exec(this, out var count, out var identity);
        return new(count != 0, count > 1, identity);
    }
    internal int CoherencePlan(out TbCohWriterPolicy policy)
    {
        var result = fk_page_coherence_plan(this, out var kind, out var identity);
        policy = new((TbCohWriterPolicyKind)kind, identity);
        return result;
    }
    internal bool CommitCoherence(TbCohWriterPolicy policy) =>
        fk_page_coherence_commit(this, (int)policy.Kind, policy.ExecIdentity) != 0;
    internal int Bind(in HostPageOwnerBinding binding) => fk_page_owner_bind(this, OwnerId(binding), binding.PageIndex, (uint)binding.OwnerKind);
    internal int Matches(in HostPageOwnerBinding binding) => fk_page_owner_matches(this, OwnerId(binding), binding.PageIndex, (uint)binding.OwnerKind);
    internal int Unbind(in HostPageOwnerBinding binding) => fk_page_owner_unbind(this, OwnerId(binding), binding.PageIndex, (uint)binding.OwnerKind);
    internal int Transfer(in HostPageOwnerBinding oldBinding, in HostPageOwnerBinding newBinding) =>
        fk_page_owner_transfer(this, OwnerId(oldBinding), oldBinding.PageIndex, (uint)oldBinding.OwnerKind,
            OwnerId(newBinding), newBinding.PageIndex, (uint)newBinding.OwnerKind);
    internal bool Transferable => fk_page_refs_transferable(this) != 0;
    internal int Unbind() => fk_page_refs_unbind(this);
    internal bool Unpin(bool hasOwner) => fk_page_refs_unpin(this, hasOwner ? 1 : 0) != 0;
    internal bool Removable(bool hasOwner) => fk_page_refs_removable(this, hasOwner ? 1 : 0) != 0;
    protected override bool ReleaseHandle() { fk_page_refs_drop(handle); return true; }

    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_flag(NativePageReferences state, byte bit);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_coherence_count(NativePageReferences state, int kind);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_coherence_update(NativePageReferences state, nuint identity, int oldPerms, int newPerms);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_coherence_exec(NativePageReferences state, out int count, out nuint identity);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_coherence_plan(NativePageReferences state, out int kind, out nuint identity);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_coherence_commit(NativePageReferences state, int kind, nuint identity);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_owner_bind(NativePageReferences state, ulong id, uint index, uint kind);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_owner_matches(NativePageReferences state, ulong id, uint index, uint kind);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_owner_unbind(NativePageReferences state, ulong id, uint index, uint kind);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_owner_transfer(NativePageReferences state, ulong oldId, uint oldIndex, uint oldKind, ulong newId, uint newIndex, uint newKind);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_refs_set_flag(NativePageReferences state, byte bit, int value);
    [DllImport(NativeKernel.Library)] private static extern nint fk_page_refs_new();
    [DllImport(NativeKernel.Library)] private static extern void fk_page_refs_drop(nint state);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_get(NativePageReferences state, nuint kind);
    [DllImport(NativeKernel.Library)] private static extern void fk_page_refs_set(NativePageReferences state, nuint kind, int value);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_add(NativePageReferences state, nuint kind, int delta);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_unpin(NativePageReferences state, int hasOwner);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_removable(NativePageReferences state, int hasOwner);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_transferable(NativePageReferences state);
    [DllImport(NativeKernel.Library)] private static extern int fk_page_refs_unbind(NativePageReferences state);
}
#endif
