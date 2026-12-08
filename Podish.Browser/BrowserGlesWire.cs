using System.Buffers.Binary;

namespace Podish.Browser;

// Wire-only operations shared by the browser dispatcher and transport tests.
// Guest GLsync values are positive, opaque tokens, never ANGLE Wasm handles.
internal static class BrowserGlesWire
{
    internal sealed class SyncTokens
    {
        private long _next = 1;
        private readonly Dictionary<int, (int Group, uint Native)> _tokens = [];

        internal int Add(int group, uint native)
        {
            if (native == 0 || _next > int.MaxValue) return 0;
            int token = (int)_next++;
            _tokens.Add(token, (group, native));
            return token;
        }

        internal bool TryResolve(int group, ulong token, out uint native)
        {
            if (token <= int.MaxValue && _tokens.TryGetValue((int)token, out var entry) && entry.Group == group)
            {
                native = entry.Native;
                return true;
            }
            native = 0;
            return false;
        }

        internal void Remove(int token) => _tokens.Remove(token);

        internal void ReleaseGroup(int group)
        {
            foreach (int token in _tokens.Where(entry => entry.Value.Group == group).Select(entry => entry.Key).ToArray())
                _tokens.Remove(token);
        }

        internal void Clear() => _tokens.Clear();
    }

    // [GLuint result[count]][uint32 stringOffset[count]][NUL-terminated strings...].
    // Offsets are relative to the payload; the worker replaces them with
    // scratch Wasm pointers for the native call only.
    internal static byte[]? PackNames(IReadOnlyList<byte[]> names, int limit)
    {
        long total = (long)names.Count * 8;
        if (total > limit) return null;
        foreach (var text in names)
        {
            if (text.Length == 0 || text[^1] != 0 || (total += text.Length) > limit) return null;
        }
        var result = new byte[(int)total];
        int offset = names.Count * 8;
        for (int i = 0; i < names.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan((names.Count + i) * 4), (uint)offset);
            names[i].CopyTo(result, offset);
            offset += names[i].Length;
        }
        return result;
    }

    // ASTC LDR stores 16 bytes per 2D block, including a partial edge
    // block. Ordinary UNPACK row length/alignment/skips do not apply.
    internal static long AstcBytes(uint format, int width, int height, int layers)
    {
        int index = format switch
        {
            >= 0x93b0 and <= 0x93bd => (int)(format - 0x93b0),
            >= 0x93d0 and <= 0x93dd => (int)(format - 0x93d0),
            _ => -1,
        };
        if (index < 0 || width < 0 || height < 0 || layers < 0) return -1;
        ReadOnlySpan<byte> blocks = [4,4,5,4,5,5,6,5,6,6,8,5,8,6,8,8,10,5,10,6,10,8,10,10,12,10,12,12];
        int bx = blocks[2 * index], by = blocks[2 * index + 1];
        try
        {
            return checked((((long)width + bx - 1) / bx) *
                           (((long)height + by - 1) / by) * layers * 16);
        }
        catch (OverflowException) { return -1; }
    }

    internal static long PixelBytes(int width, int height, int depth, int bytes, int alignment,
        int rowLength, int skipRows, int skipPixels, int imageHeight, int skipImages)
    {
        if (width == 0 || height == 0 || depth == 0) return 0;
        if (width < 0 || height < 0 || depth < 0 || bytes <= 0 ||
            width > 8192 || height > 8192 || depth > 8192 ||
            rowLength < 0 || skipRows < 0 || skipPixels < 0 || imageHeight < 0 || skipImages < 0)
            return -1;
        if (alignment is not (1 or 2 or 4 or 8)) alignment = 4;
        try
        {
            checked
            {
                long stride = ((long)(rowLength > 0 ? rowLength : width) * bytes + alignment - 1) & -alignment;
                long rows = ((long)depth - 1 + skipImages) * (imageHeight > 0 ? imageHeight : height);
                return (rows + height - 1 + skipRows) * stride + ((long)skipPixels + width) * bytes;
            }
        }
        catch (OverflowException) { return -1; }
    }
}
