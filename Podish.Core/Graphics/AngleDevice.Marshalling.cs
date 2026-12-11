using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Fiberish.Native;
using Fiberish.Core;
using static Podish.Core.Graphics.GlesOp;
using static Podish.Core.Graphics.GlToken;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class AngleDevice
{
    private const uint InvalidEnum = GL_INVALID_ENUM;
    private const uint InvalidValue = GL_INVALID_VALUE;
    private const uint InvalidOperation = GL_INVALID_OPERATION;
    private const uint ArrayBuffer = GL_ARRAY_BUFFER;
    private const uint ElementBuffer = GL_ELEMENT_ARRAY_BUFFER;
    private const uint PixelPackBuffer = GL_PIXEL_PACK_BUFFER, PixelUnpackBuffer = GL_PIXEL_UNPACK_BUFFER;
    private const uint PixelPackBufferBinding = GL_PIXEL_PACK_BUFFER_BINDING, PixelUnpackBufferBinding = GL_PIXEL_UNPACK_BUFFER_BINDING;
    private const uint PackAlignment = GL_PACK_ALIGNMENT, UnpackAlignment = GL_UNPACK_ALIGNMENT;

    private readonly record struct Attribute(int Size, uint Type, byte Normalized, int Stride, ulong Address, bool Integer);

    private nint Gl(string name) => _angle.Gl[Array.IndexOf(GlNames, name)];

    private int GetInteger(uint name)
    {
        int value = 0;
        ((delegate* unmanaged[Cdecl]<uint, int*, void>)Gl("glGetIntegerv"))(name, &value);
        return value;
    }

    private static int Flag(Context context, uint error)
    {
        if (context.Error == 0) context.Error = error;
        return 0;
    }

    private static int Count(uint count, uint elementBytes)
    {
        if ((int)count < 0) throw new GuestTransferException(Errno.EINVAL);
        var length = (ulong)count * elementBytes;
        if (length > GuestMemory.MaxTransfer) throw new GuestTransferException(Errno.E2BIG);
        return (int)length;
    }

    private int PixelBytes(Context context, uint width, uint height, uint depth, uint format, uint type,
        bool pack, bool volume = false)
    {
        if ((int)width < 0 || (int)height < 0 || (int)depth < 0) throw new GuestTransferException(Errno.EINVAL);
        var channels = format switch
        {
            GL_DEPTH_COMPONENT or GL_RED or GL_ALPHA or GL_LUMINANCE or GL_RED_INTEGER or GL_DEPTH_STENCIL => 1,
            GL_LUMINANCE_ALPHA or GL_RG or GL_RG_INTEGER => 2,
            GL_RGB or GL_RGB_INTEGER => 3,
            GL_RGBA or GL_BGRA_EXT or GL_RGBA_INTEGER => 4,
            _ => 0,
        };
        var pixelSize = type switch
        {
            GL_BYTE or GL_UNSIGNED_BYTE => channels,
            GL_SHORT or GL_UNSIGNED_SHORT or GL_HALF_FLOAT or GL_HALF_FLOAT_OES => 2 * channels,
            GL_INT or GL_UNSIGNED_INT or GL_FLOAT => 4 * channels,
            GL_UNSIGNED_SHORT_4_4_4_4 or GL_UNSIGNED_SHORT_5_5_5_1 or GL_UNSIGNED_SHORT_5_6_5 => channels == 0 ? 0 : 2,
            GL_UNSIGNED_INT_24_8 or GL_UNSIGNED_INT_2_10_10_10_REV or GL_UNSIGNED_INT_10F_11F_11F_REV or GL_UNSIGNED_INT_5_9_9_9_REV => channels == 0 ? 0 : 4,
            GL_FLOAT_32_UNSIGNED_INT_24_8_REV => channels == 0 ? 0 : 8, // FLOAT_32_UNSIGNED_INT_24_8_REV
            _ => 0,
        };
        if (pixelSize == 0)
        {
            Flag(context, InvalidEnum);
            throw new GuestTransferException(Errno.EINVAL);
        }
        if (width == 0 || height == 0 || depth == 0) return 0;
        var row = Count(width, (uint)pixelSize);
        var align = GetInteger(pack ? PackAlignment : UnpackAlignment);
        var subimage = context.Version >= 3 || (!pack && context.Managed != null);
        var rowLength = subimage ? GetInteger(pack ? (uint)GL_PACK_ROW_LENGTH : (uint)GL_UNPACK_ROW_LENGTH) : 0;
        var storedRow = rowLength == 0 ? row : Count((uint)rowLength, (uint)pixelSize);
        var stride = (storedRow + align - 1) & -align;
        var skipRows = subimage ? (uint)GetInteger(pack ? (uint)GL_PACK_SKIP_ROWS : (uint)GL_UNPACK_SKIP_ROWS) : 0;
        var skipPixels = subimage ? (uint)GetInteger(pack ? (uint)GL_PACK_SKIP_PIXELS : (uint)GL_UNPACK_SKIP_PIXELS) : 0;
        var imageHeight = volume ? (uint)GetInteger(GL_UNPACK_IMAGE_HEIGHT) : 0;
        var skipImages = volume ? (uint)GetInteger(GL_UNPACK_SKIP_IMAGES) : 0;
        var imageRows = (ulong)(depth - 1 + skipImages) * (imageHeight == 0 ? height : imageHeight);
        if (imageRows > (uint)GuestMemory.MaxTransfer / (uint)stride)
            throw new GuestTransferException(Errno.E2BIG);
        var bytes = (imageRows + height - 1 + skipRows) * (uint)stride +
                    (ulong)skipPixels * (uint)pixelSize + (uint)row;
        if (bytes > GuestMemory.MaxTransfer) throw new GuestTransferException(Errno.E2BIG);
        return (int)bytes;
    }

    private GuestMemory.PinnedResidentInput? TryBorrowTightTextureInput(Context context, GuestMemory guest,
        ulong address, int length)
    {
        // The byte count alone cannot distinguish all pixel-store layouts.
        if ((context.Version >= 3 || context.Managed != null) &&
            (GetInteger(GL_UNPACK_ROW_LENGTH) != 0 || GetInteger(GL_UNPACK_SKIP_ROWS) != 0 ||
             GetInteger(GL_UNPACK_SKIP_PIXELS) != 0))
            return null;
        return guest.TryPinContiguousResidentInput(address, length);
    }

    private int ReadPixels(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        var buffered = context.Version >= 3 && GetInteger(PixelPackBufferBinding) != 0;
        var size = buffered ? 0 : PixelBytes(context, a[2], a[3], 1, a[4], a[5], pack: true);
        var address = a.Pointer(6);
        var read = (delegate* unmanaged[Cdecl]<int, int, int, int, uint, uint, void*, void>)proc;
        if (!buffered && size >= GuestMemory.ResidentInputThreshold)
        {
            using var output = guest.TryPinContiguousResidentOutput(address, size);
            if (output != null)
            {
                read((int)a[0], (int)a[1], (int)a[2], (int)a[3], a[4], a[5],
                    (void*)output.Segments[0].Pointer);
                return 0;
            }
        }
        var bytes = buffered ? null : guest.Output(address, size);
        fixed (byte* ptr = bytes)
        {
            read((int)a[0], (int)a[1], (int)a[2], (int)a[3], a[4], a[5],
                buffered ? (void*)(nuint)address : ptr);
            guest.WriteOutput(address, bytes, size);
        }
        return 0;
    }

    private int StateCount(uint name) => name switch
    {
        GL_ALIASED_POINT_SIZE_RANGE or GL_ALIASED_LINE_WIDTH_RANGE or GL_DEPTH_RANGE or GL_MAX_VIEWPORT_DIMS => 2,
        GL_SCISSOR_BOX or GL_VIEWPORT or GL_COLOR_CLEAR_VALUE or GL_COLOR_WRITEMASK or GL_BLEND_COLOR => 4,
        GL_COMPRESSED_TEXTURE_FORMATS => Math.Max(0, GetInteger(GL_NUM_COMPRESSED_TEXTURE_FORMATS)), // COMPRESSED_TEXTURE_FORMATS
        GL_SHADER_BINARY_FORMATS => Math.Max(0, GetInteger(GL_NUM_SHADER_BINARY_FORMATS)), // SHADER_BINARY_FORMATS
        GL_PROGRAM_BINARY_FORMATS => Math.Max(0, GetInteger(GL_NUM_PROGRAM_BINARY_FORMATS)), // PROGRAM_BINARY_FORMATS_OES
        _ => 1,
    };

    private int UniformCount(uint program, int location)
    {
        var getProgram = (delegate* unmanaged[Cdecl]<uint, uint, int*, void>)Gl("glGetProgramiv");
        var getUniform = (delegate* unmanaged[Cdecl]<uint, uint, int, int*, int*, uint*, byte*, void>)Gl("glGetActiveUniform");
        var getLocation = (delegate* unmanaged[Cdecl]<uint, byte*, int>)Gl("glGetUniformLocation");
        int count = 0, maxLength = 0;
        getProgram(program, GL_ACTIVE_UNIFORMS, &count);
        getProgram(program, GL_ACTIVE_UNIFORM_MAX_LENGTH, &maxLength);
        if (location < 0 || count == 0 || maxLength <= 0 || maxLength > 65536) return 1;
        var name = new byte[maxLength + 20];
        fixed (byte* ptr = name)
        {
            for (uint i = 0; i < count; i++)
            {
                int length, elements;
                uint type;
                getUniform(program, i, maxLength, &length, &elements, &type, ptr);
                var components = type switch
                {
                    GL_FLOAT_VEC2 or GL_INT_VEC2 or GL_BOOL_VEC2 or GL_UNSIGNED_INT_VEC2 => 2,
                    GL_FLOAT_VEC3 or GL_INT_VEC3 or GL_BOOL_VEC3 or GL_UNSIGNED_INT_VEC3 => 3,
                    GL_FLOAT_VEC4 or GL_INT_VEC4 or GL_BOOL_VEC4 or GL_FLOAT_MAT2 or GL_UNSIGNED_INT_VEC4 => 4,
                    GL_FLOAT_MAT2x3 or GL_FLOAT_MAT3x2 => 6,
                    GL_FLOAT_MAT2x4 or GL_FLOAT_MAT4x2 => 8,
                    GL_FLOAT_MAT3 => 9,
                    GL_FLOAT_MAT3x4 or GL_FLOAT_MAT4x3 => 12,
                    GL_FLOAT_MAT4 => 16,
                    _ => 1,
                };
                if (getLocation(program, ptr) == location) return components;
                if (elements <= 1) continue;

                // ANGLE names array uniforms with [0], followed by any struct field suffix.
                var zeroIndex = name.AsSpan(0, length).LastIndexOf("[0]"u8);
                if (zeroIndex < 0) continue;
                var suffix = name.AsSpan(zeroIndex + 3, length - zeroIndex - 3).ToArray();
                for (var element = 1; element < elements; element++)
                {
                    var digits = System.Text.Encoding.ASCII.GetBytes(element.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var end = zeroIndex + 1 + digits.Length;
                    digits.CopyTo(name.AsSpan(zeroIndex + 1));
                    name[end++] = (byte)']';
                    suffix.CopyTo(name.AsSpan(end));
                    name[end + suffix.Length] = 0;
                    if (getLocation(program, ptr) == location) return components;
                }
            }
        }
        return 1;
    }

    private int PixelStorei(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        var valid = a[0] is PackAlignment or UnpackAlignment ||
                    ((context.Version >= 3 || context.Managed != null) && a[0] is GL_UNPACK_ROW_LENGTH or GL_UNPACK_SKIP_ROWS or GL_UNPACK_SKIP_PIXELS) ||
                    (context.Version >= 3 && a[0] is GL_PACK_ROW_LENGTH or GL_PACK_SKIP_ROWS or GL_PACK_SKIP_PIXELS or GL_UNPACK_SKIP_IMAGES or GL_UNPACK_IMAGE_HEIGHT);
        if (!valid)
            return Flag(context, InvalidEnum);
        ((delegate* unmanaged[Cdecl]<uint, int, void>)proc)(a[0], (int)a[1]);
        return 0;
    }

    private static int BindBuffer(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        if (context.Version < 3 && a[0] is not (ArrayBuffer or ElementBuffer)) return Flag(context, InvalidEnum);
        ((delegate* unmanaged[Cdecl]<uint, uint, void>)proc)(a[0], a[1]);
        return 0;
    }

    private static readonly byte[][] ManagedExtensions =
    [
        "GL_OES_EGL_image\0"u8.ToArray(),
        "GL_OES_EGL_image_external\0"u8.ToArray(),
        "GL_EXT_texture_format_BGRA8888\0"u8.ToArray(),
        "GL_EXT_unpack_subimage\0"u8.ToArray(),
    ];

    // These extensions add formats to existing, generated GL entry points;
    // do not expose other native extension entry points through this bridge.
    private byte[][] Extensions(Context context)
    {
        if (context.Managed != null) return ManagedExtensions;
        if (context.ReaderExtensions != null) return context.ReaderExtensions;
        var names = new List<byte[]>();
        if (context.LinearReader != null)
            names.Add("GL_OES_EGL_image_external\0"u8.ToArray());
        var pointer = ((delegate* unmanaged[Cdecl]<uint, byte*>)Gl("glGetString"))(GL_EXTENSIONS);
        string? native = Marshal.PtrToStringUTF8((nint)pointer);
        if (context.LinearReader != null && native != null && native.Split(' ').Contains("GL_OES_rgb8_rgba8"))
            names.Add("GL_OES_rgb8_rgba8\0"u8.ToArray());
        // ASTC LDR adds formats to the existing generated image/storage APIs.
        // Do not advertise HDR or sliced-3D capabilities of the host here.
        if (_angle.HasQualifiedAstcPboPath && native != null &&
            native.Split(' ').Contains("GL_KHR_texture_compression_astc_ldr"))
            names.Add("GL_KHR_texture_compression_astc_ldr\0"u8.ToArray());
        return context.ReaderExtensions = names.ToArray();
    }

    private static bool IsAstcLdrFormat(uint format) =>
        format is >= 0x93b0 and <= 0x93bd or >= 0x93d0 and <= 0x93dd;

    private bool TryFilterLegacyZinkAstc(Context context, uint op, GlesArgs a, GuestMemory guest, out int result)
    {
        result = 0;
        // An explicitly selected legacy host library has no qualified
        // compressed PBO path. Keep the four uploads and immutable ASTC
        // calls unavailable, rather than returning fake success.
        int formatArg = op switch
        {
            GlCompressedTexImage2D or GlCompressedTexImage3D or GlTexStorage2D or GlTexStorage3D => 2,
            GlCompressedTexSubImage2D => 6,
            GlCompressedTexSubImage3D => 8,
            _ => -1,
        };
        if (formatArg >= 0 && IsAstcLdrFormat(a[formatArg]))
        {
            result = Flag(context, InvalidEnum);
            return true;
        }
        if (op is not (GlGetBooleanv or GlGetFloatv or GlGetIntegerv or GlGetInteger64v) ||
            a[0] is not (GL_NUM_COMPRESSED_TEXTURE_FORMATS or GL_COMPRESSED_TEXTURE_FORMATS))
            return false;

        // Match the filtered extension string in every GLES state query
        // representation, preserving all native non-ASTC formats.
        int count = GetInteger(GL_NUM_COMPRESSED_TEXTURE_FORMATS);
        if (count < 0 || count > 4096) throw new GuestTransferException(Errno.E2BIG);
        var formats = new int[count];
        if (count != 0)
        {
            fixed (int* data = formats)
                ((delegate* unmanaged[Cdecl]<uint, int*, void>)Gl("glGetIntegerv"))(GL_COMPRESSED_TEXTURE_FORMATS, data);
        }
        int retained = 0;
        foreach (int format in formats)
            if (!IsAstcLdrFormat((uint)format))
                formats[retained++] = format;
        ReadOnlySpan<int> values = a[0] == GL_NUM_COMPRESSED_TEXTURE_FORMATS
            ? new ReadOnlySpan<int>(in retained) : formats.AsSpan(0, retained);
        switch (op)
        {
            case GlGetBooleanv: WriteLegacyFormatValues<byte>(a.Pointer(1), guest, values); break;
            case GlGetFloatv: WriteLegacyFormatValues<float>(a.Pointer(1), guest, values); break;
            case GlGetIntegerv: guest.Write(a.Pointer(1), MemoryMarshal.AsBytes(values)); break;
            case GlGetInteger64v: WriteLegacyFormatValues<long>(a.Pointer(1), guest, values); break;
        }
        return true;
    }

    private static void WriteLegacyFormatValues<T>(ulong address, GuestMemory guest, ReadOnlySpan<int> values)
        where T : unmanaged, INumberBase<T>
    {
        T[] converted = new T[values.Length];
        for (int i = 0; i < values.Length; i++)
            converted[i] = T.CreateChecked(typeof(T) == typeof(byte) ? (values[i] != 0 ? 1 : 0) : values[i]);
        guest.Write(address, MemoryMarshal.AsBytes(converted.AsSpan()));
    }

    private ReadOnlySpan<byte> ExtensionString(Context context)
    {
        if (context.Managed != null) return ManagedExtensionString;
        return context.ReaderExtensionString ??= System.Text.Encoding.ASCII.GetBytes(
            string.Join(' ', Extensions(context).Select(name => System.Text.Encoding.ASCII.GetString(name[..^1]))) + '\0');
    }

    private static readonly byte[] ManagedExtensionString = System.Text.Encoding.ASCII.GetBytes(
        string.Join(' ', ManagedExtensions.Select(name => System.Text.Encoding.ASCII.GetString(name[..^1]))) + '\0');

    private static bool IsBridgeState(uint name) => name is GL_MAJOR_VERSION or GL_MINOR_VERSION or GL_NUM_EXTENSIONS;

    private int WriteBridgeState<T>(Context context, uint name, ulong address, GuestMemory guest)
        where T : unmanaged, INumberBase<T>
    {
        if (context.Version < 3) return Flag(context, InvalidEnum);
        int reported = name switch
        {
            GL_MAJOR_VERSION => (int)context.Version,
            GL_MINOR_VERSION => 0, // GL_MINOR_VERSION: the wire exposes only GLES 3.0
            _ => Extensions(context).Length,
        };
        T value = T.CreateChecked(typeof(T) == typeof(byte) ? (reported != 0 ? 1 : 0) : reported);
        guest.Write(address, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));
        return 0;
    }

    // Mesa can return a higher compatible context than was requested.
    // Only advertise the API actually implemented by the guest bridge.
    private static ReadOnlySpan<byte> ReportedString(Context context, uint name, byte* pointer)
    {
        int length = 0;
        while (length < 511 && pointer[length] != 0) length++;
        ReadOnlySpan<byte> text = new(pointer, length);
        if (name == GL_VERSION)
        {
            if (context.Version == 2 && !text.StartsWith("OpenGL ES 2.0"u8))
                return "OpenGL ES 2.0 Podish bridge"u8;
            if (context.Version == 3 && !text.StartsWith("OpenGL ES 3.0"u8))
                return "OpenGL ES 3.0 Podish bridge"u8;
        }
        if (name == GL_SHADING_LANGUAGE_VERSION)
        {
            if (context.Version == 2 && !text.StartsWith("OpenGL ES GLSL ES 1.0"u8))
                return "OpenGL ES GLSL ES 1.00 Podish bridge"u8;
            if (context.Version == 3 && !text.StartsWith("OpenGL ES GLSL ES 3.00"u8))
                return "OpenGL ES GLSL ES 3.00 Podish bridge"u8;
        }
        return text;
    }

    private static int UnsupportedGl(Context context, uint op)
    {
        Flag(context, InvalidOperation);
        return op switch
        {
            GlClientWaitSync => GL_WAIT_FAILED,
            GlGetStringi => -(int)Errno.EINVAL,
            _ => 0,
        };
    }

    private static bool IsStringName(uint name) => name is GL_VENDOR or GL_RENDERER or GL_VERSION or GL_EXTENSIONS or GL_SHADING_LANGUAGE_VERSION;

    // New pointer-return ABI for compiler-free GLES thunks. The legacy
    // copy-out glGetString/ioctl cases remain unchanged.
    private int GetGeneratedString(Session session, FiberTask task, uint contextId, Context context,
        bool indexed, GlesArgs a, GuestMemory guest)
    {
        uint name = a[0], index = indexed ? a[1] : 0;
        ulong output = a.Pointer(2);
        if (!indexed && !IsStringName(name))
        {
            Flag(context, InvalidEnum);
            return -(int)Errno.EINVAL;
        }
        if (indexed && context.Version < 3)
        {
            UnsupportedGl(context, GlGetStringi);
            return -(int)Errno.EINVAL;
        }
        if (!session.Strings.TryGet(task, contextId, name, index, indexed, out ulong address))
        {
            scoped ReadOnlySpan<byte> text;
            Span<byte> scratch = stackalloc byte[512];
            if (indexed)
            {
                if (name != GL_EXTENSIONS || index >= Extensions(context).Length)
                {
                    Flag(context, name != GL_EXTENSIONS ? InvalidEnum : InvalidValue);
                    return -(int)Errno.EINVAL;
                }
                text = Extensions(context)[index];
            }
            else if (name == GL_EXTENSIONS)
                text = ExtensionString(context);
            else
            {
                var pointer = ((delegate* unmanaged[Cdecl]<uint, byte*>)Gl("glGetString"))(name);
                if (pointer == null) return -(int)Errno.EINVAL;
                var reported = ReportedString(context, name, pointer);
                int length = reported.Length;
                reported.CopyTo(scratch);
                scratch[length] = 0;
                text = scratch[..(length + 1)];
            }
            address = session.Strings.Store(task, contextId, name, index, indexed, text);
            if (address == 0) return -(int)Errno.ENOMEM;
        }
        guest.WritePointer(output, address);
        return 0;
    }

    private int GetString(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        if (a[2] == 0) return -(int)Errno.EINVAL;
        if (!IsStringName(a[0]))
        {
            Flag(context, InvalidEnum);
            return -(int)Errno.EINVAL;
        }
        if (a[0] == GL_EXTENSIONS)
        {
            ReadOnlySpan<byte> extensions = ExtensionString(context);
            if (a[2] < extensions.Length) return -(int)Errno.EINVAL;
            guest.Write(a.Pointer(1), extensions);
            return 0;
        }
        var text = ((delegate* unmanaged[Cdecl]<uint, byte*>)proc)(a[0]);
        if (text == null) return -(int)Errno.EINVAL;
        var reported = ReportedString(context, a[0], text);
        var length = (int)Math.Min(a[2] - 1, (uint)reported.Length);
        if (a.Pointer(1) > ulong.MaxValue - (uint)length) throw new GuestTransferException(Errno.EFAULT);
        guest.Write(a.Pointer(1), reported[..length]);
        guest.Write(a.Pointer(1) + (uint)length, "\0"u8);
        return 0;
    }

    private int GetStringi(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        if (a[0] != GL_EXTENSIONS || a[1] >= Extensions(context).Length)
        {
            Flag(context, a[0] != GL_EXTENSIONS ? InvalidEnum : InvalidValue);
            return -(int)Errno.EINVAL;
        }
        var text = Extensions(context)[a[1]];
        if (a[3] < text.Length) return -(int)Errno.EINVAL;
        guest.Write(a.Pointer(2), text);
        return 0;
    }

    private int ShaderSource(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        if (a[1] > 1024) return Flag(context, InvalidValue);
        var count = (int)a[1];
        Span<ulong> addresses = stackalloc ulong[count];
        guest.ReadPointers(a.Pointer(2), addresses);
        Span<int> lengths = stackalloc int[count];
        if (a.Pointer(3) == 0) lengths.Fill(-1);
        else guest.Read(a.Pointer(3), MemoryMarshal.AsBytes(lengths));
        var pins = new GCHandle[count];
        var strings = stackalloc nint[count];
        var segments = context.ExternalPrograms == null ? null : new byte[count][];
        var total = 0;
        var sourceLength = 0;
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (lengths[i] > GuestMemory.MaxString) throw new GuestTransferException(Errno.E2BIG);
                var text = lengths[i] < 0 ? guest.String(addresses[i]) : guest.Input(addresses[i], lengths[i]);
                if (text == null) throw new GuestTransferException(Errno.EFAULT);
                total += text.Length;
                if (total > GuestMemory.MaxTransfer) throw new GuestTransferException(Errno.E2BIG);
                if (segments != null)
                {
                    segments[i] = text;
                    sourceLength += lengths[i] < 0 ? text.Length - 1 : lengths[i];
                }
                pins[i] = GCHandle.Alloc(text, GCHandleType.Pinned);
                strings[i] = pins[i].AddrOfPinnedObject();
            }
            if (context.ExternalPrograms is { } state && segments != null && IsShader(a[0]))
            {
                var source = new byte[sourceLength];
                var offset = 0;
                for (int i = 0; i < segments.Length; i++)
                {
                    var length = lengths[i] < 0 ? segments[i].Length - 1 : lengths[i];
                    segments[i].AsSpan(0, length).CopyTo(source.AsSpan(offset));
                    offset += length;
                }
                if (ExternalImageShader.TryRewrite(source, out var rewritten, out var externalUniforms))
                {
                    fixed (byte* ptr = rewritten!)
                    {
                        var text = (nint)ptr;
                        var length = rewritten!.Length;
                        ((delegate* unmanaged[Cdecl]<uint, int, nint*, int*, void>)proc)(a[0], 1, &text, &length);
                    }
                    state.ShaderRewrites[a[0]] = new ShaderRewrite(source, externalUniforms!);
                    return 0;
                }
                state.ShaderRewrites.Remove(a[0]);
            }
            fixed (int* size = lengths)
                ((delegate* unmanaged[Cdecl]<uint, int, nint*, int*, void>)proc)(a[0], count, strings, size);
        }
        finally
        {
            foreach (var pin in pins)
                if (pin.IsAllocated) pin.Free();
        }
        return 0;
    }

    private int VertexAttribPointer(Context context, nint proc, GlesArgs a, GuestMemory guest) =>
        VertexAttribPointer(context, proc, a[0], (int)a[1], a[2], (byte)a[3], (int)a[4], a.Pointer(5), integer: false);

    private int VertexAttribIPointer(Context context, nint proc, GlesArgs a, GuestMemory guest) =>
        VertexAttribPointer(context, proc, a[0], (int)a[1], a[2], 0, (int)a[3], a.Pointer(4), integer: true);

    private int VertexAttribPointer(Context context, nint proc, uint index, int size, uint type,
        byte normalized, int stride, ulong address, bool integer)
    {
        if (index >= GetInteger(GL_MAX_VERTEX_ATTRIBS) || size is < 1 or > 4 || stride < 0)
            return Flag(context, InvalidValue);
        if (AttributeTypeSize(type) == 0 ||
            (context.Version < 3 && type is not (GL_BYTE or GL_UNSIGNED_BYTE or GL_SHORT or GL_UNSIGNED_SHORT or GL_FLOAT or GL_FIXED)) ||
            (integer && type is not (GL_BYTE or GL_UNSIGNED_BYTE or GL_SHORT or GL_UNSIGNED_SHORT or GL_INT or GL_UNSIGNED_INT)))
            return Flag(context, InvalidEnum);
        if (type is GL_UNSIGNED_INT_2_10_10_10_REV or GL_INT_2_10_10_10_REV && size != 4) return Flag(context, InvalidOperation);

        var attribute = new Attribute(size, type, normalized, stride, address, integer);
        var client = GetInteger(GL_ARRAY_BUFFER_BINDING) == 0;
        if (!DefaultVertexArray(context))
        {
            // A non-default VAO never stores client pointers.
            if (client && address != 0) return Flag(context, InvalidOperation);
            SetAttribute(proc, index, attribute, (nint)address);
        }
        else
        {
            SetAttribute(proc, index, attribute, client ? 0 : (nint)address);
            if (client) context.Attributes[index] = attribute;
            else context.Attributes.Remove(index);
        }
        return 0;
    }

    private int GetVertexAttribPointerv(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        nint pointer = -1;
        ((delegate* unmanaged[Cdecl]<uint, uint, nint*, void>)proc)(a[0], a[1], &pointer);
        if (pointer == -1) return 0;
        ulong address = DefaultVertexArray(context) && context.Attributes.TryGetValue(a[0], out var attribute)
            ? attribute.Address
            : GetAttributeInteger(a[0], GL_VERTEX_ATTRIB_ARRAY_BUFFER_BINDING /* GL_VERTEX_ATTRIB_ARRAY_BUFFER_BINDING */) != 0
                ? (ulong)(nuint)pointer : 0;
        guest.WritePointer(a.Pointer(2), address);
        return 0;
    }

    private int DrawArrays(Context context, nint proc, GlesArgs a, GuestMemory guest) =>
        DrawArrays(context, proc, a[0], (int)a[1], (int)a[2], 1, instanced: false, guest);

    private int DrawArraysInstanced(Context context, nint proc, GlesArgs a, GuestMemory guest) =>
        DrawArrays(context, proc, a[0], (int)a[1], (int)a[2], (int)a[3], instanced: true, guest);

    private int DrawArrays(Context context, nint proc, uint mode, int first, int count, int instances,
        bool instanced, GuestMemory guest)
    {
        if (first < 0 || count < 0 || instances < 0 || (long)first + count > int.MaxValue)
            return Flag(context, InvalidValue);
        var arrays = ClientArrays(context, guest, first + count - 1, count, instances);
        try
        {
            if (instanced) ((delegate* unmanaged[Cdecl]<uint, int, int, int, void>)proc)(mode, first, count, instances);
            else ((delegate* unmanaged[Cdecl]<uint, int, int, void>)proc)(mode, first, count);
        }
        finally { ResetClientArrays(arrays); }
        return 0;
    }

    private int DrawElements(Context context, nint proc, GlesArgs a, GuestMemory guest) =>
        DrawElements(context, proc, GlDrawElements, a[0], (int)a[1], a[2], a.Pointer(3), 1, 0, 0, guest);

    private int DrawElementsInstanced(Context context, nint proc, GlesArgs a, GuestMemory guest) =>
        DrawElements(context, proc, GlDrawElementsInstanced, a[0], (int)a[1], a[2], a.Pointer(3), (int)a[4], 0, 0, guest);

    private int DrawRangeElements(Context context, nint proc, GlesArgs a, GuestMemory guest)
    {
        // The range is a hint for a valid draw; neither ES3 nor ES2
        // requires drivers to check every index against it. Keep the
        // end/start validation, guest-memory marshalling and the outer
        // native reader/writer draw lifetime handling.
        bool es2 = context.Version == 2;
        return DrawElements(context, es2 ? Gl("glDrawElements") : proc,
            es2 ? GlDrawElements : GlDrawRangeElements, a[0], (int)a[3], a[4],
            a.Pointer(5), 1, a[1], a[2], guest);
    }

    private int DrawElements(Context context, nint proc, int op, uint mode, int count, uint type,
        ulong address, int instances, uint start, uint end, GuestMemory guest)
    {
        if (count < 0 || instances < 0 || end < start) return Flag(context, InvalidValue);
        var elementSize = type switch { GL_UNSIGNED_BYTE => 1, GL_UNSIGNED_SHORT => 2, GL_UNSIGNED_INT when context.Version >= 3 => 4, _ => 0 };
        if (elementSize == 0) return Flag(context, InvalidEnum);
        var buffered = GetInteger(GL_ELEMENT_ARRAY_BUFFER_BINDING) != 0;
        var clientArrays = HasClientArrays(context);
        if (count == 0 || instances == 0 || (buffered && !clientArrays))
        {
            CallDrawElements(proc, op, mode, count, type, buffered ? (void*)(nuint)address : null, instances, start, end);
            return 0;
        }

        var length = Count((uint)count, (uint)elementSize);
        byte[] indices;
        if (buffered)
        {
            // Read the indices to determine how much client vertex data to copy.
            var map = (delegate* unmanaged[Cdecl]<uint, nint, nint, uint, void*>)
                (context.Version >= 3 ? Gl("glMapBufferRange") : _angle.MapBufferRange);
            var unmap = (delegate* unmanaged[Cdecl]<uint, byte>)
                (context.Version >= 3 ? Gl("glUnmapBuffer") : _angle.UnmapBuffer);
            if (map == null || unmap == null) return Flag(context, InvalidOperation);
            var mapped = map(ElementBuffer, (nint)address, length, GL_MAP_READ_BIT);
            if (mapped == null) return Flag(context, InvalidOperation);
            try { indices = new ReadOnlySpan<byte>(mapped, length).ToArray(); }
            finally { unmap(ElementBuffer); }
        }
        else
            indices = guest.Input(address, length)!;

        List<(uint Index, Attribute Layout, GCHandle Pin)>? arrays = null;
        if (clientArrays)
        {
            var restartEnabled = context.Version >= 3 &&
                ((delegate* unmanaged[Cdecl]<uint, byte>)Gl("glIsEnabled"))(GL_PRIMITIVE_RESTART_FIXED_INDEX) != 0;
            var restart = uint.MaxValue >> (32 - elementSize * 8);
            long max = -1;
            for (var i = 0; i < length; i += elementSize)
            {
                uint index = elementSize switch
                {
                    1 => indices[i],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(indices.AsSpan(i, 2)),
                    _ => BinaryPrimitives.ReadUInt32LittleEndian(indices.AsSpan(i, 4)),
                };
                if (!restartEnabled || index != restart) max = Math.Max(max, index);
            }
            arrays = ClientArrays(context, guest, max, count, instances);
        }
        try
        {
            fixed (byte* data = indices)
                CallDrawElements(proc, op, mode, count, type, buffered ? (void*)(nuint)address : data, instances, start, end);
        }
        finally { ResetClientArrays(arrays); }
        return 0;
    }

    private static void CallDrawElements(nint proc, int op, uint mode, int count, uint type, void* indices,
        int instances, uint start, uint end)
    {
        switch (op)
        {
            case GlDrawElementsInstanced:
                ((delegate* unmanaged[Cdecl]<uint, int, uint, void*, int, void>)proc)(mode, count, type, indices, instances);
                break;
            case GlDrawRangeElements:
                ((delegate* unmanaged[Cdecl]<uint, uint, uint, int, uint, void*, void>)proc)(mode, start, end, count, type, indices);
                break;
            default:
                ((delegate* unmanaged[Cdecl]<uint, int, uint, void*, void>)proc)(mode, count, type, indices);
                break;
        }
    }

    private static int AttributeTypeSize(uint type) => type switch
    {
        GL_BYTE or GL_UNSIGNED_BYTE => 1,
        GL_SHORT or GL_UNSIGNED_SHORT or GL_HALF_FLOAT => 2,
        GL_INT or GL_UNSIGNED_INT or GL_FLOAT or GL_FIXED or GL_UNSIGNED_INT_2_10_10_10_REV or GL_INT_2_10_10_10_REV => 4,
        _ => 0,
    };

    private static void SetAttribute(nint proc, uint index, Attribute a, nint address)
    {
        if (a.Integer)
            ((delegate* unmanaged[Cdecl]<uint, int, uint, int, nint, void>)proc)(index, a.Size, a.Type, a.Stride, address);
        else
            ((delegate* unmanaged[Cdecl]<uint, int, uint, byte, int, nint, void>)proc)
                (index, a.Size, a.Type, a.Normalized, a.Stride, address);
    }

    private int GetAttributeInteger(uint index, uint pname)
    {
        int value = 0;
        ((delegate* unmanaged[Cdecl]<uint, uint, int*, void>)Gl("glGetVertexAttribiv"))(index, pname, &value);
        return value;
    }

    private bool DefaultVertexArray(Context context) => context.Version < 3 || GetInteger(GL_VERTEX_ARRAY_BINDING) == 0;

    private bool HasClientArrays(Context context) =>
        context.Attributes.Count != 0 && DefaultVertexArray(context) &&
        context.Attributes.Any(entry => GetAttributeInteger(entry.Key, GL_VERTEX_ATTRIB_ARRAY_ENABLED) != 0);

    private List<(uint Index, Attribute Layout, GCHandle Pin)>? ClientArrays(
        Context context, GuestMemory guest, long maxVertex, int count, int instances)
    {
        if (count == 0 || instances == 0 || maxVertex < 0 || context.Attributes.Count == 0 ||
            !DefaultVertexArray(context)) return null;
        List<(uint, Attribute, GCHandle)>? arrays = null;
        var total = 0L;
        try
        {
            foreach (var (index, attribute) in context.Attributes)
            {
                if (GetAttributeInteger(index, GL_VERTEX_ATTRIB_ARRAY_ENABLED) == 0) continue;
                var size = attribute.Type is GL_UNSIGNED_INT_2_10_10_10_REV or GL_INT_2_10_10_10_REV ? 4 : attribute.Size * AttributeTypeSize(attribute.Type);
                var stride = attribute.Stride == 0 ? size : attribute.Stride;
                var divisor = context.Version >= 3 ? (uint)GetAttributeInteger(index, GL_VERTEX_ATTRIB_ARRAY_DIVISOR) : 0;
                var last = divisor == 0 ? maxVertex : (instances - 1) / divisor;
                var bytes = last * stride + size;
                total += bytes;
                if (total > GuestMemory.MaxTransfer) throw new GuestTransferException(Errno.E2BIG);
                var data = guest.Input(attribute.Address, (int)bytes)!;
                arrays ??= [];
                arrays.Add((index, attribute, GCHandle.Alloc(data, GCHandleType.Pinned)));
            }
            if (arrays != null) SetClientArrays(arrays, reset: false);
            return arrays;
        }
        catch
        {
            if (arrays != null)
                foreach (var (_, _, pin) in arrays) pin.Free();
            throw;
        }
    }

    private void SetClientArrays(List<(uint Index, Attribute Layout, GCHandle Pin)> arrays, bool reset)
    {
        var bind = (delegate* unmanaged[Cdecl]<uint, uint, void>)Gl("glBindBuffer");
        var previous = (uint)GetInteger(GL_ARRAY_BUFFER_BINDING);
        if (previous != 0) bind(ArrayBuffer, 0);
        foreach (var (index, layout, pin) in arrays)
            SetAttribute(Gl(layout.Integer ? "glVertexAttribIPointer" : "glVertexAttribPointer"),
                index, layout, reset ? 0 : pin.AddrOfPinnedObject());
        if (previous != 0) bind(ArrayBuffer, previous);
    }

    private void ResetClientArrays(List<(uint Index, Attribute Layout, GCHandle Pin)>? arrays)
    {
        if (arrays == null) return;
        SetClientArrays(arrays, reset: true);
        foreach (var (_, _, pin) in arrays) pin.Free();
    }
}
