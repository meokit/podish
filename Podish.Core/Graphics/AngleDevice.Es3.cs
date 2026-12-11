using System.Runtime.InteropServices;
using Fiberish.Native;
using Microsoft.Extensions.Logging;
using static Podish.Core.Graphics.GlesOp;
using static Podish.Core.Graphics.GlToken;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class AngleDevice
{
    // TF-specific entry points plus shared buffer/query calls only when
    // their actual target is transform feedback (not UBOs or occlusion).
    private static bool IsTransformFeedbackCall(uint op, GlesArgs a) => op switch
    {
        GlBeginTransformFeedback or GlEndTransformFeedback or GlTransformFeedbackVaryings or GlGetTransformFeedbackVarying or >= GlBindTransformFeedback and <= GlResumeTransformFeedback => true,
        GlBindBuffer or GlBufferData or GlBufferSubData or GlGetBufferParameteriv or GlUnmapBuffer or GlGetBufferPointerv or GlMapBufferRange or GlFlushMappedBufferRange or GlBindBufferRange or GlBindBufferBase or GlGetBufferParameteri64v
            => a[0] == GL_TRANSFORM_FEEDBACK_BUFFER,
        GlCopyBufferSubData => a[0] == GL_TRANSFORM_FEEDBACK_BUFFER || a[1] == GL_TRANSFORM_FEEDBACK_BUFFER, // glCopyBufferSubData
        GlBeginQuery or GlEndQuery or GlGetQueryiv => a[0] == GL_TRANSFORM_FEEDBACK_PRIMITIVES_WRITTEN,
        GlGetIntegeri_v or GlGetInteger64i_v => a[0] is GL_TRANSFORM_FEEDBACK_BUFFER_BINDING or GL_TRANSFORM_FEEDBACK_BUFFER_START or GL_TRANSFORM_FEEDBACK_BUFFER_SIZE, // indexed TF buffer queries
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
        if (_nextSync > int.MaxValue) return Flag(context, GL_OUT_OF_MEMORY);
        var native = ((delegate* unmanaged[Cdecl]<uint, uint, nint>)proc)(a[0], a[1]);
        if (native == 0) return 0;
        var id = _nextSync++;
        context.Shared.Syncs.Add(id, native);
        return (int)id;
    }

    private int UniformBlockCount(uint program, uint index, uint pname)
    {
        if (pname != GL_UNIFORM_BLOCK_ACTIVE_UNIFORM_INDICES) return 1;
        int count = 0;
        ((delegate* unmanaged[Cdecl]<uint, uint, uint, int*, void>)Gl("glGetActiveUniformBlockiv"))
            (program, index, GL_UNIFORM_BLOCK_ACTIVE_UNIFORMS, &count);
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
