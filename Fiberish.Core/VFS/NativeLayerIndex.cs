using System.Runtime.InteropServices;
using Fiberish.Core;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

// LayerIndex holds the gate from each namespace edit through managed slot publication.
internal sealed unsafe class NativeLayerIndex : SafeHandleZeroOrMinusOneIsInvalid
{
    internal NativeLayerIndex() : base(true) => SetHandle(fk_layer_index_new());

    internal int Set(string path, bool directory, out int count)
    {
        fixed (char* p = path)
            return fk_layer_index_set(this, p, (nuint)path.Length, directory ? 1 : 0, out count);
    }

    internal int Find(string path)
    {
        fixed (char* p = path)
            return fk_layer_index_find(this, p, (nuint)path.Length);
    }

    internal int Child(int parent, ReadOnlySpan<byte> name)
    {
        fixed (byte* p = name)
            return fk_layer_index_child(this, parent, p, (nuint)name.Length);
    }

    internal int[] Children(int parent)
    {
        var count = checked((int)fk_layer_index_children(this, parent, null, 0));
        if (count == 0) return [];
        var slots = new int[count];
        fixed (int* p = slots)
            if (fk_layer_index_children(this, parent, p, (nuint)count) != (nuint)count)
                throw new InvalidOperationException("Layer directory changed during enumeration.");
        return slots;
    }

    internal int[] InodeNumbers(int count)
    {
        var numbers = new int[count];
        fixed (int* p = numbers)
            if (fk_layer_index_numbers(this, p, (nuint)count) != 0)
                throw new InvalidOperationException("Layer index slot count mismatch.");
        return numbers;
    }

    protected override bool ReleaseHandle()
    {
        fk_layer_index_drop(handle);
        return true;
    }

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_layer_index_new();
    [DllImport(Lib)] private static extern void fk_layer_index_drop(nint index);
    [DllImport(Lib)] private static extern int fk_layer_index_set(NativeLayerIndex index, char* path, nuint length, int directory, out int count);
    [DllImport(Lib)] private static extern int fk_layer_index_find(NativeLayerIndex index, char* path, nuint length);
    [DllImport(Lib)] private static extern int fk_layer_index_child(NativeLayerIndex index, int parent, byte* name, nuint length);
    [DllImport(Lib)] private static extern nuint fk_layer_index_children(NativeLayerIndex index, int parent, int* slots, nuint capacity);
    [DllImport(Lib)] private static extern int fk_layer_index_numbers(NativeLayerIndex index, int* numbers, nuint count);
}
