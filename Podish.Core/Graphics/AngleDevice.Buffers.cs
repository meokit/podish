using System.Runtime.InteropServices;
using Fiberish.Native;
using static Podish.Core.Graphics.GlToken;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class AngleDevice
{
    private const uint MapRead = GL_MAP_READ_BIT, MapWrite = GL_MAP_WRITE_BIT;
    private const uint MapInvalidate = GL_MAP_INVALIDATE_RANGE_BIT | GL_MAP_INVALIDATE_BUFFER_BIT, MapFlushExplicit = GL_MAP_FLUSH_EXPLICIT_BIT, MapUnsynchronized = GL_MAP_UNSYNCHRONIZED_BIT;
    private const uint BufferMapPointer = GL_BUFFER_MAP_POINTER;

    private sealed record BufferMapping(nint Native, GuestMemory.Staging Staging, int Length, uint Access)
    {
        internal bool WritesOnUnmap => (Access & (MapWrite | MapFlushExplicit)) == MapWrite;
        internal void Release() => Staging.Release();

        internal void Write(GuestMemory guest, int offset, int length) =>
            guest.Read(Staging.Address + (uint)offset, new Span<byte>((byte*)Native + offset, length));
    }

    private static uint BufferBinding(uint target) => target switch
    {
        ArrayBuffer => GL_ARRAY_BUFFER_BINDING,
        ElementBuffer => GL_ELEMENT_ARRAY_BUFFER_BINDING,
        PixelPackBuffer => PixelPackBufferBinding,
        PixelUnpackBuffer => PixelUnpackBufferBinding,
        GL_COPY_READ_BUFFER or GL_COPY_WRITE_BUFFER => target, // Copy read/write buffers
        GL_UNIFORM_BUFFER => GL_UNIFORM_BUFFER_BINDING, // Uniform buffer
        GL_TRANSFORM_FEEDBACK_BUFFER => GL_TRANSFORM_FEEDBACK_BUFFER_BINDING, // Transform feedback buffer
        _ => 0,
    };

    private nint GetNativeBufferPointer(Context context, uint target)
    {
        var proc = context.Version >= 3 ? Gl("glGetBufferPointerv") : _angle.GetBufferPointer;
        if (proc == 0) return 0;
        nint pointer = 0;
        ((delegate* unmanaged[Cdecl]<uint, uint, nint*, void>)proc)(target, BufferMapPointer, &pointer);
        return pointer;
    }

    private BufferMapping? BoundMapping(Context context, uint target, out uint name)
    {
        name = 0;
        var binding = BufferBinding(target);
        if (binding == 0 || context.Shared.BufferMappings.Count == 0) return null;
        if (context.Version < 3 && target is not (ArrayBuffer or ElementBuffer)) return null;
        name = (uint)GetInteger(binding);
        // A name can be reused while a deleted object is still bound in another context.
        if (!context.Shared.BufferMappings.TryGetValue(name, out var mapping)) return null;
        return GetNativeBufferPointer(context, target) == mapping.Native ? mapping : null;
    }

    private int MapBufferRange(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        var target = a[0];
        var binding = BufferBinding(target);
        var offset = a.NativeInt(1);
        var length = a.NativeInt(2);
        var access = a[3];
        if (binding == 0) return Flag(context, InvalidEnum);
        if (offset < 0 || length < 0 || (access & ~(MapRead | MapWrite | MapInvalidate | MapFlushExplicit | MapUnsynchronized)) != 0) return Flag(context, InvalidValue);
        if ((access & (MapRead | MapWrite)) == 0 ||
            ((access & MapRead) != 0 && (access & (MapInvalidate | MapUnsynchronized)) != 0) ||
            ((access & MapFlushExplicit) != 0 && (access & MapWrite) == 0))
            return Flag(context, InvalidOperation);

        var name = (uint)GetInteger(binding);
        if (name == 0 || context.Shared.BufferMappings.ContainsKey(name)) return Flag(context, InvalidOperation);
        if (length > GuestMemory.MaxTransfer) return Flag(context, GL_OUT_OF_MEMORY);

        var map = (delegate* unmanaged[Cdecl]<uint, nint, nint, uint, void*>)proc;
        var unmap = (delegate* unmanaged[Cdecl]<uint, byte>)Gl("glUnmapBuffer");
        var staging = guest.AllocateStaging((int)length);
        void* native = null;
        var installed = false;
        try
        {
            // Preserve bytes the guest leaves untouched in write-only mappings. A
            // separate readable map keeps the original access flags on the live map.
            if ((access & (MapRead | MapInvalidate)) == 0)
            {
                var original = map(target, offset, length, MapRead);
                if (original == null) return 0;
                try { guest.Write(staging.Address, new ReadOnlySpan<byte>(original, (int)length)); }
                finally { unmap(target); }
            }
            native = map(target, offset, length, access);
            if (native == null) return 0;
            if ((access & MapRead) != 0)
                guest.Write(staging.Address, new ReadOnlySpan<byte>(native, (int)length));
            guest.WritePointer(a.Pointer(4), staging.Address);
            context.Shared.BufferMappings.Add(name, new BufferMapping((nint)native, staging, (int)length, access));
            installed = true;
            return 0;
        }
        finally
        {
            if (!installed)
            {
                if (native != null) unmap(target);
                staging.Release();
            }
        }
    }

    private int FlushMappedBufferRange(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        var offset = a.NativeInt(1);
        var length = a.NativeInt(2);
        var mapping = BoundMapping(context, a[0], out _);
        if (mapping != null && (mapping.Access & MapFlushExplicit) != 0 &&
            offset >= 0 && length >= 0 && offset <= mapping.Length && length <= mapping.Length - offset)
            mapping.Write(guest, (int)offset, (int)length);
        ((delegate* unmanaged[Cdecl]<uint, nint, nint, void>)proc)(a[0], offset, length);
        return 0;
    }

    private int UnmapBuffer(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        var unmap = (delegate* unmanaged[Cdecl]<uint, byte>)proc;
        var mapping = BoundMapping(context, a[0], out var name);
        if (mapping == null) return unmap(a[0]);
        int result;
        try
        {
            if (mapping.WritesOnUnmap) mapping.Write(guest, 0, mapping.Length);
        }
        finally
        {
            result = unmap(a[0]);
            context.Shared.BufferMappings.Remove(name);
            mapping.Release();
        }
        return result;
    }

    private int GetBufferPointerv(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        nint pointer = -1;
        ((delegate* unmanaged[Cdecl]<uint, uint, nint*, void>)proc)(a[0], a[1], &pointer);
        if (pointer == -1) return 0;
        var mapping = pointer == 0 ? null : BoundMapping(context, a[0], out _);
        var address = mapping?.Staging.Address ?? 0;
        guest.WritePointer(a.Pointer(2), address);
        return 0;
    }

    private int BufferData(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        var length = a.NativeInt(1);
        if (length < 0) return Flag(context, InvalidValue);
        if (length > int.MaxValue) return Flag(context, GL_OUT_OF_MEMORY);
        var address = a.Pointer(2);
        var size = address == 0 ? 0 : a.TransferLength(1);
        using var borrowed = address != 0 && size >= GuestMemory.ResidentInputThreshold
            ? guest.TryPinContiguousResidentInput(address, size) : null;
        var data = address == 0 || borrowed != null ? null : guest.Input(address, size);
        var mapping = BoundMapping(context, a[0], out var name);
        fixed (byte* ptr = data)
            ((delegate* unmanaged[Cdecl]<uint, nint, void*, uint, void>)proc)(a[0], length,
                borrowed != null ? (void*)borrowed.Segments[0].Pointer : ptr, a[3]);
        // On success BufferData implicitly unmaps the previous store.
        if (mapping != null && GetNativeBufferPointer(context, a[0]) != mapping.Native)
        {
            context.Shared.BufferMappings.Remove(name);
            mapping.Release();
        }
        return 0;
    }

    private int BufferSubData(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        var size = a.TransferLength(2);
        var address = a.Pointer(3);
        using var borrowed = size >= GuestMemory.ResidentInputThreshold
            ? guest.TryPinContiguousResidentInput(address, size) : null;
        var data = borrowed == null ? guest.Input(address, size) : null;
        fixed (byte* ptr = data)
            ((delegate* unmanaged[Cdecl]<uint, nint, nint, void*, void>)proc)(a[0], a.NativeInt(1), a.NativeInt(2),
                borrowed != null ? (void*)borrowed.Segments[0].Pointer : ptr);
        return 0;
    }

    private int DeleteBuffers(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        var data = guest.Input(a.Pointer(1), Count(a[0], 4))!;
        var names = MemoryMarshal.Cast<byte, uint>(data.AsSpan(0, (int)a[0] * 4));
        try
        {
            if (context.Shared.BufferMappings.Count != 0) FlushDeletedMappings(context, names, guest);
        }
        finally
        {
            fixed (uint* ptr = names)
                ((delegate* unmanaged[Cdecl]<int, uint*, void>)proc)(names.Length, ptr);
            foreach (var name in names)
                if (context.Shared.BufferMappings.Remove(name, out var mapping))
                    mapping.Release();
        }
        return 0;
    }

    private void FlushDeletedMappings(Context context, ReadOnlySpan<uint> names, GuestMemory guest)
    {
        var target = context.Version >= 3 ? (uint)GL_COPY_WRITE_BUFFER : ArrayBuffer;
        var previous = (uint)GetInteger(BufferBinding(target));
        var bind = (delegate* unmanaged[Cdecl]<uint, uint, void>)Gl("glBindBuffer");
        var isBuffer = (delegate* unmanaged[Cdecl]<uint, byte>)Gl("glIsBuffer");
        try
        {
            foreach (var name in names)
            {
                if (!context.Shared.BufferMappings.TryGetValue(name, out var mapping) ||
                    !mapping.WritesOnUnmap || isBuffer(name) == 0) continue;
                bind(target, name);
                if (GetNativeBufferPointer(context, target) == mapping.Native)
                    mapping.Write(guest, 0, mapping.Length);
            }
        }
        finally { bind(target, previous); }
    }
}
