using System.Runtime.InteropServices;
using Fiberish.Native;
using Microsoft.Extensions.Logging;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class AngleDevice
{
    // TF-specific entry points plus shared buffer/query calls only when
    // their actual target is transform feedback (not UBOs or occlusion).
    private static bool IsTransformFeedbackCall(uint op, GlesArgs a) => op switch
    {
        239 or 240 or 243 or 244 or >= 296 and <= 301 => true,
        67 or 76 or 77 or 123 or 220 or 221 or 232 or 233 or 241 or 242 or 284
            => a[0] == 0x8C8E, // GL_TRANSFORM_FEEDBACK_BUFFER
        267 => a[0] == 0x8C8E || a[1] == 0x8C8E, // glCopyBufferSubData
        216 or 217 or 218 => a[0] == 0x8C88, // GL_TRANSFORM_FEEDBACK_PRIMITIVES_WRITTEN
        238 or 283 => a[0] is 0x8C8F or 0x8C84 or 0x8C85, // indexed TF buffer queries
        _ => false,
    };

    private int RejectTransformFeedback(Context context, uint op)
    {
        _logger.LogWarning("Zink GLES3: {Call} requires unsupported transform feedback (GL_INVALID_OPERATION)",
            GlNames[(int)op - GlFirst]);
        return Flag(context, InvalidOperation);
    }

    private int FenceSync(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        if (_nextSync > int.MaxValue) return Flag(context, 0x0505);
        var native = ((delegate* unmanaged[Cdecl]<uint, uint, nint>)proc)(a[0], a[1]);
        if (native == 0) return 0;
        var id = _nextSync++;
        context.Shared.Syncs.Add(id, native);
        return (int)id;
    }

    private int UniformBlockCount(uint program, uint index, uint pname)
    {
        if (pname != 0x8A43) return 1; // GL_UNIFORM_BLOCK_ACTIVE_UNIFORM_INDICES
        int count = 0;
        ((delegate* unmanaged[Cdecl]<uint, uint, uint, int*, void>)Gl("glGetActiveUniformBlockiv"))
            (program, index, 0x8A42, &count);
        return Count((uint)count, 4) / 4;
    }

    private static int GetUniformIndices(Context context, nint proc, GlesArgs a, GuestMemory guest) =>
        DispatchStringArray(context, proc, a, guest, uniformIndices: true);

    private static int TransformFeedbackVaryings(Context context, nint proc, GlesArgs a, GuestMemory guest) =>
        DispatchStringArray(context, proc, a, guest, uniformIndices: false);

    private static int DispatchStringArray(Context context, nint proc, GlesArgs a, GuestMemory guest, bool uniformIndices)
    {
        var count = (int)a[1];
        if (count < 0) return Flag(context, InvalidValue);
        var bytes = Count(a[1], 4);
        var addresses = guest.PointerArray(a.Pointer(2), count);
        var indices = uniformIndices ? guest.Output(a.Pointer(3), bytes) : null;
        var names = new nint[count];
        var pins = new GCHandle[count];
        try
        {
            var total = 0;
            for (var i = 0; i < count; i++)
            {
                var text = guest.String(addresses[i]);
                total += text.Length;
                if (total > GuestMemory.MaxTransfer) throw new GuestTransferException(Errno.E2BIG);
                pins[i] = GCHandle.Alloc(text, GCHandleType.Pinned);
                names[i] = pins[i].AddrOfPinnedObject();
            }
            fixed (nint* strings = names)
            fixed (byte* output = indices)
            {
                if (uniformIndices)
                    ((delegate* unmanaged[Cdecl]<uint, int, nint*, byte*, void>)proc)(a[0], count, strings, output);
                else
                    ((delegate* unmanaged[Cdecl]<uint, int, nint*, uint, void>)proc)(a[0], count, strings, a[3]);
            }
            if (uniformIndices) guest.WriteOutput(a.Pointer(3), indices, bytes);
        }
        finally
        {
            foreach (var pin in pins)
                if (pin.IsAllocated) pin.Free();
        }
        return 0;
    }
}
